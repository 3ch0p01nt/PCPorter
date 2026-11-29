using Microsoft.Data.Sqlite;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;
using Xunit.Abstractions;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: a stranger's backup.db. <see cref="BackupStore.OpenReadOnly"/> (and <see cref="FolderBackupReader"/>)
/// refuse what is not a PCPorter backup with <see cref="InvalidDataException"/> (or <see cref="BackupTooNewException"/>),
/// which the restore wizard turns into "Can't start: ..." and the CLI into its message; a row that breaks its own
/// column (a NULL, text where a number goes, an unknown state, a huge value) is an <see cref="InvalidDataException"/>
/// when it is read, which the review and the run catch per item. Never a SqliteException, an ArgumentException or a
/// null reference.
/// </summary>
public sealed class BackupStoreHostileTests(ITestOutputHelper output) : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-hostile-db");
    string Folder => _dir.FullName;
    string DbPath => BackupLayout.Db(Folder);

    public void Dispose() => TempTree.Remove(_dir.FullName);

    void Make(string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>A real, empty backup.db of the current format, then <paramref name="sql"/> run on it.</summary>
    void Real(string sql = "")
    {
        BackupStore.Open(DbPath).Dispose();
        if (sql.Length > 0) Make(sql);
    }

    static InvalidDataException Refused(Action open) => Bounded.Refuses<InvalidDataException>(open, 16 * Bounded.MB);

    [Fact]
    public void A_file_that_is_not_SQLite_or_is_cut_short_is_not_a_backup()
    {
        File.WriteAllText(DbPath, "This is not a database, just a text file called backup.db.");
        Refused(() => BackupStore.OpenReadOnly(DbPath).Dispose());
        Refused(() => new FolderBackupReader(Folder).Dispose());

        var rng = new Random(72);
        var junk = new byte[64 * 1024];
        rng.NextBytes(junk);
        "SQLite format 3\0"u8.CopyTo(junk);                        // the header's magic, then garbage
        File.WriteAllBytes(DbPath, junk);
        Refused(() => BackupStore.OpenReadOnly(DbPath).Dispose());

        File.WriteAllBytes(DbPath, []);
        Refused(() => BackupStore.OpenReadOnly(DbPath).Dispose());

        // A real backup with rows, cut short at several places: refused at open, or the read that meets the damage is.
        File.Delete(DbPath);
        using (var s = BackupStore.Open(DbPath))
        {
            s.SetMeta("pc", "OLDPC");
            s.SavePayload("files", "files", new string('x', 200_000));
            s.UpsertPlanned(Enumerable.Range(0, 2000).Select(i => Row($"users\\bob\\Documents\\{i}.txt")));
        }
        var whole = File.ReadAllBytes(DbPath);
        foreach (var cut in new[] { 100, 1024, 4096, 4097, whole.Length / 3, whole.Length / 2, whole.Length - 4096 })
        {
            File.WriteAllBytes(DbPath, whole[..cut]);
            Bounded.Allows(() =>
            {
                using var store = BackupStore.OpenReadOnly(DbPath);
                store.GetMeta("pc"); store.Users(); store.Payload("files", "files"); store.PayloadKeys("files"); store.Entries(); store.Quarantine();
            }, 32 * Bounded.MB, typeof(InvalidDataException));
        }
    }

    [Fact]
    public void A_newer_format_an_unknown_format_or_missing_tables_and_columns_are_refused_at_open()
    {
        Real("PRAGMA user_version = 99;");
        Bounded.Refuses<BackupTooNewException>(() => BackupStore.OpenReadOnly(DbPath).Dispose(), Bounded.MB);
        File.Delete(DbPath);

        Make("CREATE TABLE meta(key TEXT, value TEXT); PRAGMA user_version = -5;");
        Refused(() => BackupStore.OpenReadOnly(DbPath).Dispose());
        File.Delete(DbPath);

        // The format number of a backup, but none of its tables: refused when opened, not at the first read.
        Make("CREATE TABLE meta(key TEXT, value TEXT); PRAGMA user_version = 2;");
        Assert.Contains("\"users\" table", Refused(() => BackupStore.OpenReadOnly(DbPath).Dispose()).Message);
        File.Delete(DbPath);

        foreach (var (table, column) in new[] { ("entries", "hash_xx3"), ("entries", "status"), ("users", "name"), ("item_payloads", "json"), ("quarantine", "original_path"), ("meta", "value") })
        {
            Real($"DROP INDEX entries_status; ALTER TABLE {table} DROP COLUMN {column};");
            var e = Refused(() => new FolderBackupReader(Folder).Dispose());
            Assert.Contains(column, e.Message);
            File.Delete(DbPath);
        }

        // A format 1 backup has no original_path yet: still read.
        Real("ALTER TABLE quarantine DROP COLUMN original_path; PRAGMA user_version = 1;");
        using (var v1 = BackupStore.OpenReadOnly(DbPath)) Assert.Empty(v1.Quarantine());
    }

    const string Loose = """
        CREATE TABLE meta(key, value);
        CREATE TABLE users(old_sid, name, profile_path, selected);
        CREATE TABLE entries(id, item_id, rel_path, stored_path, name_note, source_path, kind, size, ctime_utc, mtime_utc, atime_utc, attrs,
          hash_xx3, link_target, hardlink_group, has_sidecar, status, error);
        CREATE TABLE quarantine(id, source_path, size, sha256, reason, signature_status, signer, opted_in, original_path);
        CREATE TABLE item_payloads(item_id, key, json);
        PRAGMA user_version = 2;
        """;

    [Theory]
    [InlineData("INSERT INTO users VALUES (NULL, 'bob', NULL, 1)", "users")]
    [InlineData("INSERT INTO users VALUES ('S-1-5-21-1', NULL, NULL, 1)", "users")]
    [InlineData("INSERT INTO users VALUES ('S-1-5-21-1', 'bob', NULL, NULL)", "users")]
    [InlineData("INSERT INTO users VALUES ('S-1-5-21-1', 'bob', NULL, 'yes')", "users-ok")]
    [InlineData("INSERT INTO entries VALUES (1, NULL, 'a', NULL, NULL, 'C:\\a', 'file', 5, 0, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'pipe', 5, 0, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', 5, 0, 0, 0, 32, NULL, NULL, NULL, 0, 'stolen', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', 5, 0, 0, 0, 32, NULL, NULL, NULL, 0, NULL, NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', 5, 9223372036854775807, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', 5, -1, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', NULL, 0, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', 'a', NULL, NULL, 'C:\\a', 'file', 'big', 0, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries-ok")]
    [InlineData("INSERT INTO entries VALUES (1, 'files', X'00FF', NULL, NULL, 'C:\\a', 'file', 5, 0, 0, 0, 32, NULL, NULL, NULL, 0, 'copied', NULL)", "entries-ok")]
    [InlineData("INSERT INTO quarantine VALUES (1, NULL, 5, 'abc', 'extension', 'unsigned', NULL, 0, NULL)", "quarantine")]
    [InlineData("INSERT INTO quarantine VALUES (1, 'C:\\a.exe', 5, NULL, 'extension', 'unsigned', NULL, 0, NULL)", "quarantine")]
    [InlineData("INSERT INTO item_payloads VALUES ('files', NULL, '{}')", "keys")]
    [InlineData("INSERT INTO item_payloads VALUES ('files', 'files', 42)", "payload-ok")]
    [InlineData("INSERT INTO meta VALUES ('pc', 42)", "meta-ok")]
    public void Rows_that_break_their_columns_are_a_bad_backup_when_read(string insert, string read)
    {
        Make(Loose + insert + ";");
        using var store = BackupStore.OpenReadOnly(DbPath);
        Action action = read.Split('-')[0] switch
        {
            "users" => () => store.Users(),
            "entries" => () => store.Entries(),
            "quarantine" => () => store.Quarantine(),
            "keys" => () => store.PayloadKeys("files"),
            "payload" => () => store.Payload("files", "files"),
            _ => () => store.GetMeta("pc"),
        };
        if (read.EndsWith("-ok")) Bounded.Allows(action, Bounded.MB);         // read as what SQLite converts it to
        else Refused(action);
    }

    [Fact]
    public void A_huge_payload_is_refused_and_many_rows_stay_bounded()
    {
        Real();
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString()))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            using (var big = c.CreateCommand())
            {
                big.CommandText = "INSERT INTO item_payloads VALUES ('apps', 'apps', $j)";
                big.Parameters.AddWithValue("$j", new string('x', 12 << 20));        // over the 8 MB value cap of untrusted files
                big.ExecuteNonQuery();
            }
            using (var rows = c.CreateCommand())
            {
                rows.CommandText = "INSERT INTO entries(item_id, rel_path, source_path, kind, size, ctime_utc, mtime_utc, atime_utc, attrs, status) " +
                                   "VALUES ('files', $r, 'C:/x', 'file', 1, 0, 0, 0, 32, 'copied')";
                var r = rows.Parameters.Add("$r", SqliteType.Text);
                for (int i = 0; i < 50_000; i++) { r.Value = "users/bob/" + i + ".txt"; rows.ExecuteNonQuery(); }
            }
            tx.Commit();
        }
        using var store = BackupStore.OpenReadOnly(DbPath);
        Refused(() => store.Payload("apps", "apps"));
        var (thrown, allocated) = Bounded.Measure(() => Assert.Equal(50_000, store.Entries().Count), 128 * Bounded.MB);
        Assert.Null(thrown);
        output.WriteLine($"50,000 rows: {allocated:N0} bytes allocated");
    }

    static BackupEntry Row(string rel) =>
        new("files", rel, @"C:\" + rel, EntryKind.File, 5, new FileTimes(DateTime.UnixEpoch, DateTime.UnixEpoch, DateTime.UnixEpoch), FileAttributes.Archive)
        { Status = EntryStatus.Copied };
}
