using Microsoft.Data.Sqlite;
using PCPorter.App.Move;
using PCPorter.Core;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 7.2: what the app reads at start-up and on the Move page (move-wizard.json, the runs kept on this PC) and the
/// backup the restore wizard opens. A broken move-wizard.json is forgotten and a damaged journal is left out, so the
/// app always starts (App.xaml.cs and the Move page only catch I/O, access, invalid-operation and SQLite errors); a
/// stranger's backup.db is refused ("Can't start: ..."), not a failure.
/// </summary>
public sealed class HostileMoveFilesTests : IDisposable
{
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pcporter-hostile-move");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestKitTemp.Remove(_root.FullName);
    }

    string MemoryFile => Path.Combine(_root.FullName, "move-wizard.json");

    const string RunA = "20261129T101500Z_aaaaaa";

    static readonly Type[] StartUpCatches = [typeof(IOException), typeof(UnauthorizedAccessException), typeof(InvalidOperationException), typeof(SqliteException)];

    const string Good = """
        {"Wizard":"backup","Step":4,"From":0,"SaveRoot":"E:\\","DriveRoot":"D:\\","LeftOut":["secrets"],"LeftOutFolders":[],"OnlyUsers":null,
         "Picks":["apps|winget|Git.Git|0"],"Verify":0,"RestoreSource":null,"SourcePath":null,"RunId":null,"SavedUtc":"2026-11-29T10:00:00Z"}
        """;

    public static TheoryData<string, string> Damage => new()
    {
        { "\"Picks\":[\"apps|winget|Git.Git|0\"]", "\"Picks\":[null]" },
        { "\"Picks\":[\"apps|winget|Git.Git|0\"]", "\"Picks\":null" },
        { "\"Picks\":[\"apps|winget|Git.Git|0\"]", "\"Picks\":[\"|\",\"||\",\"a|b|2\",\"\",\"a||1\"]" },
        { "\"LeftOut\":[\"secrets\"]", "\"LeftOut\":null" },
        { "\"LeftOut\":[\"secrets\"]", "\"LeftOut\":[null]" },
        { "\"LeftOutFolders\":[]", "\"LeftOutFolders\":null" },
        { "\"OnlyUsers\":null", "\"OnlyUsers\":[null]" },
        { "\"Wizard\":\"backup\"", "\"Wizard\":null" },
        { "\"Wizard\":\"backup\",", "" },
        { "\"Step\":4", "\"Step\":\"4\"" },
        { "\"Step\":4", "\"Step\":1e100" },
        { "\"From\":0", "\"From\":99" },
        { "\"From\":0", "\"From\":\"OtherDrive\"" },
        { "\"Verify\":0", "\"Verify\":-7" },
        { "\"SaveRoot\":\"E:\\\\\"", "\"SaveRoot\":\"\\u0000:\"" },
        { "\"SaveRoot\":\"E:\\\\\"", "\"SaveRoot\":5" },
        { "\"SavedUtc\":\"2026-11-29T10:00:00Z\"", "\"SavedUtc\":\"yesterday\"" },
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public void A_damaged_move_wizard_file_is_forgotten_and_never_stops_the_start_up(string field, string hostile)
    {
        Assert.Contains(field, Good);
        File.WriteAllText(MemoryFile, Good.Replace(field, hostile));
        StartUp();
    }

    [Fact]
    public void Garbage_truncated_deep_or_huge_move_wizard_files_are_forgotten()
    {
        Assert.NotNull(Load(Good));
        foreach (var text in Bounded.Truncations(Good, 100).Concat(Bounded.Garbage(60, 200, seed: 21).Select(b => System.Text.Encoding.Latin1.GetString(b)))
                     .Concat([new string('[', 100_000), "{\"Wizard\":\"backup\",\"Step\":4,\"LeftOut\":[" + string.Join(",", Enumerable.Repeat("\"x\"", 300_000)) + "]}"]))
        {
            File.WriteAllText(MemoryFile, text);
            StartUp();
        }
        // Bigger than the memory ever is (a few paths): not read at all.
        using (var fs = File.Create(MemoryFile)) fs.SetLength(200L << 20);
        Bounded.Allows(() => Assert.Null(new WizardMemory(MemoryFile).Load()), 4 * Bounded.MB);
        Assert.False(File.Exists(MemoryFile));
    }

    WizardState? Load(string json)
    {
        File.WriteAllText(MemoryFile, json);
        return new WizardMemory(MemoryFile).Load();
    }

    /// <summary>What App.xaml.cs does at start-up (HalfDoneMove): the memory, then the kept runs.</summary>
    void StartUp()
    {
        var paths = RestorePaths.Under(_root.FullName);
        Bounded.Allows(() =>
        {
            var state = new WizardMemory(MemoryFile).Load();
            WizardMemory.HalfDone(state, RestoreRuns.All(paths), 4, 4);
            state?.ToChoice();
        }, 16 * Bounded.MB, StartUpCatches);
    }

    [Fact]
    public void Damaged_kept_runs_never_stop_the_Move_page()
    {
        var paths = RestorePaths.Under(_root.FullName);
        using (var j = RestoreJournal.Open(paths.RunFolder(RunA)))
        {
            j.SetMeta(FinishMyMove.PairsMeta, "[null, {\"oldSid\": 5}]");
            j.SetMeta(KeptRuns.SourceMeta, "Nowhere|" + new string('x', 10_000));
            j.SetMeta("state", "pending");
        }
        using (var j = RestoreJournal.Open(paths.RunFolder("20261129T101600Z_bbbbbb"))) j.SetMeta(FinishMyMove.PairsMeta, "[{\"oldSid\":\"S-1-5-21-1\",\"mode\":\"pair\"}]");
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(paths.RunFolder("20261129T101600Z_bbbbbb"), RestoreJournal.FileName), Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 3";                          // a newer PCPorter's journal
            cmd.ExecuteNonQuery();
        }
        var garbage = Directory.CreateDirectory(paths.RunFolder("20261129T101700Z_cccccc")).FullName;
        File.WriteAllText(Path.Combine(garbage, RestoreJournal.FileName), new string('z', 4096));

        IReadOnlyList<KeptRun> kept = [];
        Bounded.Allows(() => kept = KeptRuns.Read(paths), 16 * Bounded.MB, StartUpCatches);
        var run = Assert.Single(kept);
        Assert.Empty(run.Pairs);
        Assert.Null(KeptRuns.SourceOf(run));
        File.WriteAllText(MemoryFile, """{"Wizard":"restore","Step":4,"RestoreSource":0,"SourcePath":"E:\\x"}""");
        StartUp();
    }

    [Fact]
    public void A_strangers_backup_db_is_refused_by_the_restore_wizard()
    {
        var tools = MoveFixture.Tools(Directory.CreateDirectory(Path.Combine(_root.FullName, "tools")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "usb", "PCPorter", "OLDPC_20261128T100000Z_abc123")).FullName;
        void Refused()
        {
            using var s = new RestoreSession(tools, new GuidedStepGate());
            Bounded.Refuses<SourceRejectedException>(() => s.Open(RestoreFrom.BackupFolder, folder, default), 32 * Bounded.MB);
        }
        File.WriteAllText(BackupLayout.Db(folder), "not a database");
        Refused();

        File.Delete(BackupLayout.Db(folder));
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = BackupLayout.Db(folder), Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta(key, value);
                CREATE TABLE users(old_sid, name, profile_path, selected);
                CREATE TABLE entries(id, item_id, rel_path, stored_path, name_note, source_path, kind, size, ctime_utc, mtime_utc, atime_utc, attrs,
                  hash_xx3, link_target, hardlink_group, has_sidecar, status, error);
                CREATE TABLE quarantine(id, source_path, size, sha256, reason, signature_status, signer, opted_in, original_path);
                CREATE TABLE item_payloads(item_id, key, json);
                INSERT INTO users VALUES ('S-1-5-21-1-2-3-1001', NULL, NULL, 1);
                PRAGMA user_version = 2;
                """;
            cmd.ExecuteNonQuery();
        }
        Refused();                                                             // a user without a name: read while pairing
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = BackupLayout.Db(folder), Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE users SET name = 'bob'; INSERT INTO item_payloads VALUES ('files', 'summary', '{\"roots\": [null]}');";
            cmd.ExecuteNonQuery();
        }
        Refused();                                                             // the files item's payload, read while pairing
    }
}
