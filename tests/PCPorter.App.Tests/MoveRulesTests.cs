using PCPorter.App.Infrastructure;
using PCPorter.App.Move;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Tests;

/// <summary>Task 6.1: the Move page's decisions (Finish my move, the sign-in task's admin check, the test mode's folder) and its wording.</summary>
public sealed class MoveRulesTests
{
    const string Me = "S-1-5-21-1-2-3-1001", Other = "S-1-5-21-1-2-3-1002", Old = "S-1-5-21-9-9-9-1001";

    static KeptRun Run(RunState state, params PairRecord[] pairs) => new(new RunInfo("20261128T101500Z_3fa2c1", "backup", state, null), pairs, null);

    [Fact]
    public void Finish_my_move_is_offered_when_an_old_user_waits_for_this_account()
    {
        Assert.True(MoveRules.FinishMyMoveWaiting([Run(RunState.Done, new PairRecord(Old, "bob", PairMode.FinishMyMove, Me))], Me));
    }

    [Fact]
    public void Finish_my_move_is_offered_to_an_account_another_account_restored_around()
    {
        // The admin restored bob into the admin's own account; a later account (anna) may have an old user of her name.
        Assert.True(MoveRules.FinishMyMoveWaiting([Run(RunState.Done, new PairRecord(Old, "bob", PairMode.Pair, Other))], Me));
    }

    [Fact]
    public void Finish_my_move_is_not_offered_to_the_account_that_was_restored_nor_after_an_undo_nor_without_runs()
    {
        Assert.False(MoveRules.FinishMyMoveWaiting([Run(RunState.Done, new PairRecord(Old, "bob", PairMode.Pair, Me))], Me));
        Assert.False(MoveRules.FinishMyMoveWaiting([Run(RunState.Undone, new PairRecord(Old, "bob", PairMode.FinishMyMove, Me))], Me));
        Assert.False(MoveRules.FinishMyMoveWaiting([Run(RunState.Done, new PairRecord(Old, "bob", PairMode.Skip, null))], Me));
        Assert.False(MoveRules.FinishMyMoveWaiting([], Me));
    }

    [Fact]
    public void The_paired_account_is_an_admin_when_PCPorter_runs_elevated_as_it_or_it_is_in_the_Administrators_group()
    {
        static IReadOnlySet<string> None() => new HashSet<string>();
        static IReadOnlySet<string> OtherIsAdmin() => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Other };
        Assert.True(MoveRules.PairedIsAdmin(elevated: true, differ: false, Me, Me, None));
        Assert.False(MoveRules.PairedIsAdmin(elevated: false, differ: false, Me, Me, None));          // a debug build, not elevated: no proof
        Assert.False(MoveRules.PairedIsAdmin(elevated: true, differ: true, Me, Me, None));            // another admin's password at the UAC prompt
        Assert.True(MoveRules.PairedIsAdmin(elevated: true, differ: true, Other, Me, OtherIsAdmin));
        Assert.False(MoveRules.PairedIsAdmin(elevated: true, differ: true, Me, Other, OtherIsAdmin));
    }

    [Theory]
    [InlineData(30, "less than a minute left")]
    [InlineData(61, "about 2 minutes left")]
    [InlineData(60 * 59, "about 59 minutes left")]
    [InlineData(3600, "about 1 hour left")]
    [InlineData(3600 * 2 + 600, "about 2 hours 10 minutes left")]
    [InlineData(3600 + 59 * 60 + 50, "about 2 hours left")]
    public void Time_left_reads_naturally(int seconds, string expected) => Assert.Equal(expected, MoveRules.TimeLeft(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Time_left_is_unknown_until_the_speed_is_known() => Assert.Null(MoveRules.TimeLeft(null));

    [Fact]
    public void The_progress_line_has_counts_speed_and_time_left_and_the_bar_counts_files_too()
    {
        var p = new BackupProgress(BackupPhase.Copying, 10, 20, 50L << 20, 100L << 20, 5e6, TimeSpan.FromMinutes(3));
        var line = MoveRules.BackupLine(p);
        Assert.StartsWith("Copying: 10 of 20 files, ", line, StringComparison.Ordinal);
        Assert.Contains("/s", line, StringComparison.Ordinal);
        Assert.EndsWith("about 3 minutes left", line, StringComparison.Ordinal);
        Assert.Equal(50, MoveRules.Percent(p)!.Value, 3);
        Assert.Null(MoveRules.Percent(p with { Phase = BackupPhase.Verifying }));
        Assert.StartsWith("Paused. The backup drive is full.", MoveRules.BackupLine(p with { Phase = BackupPhase.Paused, Message = "The backup drive is full." }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ms-settings:appsfeatures", true)]
    [InlineData("ms-settings:network-wifi", true)]
    [InlineData("ms-settings:", false)]
    [InlineData("ms-settings:apps&x=1", false)]
    [InlineData("ms-settings:apps features", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("MS-SETTINGS:appsfeatures", false)]
    public void Only_plain_Settings_pages_are_opened(string uri, bool ok) => Assert.Equal(ok, MoveRules.IsSettingsPage(uri));

    [Fact]
    public void The_test_mode_runs_only_in_an_existing_folder_inside_the_temp_folder()
    {
        var temp = Path.GetTempPath();
        var inside = Directory.CreateTempSubdirectory("pcporter-movefixture");
        try
        {
            Assert.Null(MoveFixture.Refusal(inside.FullName, temp));
            Assert.NotNull(MoveFixture.Refusal(Path.Combine(inside.FullName, "missing"), temp));
            Assert.NotNull(MoveFixture.Refusal(temp, temp));                                              // the temp folder itself: not inside it
            Assert.NotNull(MoveFixture.Refusal(@"C:\Windows", temp));
            Assert.NotNull(MoveFixture.Refusal(Path.Combine(temp, "..", "x"), temp));
            Assert.Throws<InvalidOperationException>(() => MoveFixture.Tools(@"C:\Windows"));
        }
        finally { inside.Delete(true); }
    }

    [Fact]
    public void The_test_mode_never_backs_up_this_PC_and_its_new_PC_is_a_redirected_target()
    {
        var root = Directory.CreateTempSubdirectory("pcporter-movefixture");
        try
        {
            var tools = MoveFixture.Tools(root.FullName);
            Assert.True(tools.IsTestMode);
            Assert.False(tools.CanBackUpThisPc);
            Assert.Throws<InvalidOperationException>(() => tools.LiveSystem());
            Assert.Throws<InvalidOperationException>(() => tools.Snapshots.Create(@"C:\"));
            Assert.Throws<IOException>(() => tools.Images.MountReadOnly(@"C:\image.vhdx"));
            Assert.Empty(tools.FindOldDrives());                                                        // no fake old drive exported yet
            Assert.StartsWith(root.FullName, tools.Paths().RunsRoot, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(root.FullName, tools.ReadablePagesRoot(), StringComparison.OrdinalIgnoreCase);
            Assert.Null(tools.SignInExe);
            using var target = (Migration.Target.RealTargetSystem)tools.OpenTarget();
            Assert.True(target.IsRedirected);
            Assert.True(tools.RestorePoints()!.ProtectionOn());
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); TestKitTemp.Remove(root.FullName); }
    }

    [Fact]
    public void Only_the_sign_in_tasks_resume_argument_opens_the_window_instead_of_the_command_line()
    {
        Assert.True(Program.IsResume(["--resume", "20261128T101500Z_3fa2c1"]));
        Assert.False(Program.IsResume(["--resume"]));
        Assert.False(Program.IsResume(["--resume", ""]));
        Assert.False(Program.IsResume(["scan", "--out", "E:\\"]));
        Assert.False(Program.IsResume([]));
    }

    [Fact]
    public void A_restore_page_opens_only_from_inside_the_readable_pages_folder()
    {
        var root = Directory.CreateTempSubdirectory("pcporter-pages");
        try
        {
            var page = Path.Combine(root.FullName, "20261128T101500Z_3fa2c1", "Migration.html");
            Directory.CreateDirectory(Path.GetDirectoryName(page)!);
            File.WriteAllText(page, "<html></html>");
            Assert.True(CaseLinks.IsPageIn(page, root.FullName));
            Assert.False(CaseLinks.IsPageIn(page, Path.Combine(root.FullName, "other")));
            Assert.False(CaseLinks.IsPageIn(Path.Combine(root.FullName, "x", "..", "..", "evil.html"), root.FullName));
            Assert.False(CaseLinks.IsPageIn(Path.ChangeExtension(page, ".exe"), root.FullName));
            Assert.False(CaseLinks.IsPageIn(Path.Combine(root.FullName, "missing.html"), root.FullName));
            Assert.False(CaseLinks.IsPageIn(root.FullName + "Migration.html", root.FullName));          // a sibling folder that starts with the same name
        }
        finally { root.Delete(true); }
    }
}

/// <summary>Removes a temp tree whose test hives may still be closing.</summary>
static class TestKitTemp
{
    public static void Remove(string path)
    {
        for (int i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
