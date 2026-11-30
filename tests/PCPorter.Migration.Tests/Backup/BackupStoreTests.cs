using Microsoft.Data.Sqlite;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Tests.Backup;

public sealed class BackupStoreTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-store");
    string DbPath => Path.Combine(_dir.FullName, "backup.db");

    public void Dispose() => _dir.Delete(recursive: true);

    static readonly FileTimes Times = new(
        new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567),
        new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc).AddTicks(7654321),
        new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1));

    static BackupEntry File(string rel, long size = 10, FileTimes? times = null) =>
        new(MigrationIds.Files, rel, @"C:\" + rel, EntryKind.File, size, times ?? Times, FileAttributes.Archive);

    long ScalarOnSecondConnection(string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void A_second_writer_on_the_same_backup_is_refused_at_once_and_readers_still_open_it()
    {
        using (var store = BackupStore.Open(DbPath))
        {
            store.SetMeta("k", "v");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var e = Assert.Throws<BackupInUseException>(() => BackupStore.Open(DbPath));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
            Assert.Contains("another PCPorter run", e.Message);
            Assert.True(System.IO.File.Exists(DbPath + BackupStore.LockSuffix));
        }
        Assert.False(System.IO.File.Exists(DbPath + BackupStore.LockSuffix));         // released and removed with the store
        using (var again = BackupStore.Open(DbPath)) Assert.Equal("v", again.GetMeta("k"));
        System.IO.File.WriteAllText(DbPath + BackupStore.LockSuffix, "left by a crash");
        using (var afterCrash = BackupStore.Open(DbPath)) Assert.Equal("v", afterCrash.GetMeta("k"));
    }

    [Fact]
    public void A_new_file_has_the_current_schema_every_table_and_wal()
    {
        using var store = BackupStore.Open(DbPath);
        Assert.Equal(3, store.SchemaVersion);
        Assert.Equal(3, BackupStore.CurrentSchema);
        Assert.Equal(1, ScalarOnSecondConnection("SELECT count(*) FROM pragma_table_info('quarantine') WHERE name = 'original_path'"));
        foreach (var table in new[] { "meta", "users", "entries", "quarantine", "item_payloads", "restore_runs", "restore_actions", "user_pairs", "sidecars" })
            Assert.Equal(1, ScalarOnSecondConnection($"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'"));
        Assert.Equal("wal", store.JournalMode);
    }

    [Fact]
    public void A_file_from_a_newer_PCPorter_is_refused_and_left_alone()
    {
        using (var store = BackupStore.Open(DbPath)) store.SetMeta("k", "v");
        using (var c = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 9";
            cmd.ExecuteNonQuery();
        }
        var e = Assert.Throws<BackupTooNewException>(() => BackupStore.Open(DbPath));
        Assert.Contains("9", e.Message);
        Assert.Equal(9, ScalarOnSecondConnection("PRAGMA user_version"));
        Assert.Throws<BackupTooNewException>(() => BackupStore.OpenReadOnly(DbPath));
    }

    [Fact]
    public void Entries_round_trip_with_the_name_map_and_all_three_timestamps()
    {
        using (var store = BackupStore.Open(DbPath))
        {
            store.UpsertPlanned([
                File(@"users\bob\Documents\a.txt"),
                File(@"users\bob\Documents\aux.txt") with { StoredPath = @"users\bob\Documents\aux (renamed).txt", NameNote = "reserved name" },
                new BackupEntry(MigrationIds.Files, @"users\bob\link", @"C:\users\bob\link", EntryKind.Junction, 0, Times, FileAttributes.ReparsePoint | FileAttributes.Directory)
                    { LinkTarget = @"C:\Elsewhere" },
            ]);
        }
        using var reopened = BackupStore.Open(DbPath);
        var rows = reopened.Entries().OrderBy(e => e.RelPath, StringComparer.Ordinal).ToList();
        Assert.Equal(3, rows.Count);
        var plain = rows[0];
        Assert.Equal(@"users\bob\Documents\a.txt", plain.RelPath);
        Assert.Equal(plain.RelPath, plain.StoredRelPath);
        Assert.Equal(Times, plain.Times);
        Assert.Equal(DateTimeKind.Utc, plain.Times.ModifiedUtc.Kind);
        Assert.Equal(EntryStatus.Planned, plain.Status);
        Assert.True(plain.Id > 0);
        var renamed = rows[1];
        Assert.Equal(@"users\bob\Documents\aux (renamed).txt", renamed.StoredRelPath);
        Assert.Equal("reserved name", renamed.NameNote);
        Assert.Equal(EntryKind.Junction, rows[2].Kind);
        Assert.Equal(@"C:\Elsewhere", rows[2].LinkTarget);
        Assert.Equal(FileAttributes.ReparsePoint | FileAttributes.Directory, rows[2].Attrs);
    }

    [Fact]
    public void Planning_again_keeps_one_row_and_a_copied_file_stays_copied_only_while_unchanged()
    {
        using var store = BackupStore.Open(DbPath);
        store.UpsertPlanned([File("same.txt"), File("grown.txt"), File("touched.txt"), File("failed.txt")]);
        var ids = store.Entries().ToDictionary(e => e.RelPath, e => e.Id);
        foreach (var name in new[] { "same.txt", "grown.txt", "touched.txt" })
            store.MarkCopied(ids[name], "00000000000000aa", 10, Times);
        store.MarkFailed(ids["failed.txt"], "locked");
        store.Flush();

        var later = Times with { ModifiedUtc = Times.ModifiedUtc.AddSeconds(1) };
        store.UpsertPlanned([File("same.txt"), File("grown.txt", size: 11), File("touched.txt", times: later), File("failed.txt"), File("new.txt")]);

        var rows = store.Entries().ToDictionary(e => e.RelPath);
        Assert.Equal(5, rows.Count);
        Assert.Equal(ids["same.txt"], rows["same.txt"].Id);
        Assert.Equal(EntryStatus.Copied, rows["same.txt"].Status);
        Assert.Equal("00000000000000aa", rows["same.txt"].HashXx3);
        foreach (var changed in new[] { "grown.txt", "touched.txt", "failed.txt", "new.txt" })
        {
            Assert.Equal(EntryStatus.Planned, rows[changed].Status);
            Assert.Null(rows[changed].HashXx3);
            Assert.Null(rows[changed].Error);
        }
        Assert.Equal(11, rows["grown.txt"].Size);
        Assert.Equal(later, rows["touched.txt"].Times);
        Assert.Single(store.Entries(status: EntryStatus.Copied));
    }

    [Fact]
    public void A_copied_file_whose_stored_name_changed_is_copied_again()
    {
        // A new sibling can move a mapped name ("README (2).md"): the copy made last time sits under the old name.
        using var store = BackupStore.Open(DbPath);
        store.UpsertPlanned([File("a.md") with { StoredPath = "a (2).md" }, File("b.md")]);
        foreach (var e in store.Entries()) store.MarkCopied(e.Id, "00000000000000aa", 10, Times);
        store.Flush();
        store.UpsertPlanned([File("a.md") with { StoredPath = "a (3).md" }, File("b.md")]);
        var rows = store.Entries().ToDictionary(e => e.RelPath);
        Assert.Equal((EntryStatus.Planned, "a (3).md"), (rows["a.md"].Status, rows["a.md"].StoredPath));
        Assert.Equal(EntryStatus.Copied, rows["b.md"].Status);
    }

    [Fact]
    public void A_row_can_be_planned_again_and_its_sidecar_recorded()
    {
        using var store = BackupStore.Open(DbPath);
        store.UpsertPlanned([File("a.txt")]);
        var id = store.Entries().Single().Id;
        store.MarkCopied(id, "00000000000000aa", 10, Times, hasSidecar: true);
        store.Flush();
        Assert.True(store.Entries().Single().HasSidecar);
        store.MarkPlanned(id, "The copy did not match when it was checked again.");
        store.Flush();
        var row = store.Entries().Single();
        Assert.Equal((EntryStatus.Planned, null, "The copy did not match when it was checked again."), (row.Status, row.HashXx3, row.Error));
    }

    [Fact]
    public void Copy_results_are_committed_in_batches_of_500_rows()
    {
        using var store = BackupStore.Open(DbPath, new ManualTime());
        store.UpsertPlanned(Enumerable.Range(0, 600).Select(i => File($"f{i}.txt")));
        var ids = store.Entries().Select(e => e.Id).ToList();
        for (int i = 0; i < 499; i++) store.MarkCopied(ids[i], "0000000000000001", 10, Times);
        Assert.Equal(0, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'copied'"));
        store.MarkCopied(ids[499], "0000000000000001", 10, Times);
        Assert.Equal(500, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'copied'"));
        store.MarkFailed(ids[500], "read error");
        Assert.Equal(0, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'failed'"));
        store.Flush();
        Assert.Equal(1, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'failed'"));
    }

    [Fact]
    public void A_batch_is_committed_one_second_after_its_first_row()
    {
        var time = new ManualTime();
        using var store = BackupStore.Open(DbPath, time);
        store.UpsertPlanned([File("a.txt")]);
        store.MarkSkipped(store.Entries().Single().Id, "cloud-only file");
        Assert.Equal(0, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'skipped'"));
        Assert.Equal(TimeSpan.FromSeconds(1), time.LastDue);
        time.Fire();
        Assert.Equal(1, ScalarOnSecondConnection("SELECT count(*) FROM entries WHERE status = 'skipped'"));
        Assert.Equal("cloud-only file", store.Entries().Single().Error);
    }

    [Fact]
    public void Disposing_commits_and_releases_the_file_without_a_wal()
    {
        var store = BackupStore.Open(DbPath);
        store.UpsertPlanned([File("a.txt")]);
        store.MarkCopied(store.Entries().Single().Id, "0000000000000001", 10, Times);
        store.Dispose();
        Assert.False(System.IO.File.Exists(DbPath + "-wal"));
        var moved = DbPath + ".moved";
        System.IO.File.Move(DbPath, moved);
        System.IO.File.Move(moved, DbPath);
        using var again = BackupStore.OpenReadOnly(DbPath);
        Assert.Equal(EntryStatus.Copied, again.Entries().Single().Status);
    }

    [Fact]
    public void Meta_users_quarantine_and_payloads_round_trip()
    {
        using (var store = BackupStore.Open(DbPath))
        {
            store.SetMeta("source_pc", "OLDPC");
            store.SetMeta("source_pc", "OLDPC2");
            store.AddUser(new BackupUser("S-1-5-21-1-2-3-1001", "bob", @"C:\Users\bob", Selected: true));
            store.AddQuarantine(new QuarantineRow(@"C:\Users\bob\Downloads\setup.exe", 1234, new string('a', 64), "extension", "Valid", "Contoso", OptedIn: false));
            store.SetOptIn(@"C:\Users\bob\Downloads\setup.exe", true);
            store.SavePayload("apps", "apps.json", """{"n":1}""");
        }
        using var ro = BackupStore.OpenReadOnly(DbPath);
        Assert.Equal("OLDPC2", ro.GetMeta("source_pc"));
        Assert.Null(ro.GetMeta("missing"));
        Assert.Equal("bob", Assert.Single(ro.Users()).Name);
        var q = Assert.Single(ro.Quarantine());
        Assert.True(q.OptedIn);
        Assert.Equal("Contoso", q.Signer);
        Assert.Equal("""{"n":1}""", ro.Payload("apps", "apps.json"));
        Assert.Null(ro.Payload("apps", "other"));
    }

    [Fact]
    public void A_backup_that_is_not_ours_is_opened_read_only_and_hardened()
    {
        using (var store = BackupStore.Open(DbPath)) store.UpsertPlanned([File("a.txt")]);
        using var ro = BackupStore.OpenReadOnly(DbPath);
        Assert.True(ro.IsReadOnly);
        Assert.Single(ro.Entries());
        Assert.ThrowsAny<Exception>(() => ro.SetMeta("k", "v"));
        Assert.ThrowsAny<Exception>(() => ro.UpsertPlanned([File("b.txt")]));
        using var check = BackupStore.Open(DbPath);
        Assert.Null(check.GetMeta("k"));
        Assert.Single(check.Entries());
    }

    [Fact]
    public void A_tampered_backup_whose_entries_table_is_a_view_is_refused()
    {
        using (var c = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE real_entries(x);
                CREATE VIEW entries AS SELECT * FROM real_entries a, real_entries b, real_entries c;
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }
        var e = Assert.Throws<InvalidDataException>(() => BackupStore.OpenReadOnly(DbPath));
        Assert.Contains("view", e.Message);
    }

    [Fact]
    public void A_file_that_is_not_a_backup_is_refused_read_only()
    {
        using (var c = new SqliteConnection($"Data Source={DbPath};Pooling=False")) { c.Open(); }
        Assert.Throws<InvalidDataException>(() => BackupStore.OpenReadOnly(DbPath));
    }

    [Fact]
    public void Upgrades_run_in_order_each_in_its_own_transaction()
    {
        using (var store = BackupStore.Open(DbPath, null, [])) store.UpsertPlanned([File("a.txt")]);          // a format 1 file

        // A broken upgrade leaves the file as it was.
        Assert.ThrowsAny<SqliteException>(() => BackupStore.Open(DbPath, null, ["ALTER TABLE entries ADD COLUMN extra TEXT; THIS IS NOT SQL;"]));
        Assert.Equal(1, ScalarOnSecondConnection("PRAGMA user_version"));
        Assert.Equal(0, ScalarOnSecondConnection("SELECT count(*) FROM pragma_table_info('entries') WHERE name = 'extra'"));

        using (var upgraded = BackupStore.Open(DbPath, null, ["ALTER TABLE entries ADD COLUMN extra TEXT;", "CREATE TABLE v3_table(x);"]))
        {
            Assert.Equal(3, upgraded.SchemaVersion);
            Assert.Single(upgraded.Entries());
        }
        Assert.Equal(1, ScalarOnSecondConnection("SELECT count(*) FROM pragma_table_info('entries') WHERE name = 'extra'"));
        Assert.Equal(1, ScalarOnSecondConnection("SELECT count(*) FROM sqlite_master WHERE name = 'v3_table'"));
    }

    [Fact]
    public void A_format_1_backup_keeps_its_quarantine_list_and_new_rows_keep_the_old_PCs_path()
    {
        const string read = @"E:\Users\bob\Downloads\setup.exe", original = @"C:\Users\bob\Downloads\setup.exe";
        using (var c = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();      // format 1, as PCPorter wrote it before the original path was kept
            cmd.CommandText = """
                CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE users(old_sid TEXT PRIMARY KEY, name TEXT NOT NULL, profile_path TEXT, selected INTEGER NOT NULL);
                CREATE TABLE entries(id INTEGER PRIMARY KEY, item_id TEXT NOT NULL, rel_path TEXT NOT NULL, stored_path TEXT, name_note TEXT,
                  source_path TEXT NOT NULL, kind TEXT NOT NULL, size INTEGER NOT NULL, ctime_utc INTEGER NOT NULL, mtime_utc INTEGER NOT NULL,
                  atime_utc INTEGER NOT NULL, attrs INTEGER NOT NULL, hash_xx3 TEXT, link_target TEXT, hardlink_group TEXT,
                  has_sidecar INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL, error TEXT, UNIQUE(item_id, rel_path));
                CREATE TABLE quarantine(id INTEGER PRIMARY KEY, source_path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, sha256 TEXT NOT NULL,
                  reason TEXT NOT NULL, signature_status TEXT NOT NULL, signer TEXT, opted_in INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE item_payloads(item_id TEXT NOT NULL, key TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(item_id, key));
                CREATE TABLE restore_runs(run_id TEXT PRIMARY KEY, started_utc INTEGER NOT NULL, finished_utc INTEGER, target_pc TEXT,
                  status TEXT NOT NULL, restore_point_seq INTEGER);
                CREATE TABLE restore_actions(run_id TEXT NOT NULL, seq INTEGER NOT NULL, item_id TEXT NOT NULL, action_json TEXT NOT NULL,
                  status TEXT NOT NULL, error TEXT, undo_json TEXT, PRIMARY KEY(run_id, seq));
                CREATE TABLE user_pairs(run_id TEXT NOT NULL, old_sid TEXT NOT NULL, new_sid TEXT, mode TEXT NOT NULL, PRIMARY KEY(run_id, old_sid));
                INSERT INTO quarantine(source_path, size, sha256, reason, signature_status) VALUES ('E:\old.exe', 1, 'aa', 'extension', 'unsigned');
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }
        using (var old = BackupStore.OpenReadOnly(DbPath))          // a reader of an old backup: no original path, the read path is shown
        {
            var row = Assert.Single(old.Quarantine());
            Assert.Null(row.OriginalPath);
            Assert.Equal(@"E:\old.exe", row.Shown);
        }
        using (var store = BackupStore.Open(DbPath))                 // a top-up upgrades it
        {
            Assert.Equal(BackupStore.CurrentSchema, store.SchemaVersion);
            store.AddQuarantine(new QuarantineRow(read, 3, "bb", "extension", "unsigned", null, false) { OriginalPath = original });
        }
        using var reader = BackupStore.OpenReadOnly(DbPath);
        var rows = reader.Quarantine();
        Assert.Equal(2, rows.Count);
        Assert.Null(rows.Single(r => r.SourcePath == @"E:\old.exe").OriginalPath);
        var added = rows.Single(r => r.SourcePath == read);
        Assert.Equal(original, added.OriginalPath);
        Assert.Equal(original, added.Shown);
    }

    /// <summary>A clock whose one-shot timers fire only when the test says so.</summary>
    sealed class ManualTime : TimeProvider
    {
        TimerCallback? _callback;
        object? _state;
        public TimeSpan LastDue { get; private set; }
        public void Fire() => _callback?.Invoke(_state);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback; _state = state; LastDue = dueTime;
            return new Timer(this);
        }
        sealed class Timer(ManualTime owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) { owner.LastDue = dueTime; return true; }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
