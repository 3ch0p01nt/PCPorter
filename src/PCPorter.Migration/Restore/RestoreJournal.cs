using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>A restore run: running or stopped before the end (the next start offers Continue or Undo), finished, or undone.</summary>
public enum RunState { Pending, Done, Undone }

/// <summary>An action of the run: planned when the run starts, pending while it runs, then done, failed or skipped.</summary>
public enum ActionStatus { Planned, Pending, Done, Failed, Skipped }

/// <summary>A journal row: written before its change (pending), the change made (done), undone, or settled (nothing left to undo).</summary>
public enum RowState { Pending, Done, Undone, Settled }

/// <summary>What one change on the new PC was and how to take it back (a journal row, stored as JSON).</summary>
/// <param name="Kind">One of the <see cref="JournalStep"/> kind constants.</param>
/// <param name="Target">Root\key\name, a path, a task name or a caller operation's name (for the report).</param>
/// <param name="Copy">The old value or file in the undo store; null when there was none.</param>
/// <param name="Existed">The value or file was there before the change.</param>
/// <param name="CreatedKey">The shallowest registry key the change created; undo deletes it.</param>
/// <param name="CreatedFolders">The folders the change created, deepest first; undo removes them when empty.</param>
public sealed record JournalStep(string Kind, string Target)
{
    public const string Value = "value", File = "file", Owner = "owner", Zone = "zone", Call = "call", Task = "task", Bin = "bin", Item = "item", Times = "times";
    /// <summary>Only the key and folders an action created, kept in place when that action was rolled back to be retried.</summary>
    public const string Structure = "structure";

    public string? Copy { get; init; }
    public bool Existed { get; init; }
    public RegistryRoot? Root { get; init; }
    public string? Key { get; init; }
    public string? Name { get; init; }
    public string? CreatedKey { get; init; }
    public IReadOnlyList<string>? CreatedFolders { get; init; }
    /// <summary>Kind item: the item whose Undo takes the action back, and its undo record.</summary>
    public string? ItemId { get; init; }
    public string? ItemKey { get; init; }
    public string? ItemJson { get; init; }
}

public sealed record JournalRow(long Seq, long? ActionId, JournalStep Step, bool Secret, RowState State);

/// <param name="Note">Why it failed or was skipped, or what the owner should know (an owner that could not be set).</param>
public sealed record JournalAction(long Id, string ItemId, string Key, string Label, string Json, ActionStatus Status, string? Note);

/// <summary>
/// The restore journal (plan 8, task 3.6): journal.db in the run's folder, PCPorter's own SQLite file (never one from a
/// backup). Every change on the new PC is a row committed BEFORE the change is made (WAL, synchronous FULL), so a crash
/// or a forced reboot at any point leaves a journal that undo can replay in reverse. It also holds the run's actions
/// (what the review ticked) with their status, and the run's state.
/// </summary>
public sealed class RestoreJournal : IDisposable
{
    public const string FileName = "journal.db";
    const int Schema = 1;

    readonly SqliteConnection _conn;
    readonly Lock _gate = new();

    static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true, TypeInfoResolver = Core.Security.UntrustedJson.Resolver(), Converters = { Core.Security.UntrustedJson.NoNullElements },
    };

    RestoreJournal(SqliteConnection conn) => _conn = conn;

    /// <summary>Opens (or creates) the journal of a run folder.</summary>
    public static RestoreJournal Open(string runFolder)
    {
        Directory.CreateDirectory(runFolder);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(runFolder, FileName), Pooling = false }.ToString());
        try
        {
            conn.Open();
            Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA user_version";
                int v = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (v > Schema) throw new InvalidDataException($"This restore journal was made by a newer PCPorter (format {v}).");
                if (v == 0)
                    Exec(conn, """
                        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
                        CREATE TABLE actions(id INTEGER PRIMARY KEY, item_id TEXT NOT NULL, key TEXT NOT NULL, label TEXT NOT NULL, json TEXT NOT NULL,
                          status TEXT NOT NULL, note TEXT, UNIQUE(item_id, key));
                        CREATE TABLE rows(seq INTEGER PRIMARY KEY AUTOINCREMENT, action_id INTEGER, step TEXT NOT NULL, secret INTEGER NOT NULL, state TEXT NOT NULL);
                        PRAGMA user_version = 1;
                        """);
            }
            return new RestoreJournal(conn);
        }
        catch { conn.Dispose(); throw; }
    }

    // ---- meta ----

    public void SetMeta(string key, string? value)
    {
        lock (_gate) Write("INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));
    }

    public string? Meta(string key)
    {
        lock (_gate) return Scalar("SELECT value FROM meta WHERE key = $k", ("$k", key)) as string;
    }

    public RunState State
    {
        get => Enum.TryParse<RunState>(Meta("state"), true, out var s) ? s : RunState.Pending;
        set => SetMeta("state", value.ToString().ToLowerInvariant());
    }

    // ---- actions ----

    /// <summary>Adds the actions the review ticked (an action already in the journal keeps its status).</summary>
    public void Plan(IEnumerable<RestoreAction> actions)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            foreach (var a in actions)
                Write(tx, "INSERT OR IGNORE INTO actions(item_id, key, label, json, status) VALUES ($i, $k, $l, $j, 'planned')",
                    ("$i", a.ItemId), ("$k", a.Key), ("$l", a.Label), ("$j", a.Json));
            tx.Commit();
        }
    }

    public IReadOnlyList<JournalAction> Actions()
    {
        lock (_gate)
            return Query("SELECT id, item_id, key, label, json, status, note FROM actions ORDER BY id",
                r => new JournalAction(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    Enum.Parse<ActionStatus>(r.GetString(5), true), r.IsDBNull(6) ? null : r.GetString(6)));
    }

    public void SetAction(long id, ActionStatus status, string? note = null)
    {
        lock (_gate) Write("UPDATE actions SET status = $s, note = $n WHERE id = $id", ("$s", status.ToString().ToLowerInvariant()), ("$n", note), ("$id", id));
    }

    // ---- rows ----

    /// <summary>Commits a row before its change is made; returns its sequence number.</summary>
    public long Begin(long? actionId, JournalStep step, bool secret)
    {
        lock (_gate)
        {
            Write("INSERT INTO rows(action_id, step, secret, state) VALUES ($a, $s, $x, 'pending')",
                ("$a", actionId), ("$s", JsonSerializer.Serialize(step, Json)), ("$x", secret));
            return Convert.ToInt64(Scalar("SELECT last_insert_rowid()"), CultureInfo.InvariantCulture);
        }
    }

    public void Mark(long seq, RowState state)
    {
        lock (_gate) Write("UPDATE rows SET state = $s WHERE seq = $q", ("$s", state.ToString().ToLowerInvariant()), ("$q", seq));
    }

    /// <summary>Rewrites a row's step in place (it keeps its position for undo).</summary>
    public void Replace(long seq, JournalStep step)
    {
        lock (_gate) Write("UPDATE rows SET step = $s WHERE seq = $q", ("$s", JsonSerializer.Serialize(step, Json)), ("$q", seq));
    }

    public IReadOnlyList<JournalRow> Rows()
    {
        lock (_gate)
            return Query("SELECT seq, action_id, step, secret, state FROM rows ORDER BY seq",
                r => new JournalRow(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), Step(r.GetString(2)),
                    r.GetInt64(3) != 0, Enum.Parse<RowState>(r.GetString(4), true)));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { Exec(_conn, "PRAGMA wal_checkpoint(TRUNCATE);"); }
            finally { _conn.Dispose(); }
        }
    }

    // ---- plumbing ----

    void Write(string sql, params (string, object?)[] args) => Write(null, sql, args);

    void Write(SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteScalar();
    }

    /// <summary>
    /// The rows of a table. A damaged journal (a step that is not JSON, an unknown status, a NULL) is an
    /// <see cref="InvalidDataException"/>, which undo and the run report, not an exception nothing catches.
    /// </summary>
    List<T> Query<T>(string sql, Func<SqliteDataReader, T> read)
    {
        using var cmd = Command(sql, []);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        try { while (r.Read()) list.Add(read(r)); }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidCastException
                                      || e is InvalidOperationException and not ObjectDisposedException)
        {
            throw new InvalidDataException($"The restore journal is damaged ({e.Message}).", e);
        }
        return list;
    }

    static JournalStep Step(string json) => JsonSerializer.Deserialize<JournalStep>(json, Json) ?? throw new JsonException("An empty journal row.");

    SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
