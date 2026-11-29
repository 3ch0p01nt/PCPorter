using System.Text.Json;
using PCPorter.App.Infrastructure;
using PCPorter.App.Move;
using PCPorter.Core.Cli;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.4: <c>pcporter backup / restore / verify / undo</c> end to end, on the test mode's tools only (the fake old PC
/// drive, a temp "USB drive", the redirected new PC in a temp folder): the real tools never run here. Each command is
/// checked for its exit code and its JSON, and plan-only for writing nothing.
/// </summary>
[Collection("Console")]
public sealed class MoveCommandsTests : IDisposable
{
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pcporter-movecli");
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly MoveTools _tools;

    public MoveCommandsTests()
    {
        _drive.AddSettings();
        _drive.AddSecrets();
        _drive.AddAppData();
        _tools = MoveFixture.Tools(_root.FullName);
    }

    public void Dispose()
    {
        _drive.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TestKitTemp.Remove(_root.FullName);
    }

    string Usb => Directory.CreateDirectory(Path.Combine(_root.FullName, "usb")).FullName;
    string NewPcFiles => Path.Combine(_root.FullName, "newpc", "files");

    ConsoleCapture.Result Cli(bool elevated, params string[] args) =>
        ConsoleCapture.Run(() => CliApp.Run(args, elevated, MoveCommands.Create(elevated, () => _tools)));

    static JsonElement Summary(ConsoleCapture.Result r)
    {
        using var doc = JsonDocument.Parse(r.Out);
        return doc.RootElement.GetProperty("summary").Clone();
    }

    string BackUp()
    {
        var r = Cli(false, "backup", "--offline", _drive.Root, "--out", Usb, "--verify", "quick", "--json");
        Assert.True(r.Code == ExitCodes.Ok, r.Out + r.Err);
        return Summary(r).GetProperty("backupFolder").GetString()!;
    }

    static IReadOnlyList<string> Listing(string folder) => !Directory.Exists(folder) ? []
        : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f))
            .Select(f => $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Backup_of_the_old_drive_makes_a_private_case_folder_with_its_report_and_exit_0()
    {
        var r = Cli(false, "backup", "--offline", _drive.Root, "--out", Usb, "--users", "bob", "--verify", "quick", "--json");
        Assert.True(r.Code == ExitCodes.Ok, r.Out + r.Err);
        var s = Summary(r);
        var folder = s.GetProperty("backupFolder").GetString()!;
        Assert.StartsWith(Path.Combine(Usb, "PCPorter"), folder, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(s.GetProperty("report").GetString()));
        Assert.True(s.GetProperty("copied").GetInt32() > 10);
        Assert.Equal("quick", s.GetProperty("verify").GetProperty("mode").GetString());
        Assert.All(s.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("ok").GetBoolean(), i.ToString()));
    }

    [Fact]
    public void Backup_refusals_have_their_exit_codes_and_leave_nothing_behind()
    {
        // This PC needs administrator rights (and the test mode never reads this PC).
        Assert.Equal(ExitCodes.NotElevated, Cli(false, "backup", "--out", Usb).Code);
        // A user the old PC does not have.
        var unknown = Cli(false, "backup", "--offline", _drive.Root, "--out", Usb, "--users", "alice");
        Assert.Equal(ExitCodes.BadArguments, unknown.Code);
        Assert.Contains("alice", unknown.Err, StringComparison.Ordinal);
        // A backup onto the old drive itself is the owner's pick refused.
        Assert.Equal(ExitCodes.BadArguments, Cli(false, "backup", "--offline", _drive.Root, "--out", Path.Combine(_drive.Root, "backup")).Code);
        Assert.False(Directory.Exists(Path.Combine(_drive.Root, "backup")));
        // A verify level that does not exist is a parse error.
        Assert.Equal(ExitCodes.BadArguments, Cli(false, "backup", "--offline", _drive.Root, "--out", Usb, "--verify", "maybe").Code);
        Assert.Empty(Directory.GetFileSystemEntries(Usb));
    }

    [Fact]
    public void Restore_plan_only_prints_the_review_and_writes_nothing()
    {
        var backup = BackUp();
        // The redirected new PC makes its private hives on first use: open it once so only the plan-only run is measured.
        using (var s = new RestoreSession(_tools, NoGuidedSteps.Instance)) s.Open(RestoreFrom.BackupFolder, backup, default);
        var before = Listing(Path.Combine(_root.FullName, "newpc"));
        var ownBefore = Listing(Path.Combine(_root.FullName, "pcporter"));

        var r = Cli(false, "restore", "--from", backup, "--plan-only");
        Assert.True(r.Code == ExitCodes.Ok, r.Out + r.Err);
        using var doc = JsonDocument.Parse(r.Out);
        Assert.Equal(1, doc.RootElement.GetProperty("format").GetInt32());
        Assert.Contains(doc.RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == "files");
        Assert.Contains(doc.RootElement.GetProperty("pairs").EnumerateArray(), p => p.GetProperty("oldUser").GetString() == "bob");
        Assert.Contains("Nothing was written", r.Err, StringComparison.Ordinal);

        Assert.Equal(before.Where(f => !f.Contains(".dat", StringComparison.OrdinalIgnoreCase)), Listing(Path.Combine(_root.FullName, "newpc")).Where(f => !f.Contains(".dat", StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(Listing(NewPcFiles));
        Assert.Equal(ownBefore, Listing(Path.Combine(_root.FullName, "pcporter")));
        Assert.False(Directory.Exists(_tools.Paths().RunsRoot));
    }

    [Fact]
    public void Restore_then_undo_put_files_on_the_new_PC_and_take_them_back()
    {
        var backup = BackUp();
        var r = Cli(false, "restore", "--from", backup, "--json");
        Assert.True(r.Code is ExitCodes.Ok or ExitCodes.Partial, r.Out + r.Err);   // the test mode's winget fails its first install
        var s = Summary(r);
        var runId = s.GetProperty("runId").GetString()!;
        Assert.True(RestorePaths.IsRunId(runId));
        Assert.True(s.GetProperty("done").GetInt32() > 10);
        Assert.Contains(Listing(NewPcFiles), f => f.Contains(@"\Documents\", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(ExitCodes.BadArguments, Cli(false, "undo", "--run", "not-a-run").Code);
        Assert.Equal(ExitCodes.BadArguments, Cli(false, "undo", "--run", "20261128T101500Z_3fa2c1").Code);

        var u = Cli(false, "undo", "--run", runId, "--json");
        Assert.True(u.Code == ExitCodes.Ok, u.Out + u.Err);
        Assert.True(Summary(u).GetProperty("complete").GetBoolean());
        Assert.DoesNotContain(Listing(NewPcFiles), f => f.Contains(@"\Documents\", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(RunState.Undone, RestoreRuns.All(_tools.Paths()).Single(x => x.RunId == runId).State);

        var again = Cli(false, "undo", "--run", runId);
        Assert.Equal(ExitCodes.Ok, again.Code);
        Assert.Contains("already undone", again.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_finds_a_flipped_byte_with_full_but_not_with_quick_and_marks_it_for_the_next_top_up()
    {
        var backup = BackUp();
        Assert.Equal(ExitCodes.Ok, Cli(false, "verify", "--from", backup).Code);

        var copy = Directory.EnumerateFiles(Path.Combine(backup, "files"), "*", SearchOption.AllDirectories).First(f => new FileInfo(f).Length > 0);
        var bytes = File.ReadAllBytes(copy);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(copy, bytes);

        Assert.Equal(ExitCodes.Ok, Cli(false, "verify", "--from", backup, "--mode", "quick").Code);      // same size
        var full = Cli(false, "verify", "--from", backup, "--json");
        Assert.Equal(ExitCodes.Partial, full.Code);
        Assert.Single(Summary(full).GetProperty("problems").EnumerateArray());

        using var store = BackupStore.Open(BackupLayout.Db(backup));
        Assert.Contains(store.Entries(status: EntryStatus.Failed), e => e.Error?.StartsWith(BackupVerifier.FailedPrefix, StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Verify_of_a_folder_that_is_not_a_backup_is_refused_input()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root.FullName, "empty")).FullName;
        Assert.Equal(ExitCodes.BadArguments, Cli(false, "verify", "--from", empty).Code);
        Assert.False(File.Exists(BackupLayout.Db(empty)));                              // no backup.db was made by asking
        Assert.Equal(ExitCodes.BadArguments, Cli(false, "restore", "--from", empty, "--plan-only").Code);
    }

    [Fact]
    public void Restore_and_undo_need_administrator_rights_outside_the_test_mode()
    {
        Assert.True(MoveCommands.NeedsElevation(false, new MoveToolsProbe(false).Tools));
        Assert.False(MoveCommands.NeedsElevation(true, new MoveToolsProbe(false).Tools));
        Assert.False(MoveCommands.NeedsElevation(false, _tools));                        // the test mode needs none
    }

    /// <summary>The test mode's tools with IsTestMode switched (only the flag is read).</summary>
    sealed class MoveToolsProbe(bool testMode)
    {
        public MoveTools Tools { get; } = Copy(testMode);
        static MoveTools Copy(bool testMode)
        {
            var root = Directory.CreateTempSubdirectory("pcporter-movecli-probe");
            try
            {
                var t = MoveFixture.Tools(root.FullName);
                return new MoveTools
                {
                    IsTestMode = testMode, CanBackUpThisPc = t.CanBackUpThisPc, LiveSystem = t.LiveSystem, Snapshots = t.Snapshots, Volumes = t.Volumes,
                    Images = t.Images, FindOldDrives = t.FindOldDrives, BackupItems = t.BackupItems, Signatures = t.Signatures, Power = t.Power,
                    SourceDisks = t.SourceDisks, LiveSystemDrive = t.LiveSystemDrive, WorkFolderFor = t.WorkFolderFor, ComputerName = t.ComputerName,
                    SignedInSid = t.SignedInSid, SignedInName = t.SignedInName, CallerIsUser = t.CallerIsUser, OpenTarget = t.OpenTarget, Accounts = t.Accounts,
                    PreScan = t.PreScan, Revocation = t.Revocation, RestoreItems = t.RestoreItems, Paths = t.Paths, RestorePoints = t.RestorePoints, Tasks = t.Tasks,
                    Wifi = t.Wifi, InstalledApps = t.InstalledApps, Imports = t.Imports, IsAdministrator = t.IsAdministrator, NewStagingFolder = t.NewStagingFolder,
                    ReadablePagesRoot = t.ReadablePagesRoot,
                };
            }
            finally { TestKitTemp.Remove(root.FullName); }
        }
    }

    // ---- the exit codes as rules ----

    static BackupJobResult Job(BackupRunResult? run, bool itemsOk = true) =>
        new(new PreflightResult([], false, null), run, [new ItemOutcome("files", itemsOk, itemsOk ? null : "boom")]);

    static BackupRunResult RunOf(int failed = 0, BackupPause? pause = null, bool cancelled = false) => new(10, 10 - failed, 0, failed, 100, 0, 0, pause, cancelled);

    [Fact]
    public void Backup_exit_codes()
    {
        Assert.Equal(ExitCodes.BadArguments, MoveCommands.BackupExit(Job(null)));
        Assert.Equal(ExitCodes.Ok, MoveCommands.BackupExit(Job(RunOf())));
        Assert.Equal(ExitCodes.Partial, MoveCommands.BackupExit(Job(RunOf(failed: 2))));
        Assert.Equal(ExitCodes.Partial, MoveCommands.BackupExit(Job(RunOf(), itemsOk: false)));
        Assert.Equal(ExitCodes.Partial, MoveCommands.BackupExit(Job(RunOf(pause: new BackupPause(PauseKind.TargetGone, "The drive is gone.")))));
        Assert.Equal(ExitCodes.Cancelled, MoveCommands.BackupExit(Job(RunOf(cancelled: true))));
    }

    static RestoreRunResult Restored(bool stopped = false, ActionStatus status = ActionStatus.Done, IReadOnlyList<string>? problems = null) =>
        new("20261128T101500Z_3fa2c1", stopped ? RunState.Pending : RunState.Done, null,
            [new JournalAction(1, "files", "k", "label", "{}", status, null)], stopped) { Problems = problems ?? [] };

    [Fact]
    public void Restore_and_verify_exit_codes()
    {
        Assert.Equal(ExitCodes.Ok, MoveCommands.RestoreExit(Restored(), cancelled: false));
        Assert.Equal(ExitCodes.Partial, MoveCommands.RestoreExit(Restored(status: ActionStatus.Failed), cancelled: false));
        Assert.Equal(ExitCodes.Partial, MoveCommands.RestoreExit(Restored(problems: ["a policy stayed"]), cancelled: false));
        Assert.Equal(ExitCodes.Partial, MoveCommands.RestoreExit(Restored(stopped: true), cancelled: false));
        Assert.Equal(ExitCodes.Cancelled, MoveCommands.RestoreExit(Restored(stopped: true), cancelled: true));
        Assert.Equal(ExitCodes.Ok, MoveCommands.VerifyExit(new VerifyResult(VerifyMode.Full, 5, [])));
        Assert.Equal(ExitCodes.Partial, MoveCommands.VerifyExit(new VerifyResult(VerifyMode.Full, 5, [new VerifyProblem("a", "b")])));
    }
}
