using System.Globalization;
using Microsoft.Data.Sqlite;
using PCPorter.Core.Security;

namespace PCPorter.Migration.Backup;

/// <summary>
/// backup.db: the backup's manifest and copy journal (schema: design 2026-11-27 section 2.3, plus the name map and the
/// three timestamps per entry). <see cref="Open"/> is for a backup this run writes (WAL; copy results are committed in
/// batches of <see cref="BatchRows"/> rows or after <see cref="BatchDelay"/>); <see cref="OpenReadOnly"/> is for every
/// backup.db that is not ours (a backup brought to the new PC, a stranger's drive): hardened, read-only, our tables only.
/// Thread-safe: the copy threads share one store.
/// </summary>
public sealed class BackupStore : IDisposable
{
    public const int CurrentSchema = 3;
    public const int BatchRows = 500;
    public static readonly TimeSpan BatchDelay = TimeSpan.FromSeconds(1);

    /// <summary>Upgrades[i] takes a file from format i + 1 to i + 2.</summary>
    static readonly string[] Upgrades =
    [
        // 2: where a quarantined file was on the old PC (C:\Users\bob\...), not only where it was read (the plugged-in drive, a snapshot).
        "ALTER TABLE quarantine ADD COLUMN original_path TEXT;",
        // 3: a file's ACL and alternate streams in the database, not one meta\...\.json file each (backup speed F4).
        "CREATE TABLE sidecars(entry_id INTEGER PRIMARY KEY, json BLOB NOT NULL);",
    ];

    static readonly string[] Tables = ["meta", "users", "entries", "quarantine", "item_payloads", "restore_runs", "restore_actions", "user_pairs", "sidecars"];

    const string Schema = """
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE users(old_sid TEXT PRIMARY KEY, name TEXT NOT NULL, profile_path TEXT, selected INTEGER NOT NULL);
        CREATE TABLE entries(id INTEGER PRIMARY KEY, item_id TEXT NOT NULL, rel_path TEXT NOT NULL, stored_path TEXT, name_note TEXT,
          source_path TEXT NOT NULL, kind TEXT NOT NULL, size INTEGER NOT NULL, ctime_utc INTEGER NOT NULL, mtime_utc INTEGER NOT NULL,
          atime_utc INTEGER NOT NULL, attrs INTEGER NOT NULL, hash_xx3 TEXT, link_target TEXT, hardlink_group TEXT,
          has_sidecar INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL, error TEXT, UNIQUE(item_id, rel_path));
        CREATE INDEX entries_status ON entries(status);
        CREATE TABLE quarantine(id INTEGER PRIMARY KEY, source_path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, sha256 TEXT NOT NULL,
          reason TEXT NOT NULL, signature_status TEXT NOT NULL, signer TEXT, opted_in INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE item_payloads(item_id TEXT NOT NULL, key TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(item_id, key));
        CREATE TABLE restore_runs(run_id TEXT PRIMARY KEY, started_utc INTEGER NOT NULL, finished_utc INTEGER, target_pc TEXT,
          status TEXT NOT NULL, restore_point_seq INTEGER);
        CREATE TABLE restore_actions(run_id TEXT NOT NULL, seq INTEGER NOT NULL, item_id TEXT NOT NULL, action_json TEXT NOT NULL,
          status TEXT NOT NULL, error TEXT, undo_json TEXT, PRIMARY KEY(run_id, seq));
        CREATE TABLE user_pairs(run_id TEXT NOT NULL, old_sid TEXT NOT NULL, new_sid TEXT, mode TEXT NOT NULL, PRIMARY KEY(run_id, old_sid));
        """;

    const string EntryColumns = "id, item_id, rel_path, stored_path, name_note, source_path, kind, size, ctime_utc, mtime_utc, atime_utc, attrs, " +
                                "hash_xx3, link_target, hardlink_group, has_sidecar, status, error";

    readonly SqliteConnection _conn;
    readonly Lock _gate = new();
    readonly ITimer? _timer;
    SqliteTransaction? _batch;
    FileStream? _writeLock;
    int _pending;
    Exception? _batchFailure;      // a timer commit that failed; thrown to the next caller
    bool _disposed;

    public int SchemaVersion { get; }
    public bool IsReadOnly { get; }

    /// <summary>
    /// Runs before each commit of waiting rows (backup speed F1: the backup drive's flush, <see cref="IVolumeFlusher"/>),
    /// so a row is committed only after the files it describes are on the drive. When it throws, the batch is rolled
    /// back: its rows stay as they were (planned) and are copied again.
    /// </summary>
    public Action? BeforeCommit { get; set; }

    BackupStore(SqliteConnection conn, int version, bool readOnly, TimeProvider? time)
    {
        _conn = conn;
        SchemaVersion = version;
        IsReadOnly = readOnly;
        if (!readOnly) _timer = (time ?? TimeProvider.System).CreateTimer(_ => CommitFromTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Opens (or creates) a backup.db this run writes. Older formats are upgraded; newer ones refused.</summary>
    public static BackupStore Open(string path, TimeProvider? time = null) => Open(path, time, Upgrades);

    internal static BackupStore Open(string path, TimeProvider? time, string[] upgrades)
    {
        var writeLock = Lock(path);
        // No pooling: closing must release the file so the drive can be ejected or the folder moved.
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            conn.Open();
            Exec(conn, null, "PRAGMA journal_mode=WAL;");
            int target = 1 + upgrades.Length;
            int v = Version(conn);
            if (v > target) throw new BackupTooNewException(v);
            if (v == 0)
            {
                using var tx = conn.BeginTransaction();      // all or nothing
                Exec(conn, tx, Schema + "PRAGMA user_version = 1;");
                tx.Commit();
                v = 1;
            }
            for (; v < target; v++)
            {
                using var tx = conn.BeginTransaction();
                Exec(conn, tx, upgrades[v - 1]);
                Exec(conn, tx, $"PRAGMA user_version = {v + 1};");
                tx.Commit();
            }
            return new BackupStore(conn, v, readOnly: false, time) { _writeLock = writeLock };
        }
        catch { conn.Dispose(); writeLock.Dispose(); throw; }
    }

    /// <summary>
    /// backup.db.lock, held open without sharing while this store can write: a second run on the same backup is refused at
    /// once (instead of two writers, or a 30 s busy wait in Dispose). Deleted when closed; a file left by a crash is reused.
    /// </summary>
    static FileStream Lock(string dbPath)
    {
        var lockPath = dbPath + LockSuffix;
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33)       // sharing or lock violation
        {
            throw new BackupInUseException(dbPath, e);
        }
    }

    public const string LockSuffix = ".lock";

    /// <summary>
    /// Opens a backup.db that is not ours (from another PC or any drive): read-only, immutable (no journal or WAL is
    /// replayed), hardened by <see cref="UntrustedSqlite"/>, every table checked to be a plain table, and only our tables
    /// readable. Writes fail.
    /// </summary>
    /// <exception cref="InvalidDataException">Not a PCPorter backup (not even SQLite, cut short, without our tables and columns), or tampered with.</exception>
    public static BackupStore OpenReadOnly(string path)
    {
        var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?mode=ro&immutable=1";
        SqliteConnection conn;
        try { conn = UntrustedSqlite.Open(new SqliteConnectionStringBuilder { DataSource = uri, Mode = SqliteOpenMode.ReadOnly }, UntrustedSqlite.BudgetFor(path)); }
        catch (SqliteException e) { throw NotABackup(e); }
        try
        {
            int v = Version(conn);
            if (v > CurrentSchema) throw new BackupTooNewException(v);
            if (v < 1) throw new InvalidDataException("This file is not a PCPorter backup (backup.db has no backup format).");
            if (UntrustedSqlite.NotPlainTable(conn, Tables) is { } why) throw new InvalidDataException($"The backup was not read: {why}.");
            if (MissingColumn(conn, v) is { } missing) throw new InvalidDataException($"This file is not a PCPorter backup, or it is damaged: {missing}.");
            UntrustedSqlite.AllowOnly(conn, Tables);
            return new BackupStore(conn, v, readOnly: true, null);
        }
        catch (SqliteException e) { conn.Dispose(); throw NotABackup(e); }
        catch { conn.Dispose(); throw; }
    }

    static InvalidDataException NotABackup(Exception e) =>
        new($"This file is not a PCPorter backup, or it is damaged (backup.db: {e.Message}).", e);

    /// <summary>The columns a read-only store reads, per table (original_path from format 2, sidecars from format 3).</summary>
    static readonly (string Table, string[] Columns, int FromFormat)[] ReadColumns =
    [
        ("meta", ["key", "value"], 1),
        ("users", ["old_sid", "name", "profile_path", "selected"], 1),
        ("entries", EntryColumns.Split(", "), 1),
        ("quarantine", ["source_path", "size", "sha256", "reason", "signature_status", "signer", "opted_in", "original_path"], 1),
        ("item_payloads", ["item_id", "key", "json"], 1),
        ("sidecars", ["entry_id", "json"], 3),
    ];

    /// <summary>Why a stranger's file lacks a table or column the reads need (so it is refused when opened, not at the first read); null when none is missing.</summary>
    static string? MissingColumn(SqliteConnection conn, int version)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info($t)";
        var table = cmd.Parameters.Add("$t", SqliteType.Text);
        foreach (var (name, columns, fromFormat) in ReadColumns)
        {
            if (version < fromFormat) continue;
            table.Value = name;
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader())
                while (r.Read()) if (!r.IsDBNull(0)) have.Add(r.GetString(0));
            if (have.Count == 0) return $"it has no \"{name}\" table";
            if (columns.FirstOrDefault(c => !have.Contains(c) && !(c == "original_path" && version < 2)) is { } column)
                return $"its \"{name}\" table has no \"{column}\" column";
        }
        return null;
    }

    internal string JournalMode { get { lock (_gate) return Convert.ToString(Scalar("PRAGMA journal_mode"), CultureInfo.InvariantCulture)!; } }

    // ---- meta, users, payloads, quarantine (committed at once) ----

    public void SetMeta(string key, string value) =>
        Write("INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    public string? GetMeta(string key)
    {
        lock (_gate) return Scalar("SELECT value FROM meta WHERE key = $k", ("$k", key)) as string;
    }

    public void AddUser(BackupUser u) =>
        Write("INSERT OR REPLACE INTO users(old_sid, name, profile_path, selected) VALUES ($s, $n, $p, $sel)",
            ("$s", u.OldSid), ("$n", u.Name), ("$p", u.ProfilePath), ("$sel", u.Selected));

    public List<BackupUser> Users() => Query("SELECT old_sid, name, profile_path, selected FROM users ORDER BY name",
        r => new BackupUser(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3) != 0));

    public void SavePayload(string itemId, string key, string json) =>
        Write("INSERT OR REPLACE INTO item_payloads(item_id, key, json) VALUES ($i, $k, $j)", ("$i", itemId), ("$k", key), ("$j", json));

    public string? Payload(string itemId, string key)
    {
        lock (_gate) return Scalar("SELECT json FROM item_payloads WHERE item_id = $i AND key = $k", ("$i", itemId), ("$k", key)) as string;
    }

    /// <summary>The keys an item saved payloads under (one per rule or group), sorted.</summary>
    public List<string> PayloadKeys(string itemId) =>
        Query("SELECT key FROM item_payloads WHERE item_id = $i ORDER BY key", r => r.GetString(0), ("$i", itemId));

    /// <summary>Format 2 and later keep a quarantined file's original path (<see cref="QuarantineRow.OriginalPath"/>).</summary>
    bool HasOriginalPaths => SchemaVersion >= 2;

    public void AddQuarantine(QuarantineRow q)
    {
        if (!HasOriginalPaths) throw new InvalidOperationException("This backup.db is too old to add to; it is upgraded when opened for writing.");
        Write("""
            INSERT INTO quarantine(source_path, size, sha256, reason, signature_status, signer, opted_in, original_path) VALUES ($p, $sz, $h, $r, $ss, $sg, $o, $op)
            ON CONFLICT(source_path) DO UPDATE SET size = excluded.size, sha256 = excluded.sha256, reason = excluded.reason,
              signature_status = excluded.signature_status, signer = excluded.signer, original_path = excluded.original_path,
              opted_in = CASE WHEN quarantine.sha256 = excluded.sha256 THEN quarantine.opted_in ELSE 0 END
            """,
            ("$p", q.SourcePath), ("$sz", q.Size), ("$h", q.Sha256), ("$r", q.Reason), ("$ss", q.SignatureStatus), ("$sg", q.Signer), ("$o", q.OptedIn),
            ("$op", q.OriginalPath));
    }

    public void SetOptIn(string sourcePath, bool optedIn) =>
        Write("UPDATE quarantine SET opted_in = $o WHERE source_path = $p", ("$o", optedIn), ("$p", sourcePath));

    public List<QuarantineRow> Quarantine() => Query(
        "SELECT source_path, size, sha256, reason, signature_status, signer, opted_in, " + (HasOriginalPaths ? "original_path" : "NULL") + " FROM quarantine ORDER BY source_path",
        r => new QuarantineRow(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6) != 0)
        { OriginalPath = r.IsDBNull(7) ? null : r.GetString(7) });

    // ---- entries ----

    /// <summary>
    /// Adds or refreshes plan rows (key: item id + original relative path) in one transaction. A row already copied
    /// stays copied (with its hash) only while its size and modified time are unchanged, which is what makes a re-run
    /// resume and a top-up copy only changes; every other row takes the new plan's status.
    /// </summary>
    public void UpsertPlanned(IEnumerable<BackupEntry> entries)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            CommitBatch();
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO entries(item_id, rel_path, stored_path, name_note, source_path, kind, size, ctime_utc, mtime_utc, atime_utc, attrs,
                  link_target, hardlink_group, has_sidecar, status, error)
                VALUES ($item, $rel, $stored, $note, $src, $kind, $size, $ct, $mt, $at, $attrs, $link, $group, $side, $status, $error)
                ON CONFLICT(item_id, rel_path) DO UPDATE SET
                  status = CASE WHEN entries.status = 'copied' AND entries.size = excluded.size AND entries.mtime_utc = excluded.mtime_utc
                             AND entries.stored_path IS excluded.stored_path THEN 'copied' ELSE excluded.status END,
                  hash_xx3 = CASE WHEN entries.status = 'copied' AND entries.size = excluded.size AND entries.mtime_utc = excluded.mtime_utc
                               AND entries.stored_path IS excluded.stored_path THEN entries.hash_xx3 ELSE NULL END,
                  has_sidecar = CASE WHEN entries.status = 'copied' AND entries.size = excluded.size AND entries.mtime_utc = excluded.mtime_utc
                                  AND entries.stored_path IS excluded.stored_path THEN entries.has_sidecar ELSE excluded.has_sidecar END,
                  error = excluded.error, stored_path = excluded.stored_path, name_note = excluded.name_note, source_path = excluded.source_path,
                  kind = excluded.kind, size = excluded.size, ctime_utc = excluded.ctime_utc, mtime_utc = excluded.mtime_utc,
                  atime_utc = excluded.atime_utc, attrs = excluded.attrs, link_target = excluded.link_target,
                  hardlink_group = excluded.hardlink_group
                """;
            var p = new Dictionary<string, SqliteParameter>();
            foreach (var name in new[] { "$item", "$rel", "$stored", "$note", "$src", "$kind", "$size", "$ct", "$mt", "$at", "$attrs", "$link", "$group", "$side", "$status", "$error" })
                p[name] = cmd.Parameters.Add(new SqliteParameter { ParameterName = name });   // type follows each value
            foreach (var e in entries)
            {
                p["$item"].Value = e.ItemId; p["$rel"].Value = e.RelPath; p["$stored"].Value = Db(e.StoredPath); p["$note"].Value = Db(e.NameNote);
                p["$src"].Value = e.SourcePath; p["$kind"].Value = Name(e.Kind); p["$size"].Value = e.Size;
                p["$ct"].Value = Ticks(e.Times.CreatedUtc); p["$mt"].Value = Ticks(e.Times.ModifiedUtc); p["$at"].Value = Ticks(e.Times.AccessedUtc);
                p["$attrs"].Value = (long)e.Attrs; p["$link"].Value = Db(e.LinkTarget); p["$group"].Value = Db(e.HardLinkGroup);
                p["$side"].Value = e.HasSidecar; p["$status"].Value = Name(e.Status); p["$error"].Value = Db(e.Error);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>Records a committed copy (batched: see <see cref="Flush"/>). Size and times are what was copied.</summary>
    /// <param name="hasSidecar">Its ACL or alternate streams were saved under meta\.</param>
    public void MarkCopied(long id, string hashXx3, long size, FileTimes times, bool hasSidecar = false) =>
        Batched("UPDATE entries SET status = 'copied', hash_xx3 = $h, size = $s, ctime_utc = $ct, mtime_utc = $mt, atime_utc = $at, error = NULL, has_sidecar = $sc WHERE id = $id",
            ("$h", hashXx3), ("$s", size), ("$ct", Ticks(times.CreatedUtc)), ("$mt", Ticks(times.ModifiedUtc)), ("$at", Ticks(times.AccessedUtc)), ("$sc", hasSidecar), ("$id", id));

    /// <summary>Puts a row back to be copied again (its copy failed a re-check); <paramref name="why"/> is kept until it is copied.</summary>
    public void MarkPlanned(long id, string why) =>
        Batched("UPDATE entries SET status = 'planned', hash_xx3 = NULL, error = $e WHERE id = $id", ("$e", why), ("$id", id));

    public void SetSidecar(long id, bool hasSidecar) =>
        Batched("UPDATE entries SET has_sidecar = $sc WHERE id = $id", ("$sc", hasSidecar), ("$id", id));

    /// <summary>Keeps a copied file's ACL and alternate streams (<see cref="Sidecars.ToJson"/>) with its row (batched).</summary>
    public void SaveSidecar(long id, byte[] json)
    {
        Batched("INSERT OR REPLACE INTO sidecars(entry_id, json) VALUES($id, $j)", ("$id", id), ("$j", json));
        SetSidecar(id, true);
    }

    /// <summary>
    /// A row's ACL and alternate streams kept in the database; null when there are none there (a backup made before
    /// format 3 kept them in meta\...\.json files instead: <see cref="Sidecars.PathOf"/>).
    /// </summary>
    public byte[]? Sidecar(long id) =>
        SchemaVersion < 3 ? null : Scalar("SELECT json FROM sidecars WHERE entry_id = $id", ("$id", id)) as byte[];

    public void MarkFailed(long id, string error) =>
        Batched("UPDATE entries SET status = 'failed', hash_xx3 = NULL, error = $e WHERE id = $id", ("$e", error), ("$id", id));

    public void MarkSkipped(long id, string reason) =>
        Batched("UPDATE entries SET status = 'skipped', hash_xx3 = NULL, error = $e WHERE id = $id", ("$e", reason), ("$id", id));

    /// <summary>
    /// Marks every copied row of an item as deleted from the backup (the secrets after "Delete the secrets"), with
    /// <paramref name="why"/> as its note. Committed at once.
    /// </summary>
    /// <returns>How many rows were marked.</returns>
    public int MarkDeleted(string itemId, string why)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            CommitBatch();
            using var cmd = Command("UPDATE entries SET status = 'deleted', hash_xx3 = NULL, error = $e WHERE item_id = $i AND status = 'copied'", [("$e", why), ("$i", itemId)]);
            return cmd.ExecuteNonQuery();
        }
    }

    public List<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null) => Query(
        $"SELECT {EntryColumns} FROM entries WHERE ($i IS NULL OR item_id = $i) AND ($s IS NULL OR status = $s) ORDER BY id",
        ReadEntry, ("$i", itemId), ("$s", status is { } s ? Name(s) : null));

    /// <summary>Commits the copy results waiting in the current batch.</summary>
    public void Flush()
    {
        lock (_gate) { ThrowIfUnusable(); CommitBatch(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            try
            {
                if (!IsReadOnly && _batchFailure is null)
                {
                    CommitBatch();
                    // Leave one self-contained file: a reader opening it immutable (OpenReadOnly) never replays a WAL.
                    Exec(_conn, null, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;");
                }
            }
            finally
            {
                _batch?.Dispose();
                _conn.Dispose();
                _writeLock?.Dispose();
            }
        }
    }

    // ---- plumbing ----

    void Batched(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            if (_batch is null)
            {
                _batch = _conn.BeginTransaction();
                _timer!.Change(BatchDelay, Timeout.InfiniteTimeSpan);
            }
            using (var cmd = Command(sql, args)) cmd.ExecuteNonQuery();
            if (++_pending >= BatchRows) CommitBatch();
        }
    }

    void CommitFromTimer()
    {
        lock (_gate)
        {
            if (_disposed || _batchFailure is not null) return;
            try { CommitBatch(); }
            catch (Exception e) { _batchFailure = e; }      // e.g. the drive was unplugged: the next caller gets it
        }
    }

    void CommitBatch()
    {
        if (_batch is null) return;
        var batch = _batch;
        _batch = null;
        _pending = 0;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            BeforeCommit?.Invoke();
            batch.Commit();
        }
        finally { batch.Dispose(); }          // not committed (the flush failed): disposing rolls it back
    }

    void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_batchFailure is { } e) throw new IOException($"The backup journal could not be saved: {e.Message}", e);
    }

    void Write(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            CommitBatch();
            using var cmd = Command(sql, args);
            cmd.ExecuteNonQuery();
        }
    }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Rows(() =>
            {
                using var cmd = Command(sql, args);
                using var r = cmd.ExecuteReader();
                var list = new List<T>();
                while (r.Read()) list.Add(read(r));
                return list;
            });
        }
    }

    object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Rows(() =>
        {
            using var cmd = Command(sql, args);
            return cmd.ExecuteScalar();
        });
    }

    /// <summary>
    /// A read. A stranger's backup.db (read-only) can hold anything in its rows: a NULL in a NOT NULL column, an unknown
    /// kind or status, times out of range, a value over the size cap, a damaged page. That is a bad backup
    /// (<see cref="InvalidDataException"/>, which the review and the run report per item), not a crash.
    /// </summary>
    T Rows<T>(Func<T> read)
    {
        if (!IsReadOnly) return read();
        try { return read(); }
        catch (Exception e) when (e is SqliteException or InvalidCastException or FormatException or OverflowException or ArgumentException
                                      || e is InvalidOperationException and not ObjectDisposedException)
        {
            throw new InvalidDataException($"The backup could not be read; backup.db is damaged or was not made by PCPorter ({e.Message}).", e);
        }
    }

    SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.Transaction = _batch;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    static void Exec(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static int Version(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    static BackupEntry ReadEntry(SqliteDataReader r) =>
        new(r.GetString(1), r.GetString(2), r.GetString(5), Enum.Parse<EntryKind>(r.GetString(6), ignoreCase: true), r.GetInt64(7),
            new FileTimes(FromTicks(r.GetInt64(8)), FromTicks(r.GetInt64(9)), FromTicks(r.GetInt64(10))), (FileAttributes)r.GetInt64(11))
        {
            Id = r.GetInt64(0),
            StoredPath = Text(r, 3),
            NameNote = Text(r, 4),
            HashXx3 = Text(r, 12),
            LinkTarget = Text(r, 13),
            HardLinkGroup = Text(r, 14),
            HasSidecar = r.GetInt64(15) != 0,
            Status = Enum.Parse<EntryStatus>(r.GetString(16), ignoreCase: true),
            Error = Text(r, 17),
        };

    static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static object Db(string? s) => (object?)s ?? DBNull.Value;
    static string Name(EntryKind k) => k.ToString().ToLowerInvariant();
    static string Name(EntryStatus s) => s.ToString().ToLowerInvariant();
    static long Ticks(DateTime utc) => utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime().Ticks : utc.Ticks;
    static DateTime FromTicks(long ticks) => new(ticks, DateTimeKind.Utc);
}
