using PCPorter.App.Move;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.5, page memory: what a move wizard keeps between app starts (atomically, only paths, ids and ticks) and which
/// saved state counts as a half-done run that reopens.
/// </summary>
public sealed class WizardMemoryTests : IDisposable
{
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pcporter-wizardmemory");

    public void Dispose() => TestKitTemp.Remove(_root.FullName);

    string File => Path.Combine(_root.FullName, "sub", "move-wizard.json");

    static RunInfo Run(string id, RunState state) => new(id, "backup", state, null);

    const string RunA = "20261128T101500Z_3fa2c1", RunB = "20261128T111500Z_aaaaaa";

    [Fact]
    public void A_backup_state_round_trips_and_is_written_without_a_temporary_file_left()
    {
        var memory = new WizardMemory(File);
        Assert.Null(memory.Load());
        var choice = new BackupChoice(BackupFrom.OtherDrive, @"E:\")
        {
            DriveRoot = @"D:\", Verify = VerifyMode.Quick,
            LeftOut = new HashSet<string>(["secrets"]),
            LeftOutFolders = new HashSet<string>([@"users\Public"], StringComparer.OrdinalIgnoreCase),
            Picks = new Dictionary<(string, string), bool> { [("apps", "winget|Git.Git")] = false, [("settings", "wallpaper")] = true },
        };
        memory.Save(WizardState.OfBackup(4, choice, folder: null));
        Assert.False(System.IO.File.Exists(File + ".tmp"));

        var back = memory.Load()!.ToChoice()!;
        Assert.Equal(BackupFrom.OtherDrive, back.From);
        Assert.Equal(@"E:\", back.SaveRoot);                                  // the case folder is not there: the drive
        Assert.Equal(@"D:\", back.DriveRoot);
        Assert.Equal(VerifyMode.Quick, back.Verify);
        Assert.Contains("secrets", back.LeftOut);
        Assert.Contains(@"users\public", back.LeftOutFolders);
        Assert.False(back.Picks[("apps", "winget|Git.Git")]);                // a key with a | in it survives
        Assert.True(back.Picks[("settings", "wallpaper")]);
    }

    [Fact]
    public void A_backup_goes_on_in_its_case_folder_while_that_is_still_a_backup()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "PCPorter", "OldPC_1")).FullName;
        var state = WizardState.OfBackup(4, new BackupChoice(BackupFrom.OtherDrive, _root.FullName) { DriveRoot = @"D:\" }, folder);
        Assert.Equal(_root.FullName, state.ToChoice()!.SaveRoot);              // no backup.db yet
        System.IO.File.WriteAllText(BackupLayout.Db(folder), "");
        Assert.Equal(folder, state.ToChoice()!.SaveRoot);
    }

    [Fact]
    public void A_damaged_memory_file_is_forgotten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, "{ not json");
        Assert.Null(new WizardMemory(File).Load());
        Assert.False(System.IO.File.Exists(File));
        System.IO.File.WriteAllText(File, """{"Wizard":"something-else","Step":4}""");
        Assert.Null(new WizardMemory(File).Load());
    }

    [Fact]
    public void Only_a_run_that_was_going_counts_as_half_done()
    {
        var backup = WizardState.OfBackup(4, new BackupChoice(BackupFrom.OtherDrive, @"E:\") { DriveRoot = @"D:\" }, null);
        Assert.Same(backup, WizardMemory.HalfDone(backup, [], backupRunStep: 4, restoreRunStep: 4));
        Assert.Null(WizardMemory.HalfDone(backup with { Step = 2 }, [], 4, 4));                   // still choosing: not half done
        Assert.Null(WizardMemory.HalfDone(backup with { SaveRoot = null }, [], 4, 4));            // nothing to go on with

        var restore = new WizardState(WizardState.Restore, 4) { RestoreSource = RestoreFrom.BackupFolder, SourcePath = @"E:\PCPorter\x", RunId = RunA };
        Assert.Same(restore, WizardMemory.HalfDone(restore, [Run(RunA, RunState.Pending)], 4, 4));
        Assert.Null(WizardMemory.HalfDone(restore, [Run(RunA, RunState.Done)], 4, 4));             // finished since
        Assert.Null(WizardMemory.HalfDone(restore, [Run(RunA, RunState.Undone), Run(RunB, RunState.Pending)], 4, 4));
        // The run's id was not known yet (PCPorter closed while it started): any pending run counts.
        Assert.NotNull(WizardMemory.HalfDone(restore with { RunId = null }, [Run(RunB, RunState.Pending)], 4, 4));
        Assert.Null(WizardMemory.HalfDone(restore with { RunId = null }, [Run(RunB, RunState.Done)], 4, 4));
        Assert.Null(WizardMemory.HalfDone(restore with { Step = 3 }, [Run(RunA, RunState.Pending)], 4, 4));
        Assert.Null(WizardMemory.HalfDone(null, [], 4, 4));
    }

    [Fact]
    public void The_test_mode_keeps_its_memory_in_its_own_temp_folder()
    {
        var tools = MoveFixture.Tools(_root.FullName);
        Assert.StartsWith(_root.FullName, tools.MemoryFile, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("PCPorter", "move-wizard.json"), WizardMemory.DefaultFile, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), WizardMemory.DefaultFile, StringComparison.OrdinalIgnoreCase);
    }
}
