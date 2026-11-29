using System.Xml.Linq;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.8: the sign-in task (spike 0.9) and the admin-only, hash-checked EXE copy it starts; created and removed in a
/// fake Task Scheduler (no real task is ever made), journalled, undone. Hard rule 13: nothing elevated starts from a
/// place the user can change.
/// </summary>
public sealed class SignInTaskTests : IDisposable
{
    const string Sid = "S-1-5-21-9999-8888-7777-1001";
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-signin");
    readonly FakeTasks _tasks = new();
    readonly RestoreJournal _journal;
    string Bin => Path.Combine(_dir.FullName, "programdata", "bin");
    string Exe => Path.Combine(_dir.FullName, "usb", "PCPorter.exe");

    public SignInTaskTests()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Path.GetDirectoryName(Exe)!);
        File.WriteAllBytes(Exe, [0x4D, 0x5A, 1, 2, 3]);
        _journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run"));
    }

    public void Dispose()
    {
        _journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>A Task Scheduler in memory: registering here starts nothing.</summary>
    public sealed class FakeTasks : ITaskScheduler
    {
        public Dictionary<string, (string Xml, string User)> Tasks { get; } = [];
        public bool Exists(string name) => Tasks.ContainsKey(name);
        public void Register(string name, string xml, string userSid) => Tasks[name] = (xml, userSid);
        public void Delete(string name) => Tasks.Remove(name);
    }

    /// <summary>Stands in for the elevated check: only the "programdata" tree counts as admin-only.</summary>
    sealed class AdminOnlyUnder(string root) : IAdminOwnership
    {
        public bool IsAdminOnly(string path) => Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    IAdminOwnership Admin => new AdminOnlyUnder(Path.Combine(_dir.FullName, "programdata"));

    [Fact]
    public void For_an_admin_the_task_starts_the_admin_only_copy_with_the_spike_s_settings()
    {
        var r = SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, pairedIsAdmin: true, Exe, Bin, Admin);

        Assert.True(r.Made, r.Why);
        var copy = Path.Combine(Bin, SignInTask.ExeName);
        Assert.Equal(copy, r.ExePath);
        Assert.Equal(File.ReadAllBytes(Exe), File.ReadAllBytes(copy));
        var (xml, user) = _tasks.Tasks[SignInTask.TaskName];
        Assert.Equal(Sid, user);
        var doc = XDocument.Parse(xml);
        string V(string name) => doc.Descendants().Single(e => e.Name.LocalName == name).Value;
        Assert.Equal(copy, V("Command"));                                           // never the USB stick
        Assert.Equal("--resume 20261128T101500Z_abc123", V("Arguments"));
        Assert.Equal((Sid, "PT30S"), (doc.Descendants().Single(e => e.Name.LocalName == "LogonTrigger").Elements().Single(e => e.Name.LocalName == "UserId").Value, V("Delay")));
        Assert.Equal(("InteractiveToken", "HighestAvailable"), (V("LogonType"), V("RunLevel")));
        Assert.Equal(("false", "false", "PT0S", "IgnoreNew"), (V("DisallowStartIfOnBatteries"), V("StopIfGoingOnBatteries"), V("ExecutionTimeLimit"), V("MultipleInstancesPolicy")));
        Assert.Null(SignInTask.Verify(copy, _journal.Meta(SignInTask.HashMeta)!, Admin));
        Assert.Equal([JournalStep.Bin, JournalStep.Task], _journal.Rows().Select(x => x.Step.Kind));
        Assert.All(_journal.Rows(), x => Assert.Equal(RowState.Done, x.State));
    }

    [Fact]
    public void A_standard_user_gets_no_task_and_finish_my_move_stays_a_manual_start()
    {
        var r = SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, pairedIsAdmin: false, Exe, Bin, Admin);
        Assert.False(r.Made);
        Assert.Contains("Finish my move", r.Why, StringComparison.Ordinal);
        Assert.Empty(_tasks.Tasks);
        Assert.Empty(Directory.GetFiles(Bin));
        Assert.Empty(_journal.Rows());
    }

    [Fact]
    public void Removal_at_the_end_deletes_the_task_and_the_copy_and_leaves_nothing_to_undo()
    {
        SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, true, Exe, Bin, Admin);
        SignInTask.Remove(_journal, _tasks);
        Assert.Empty(_tasks.Tasks);
        Assert.Empty(Directory.GetFiles(Bin));
        Assert.All(_journal.Rows(), x => Assert.Equal(RowState.Settled, x.State));
    }

    [Fact]
    public void Undo_removes_the_task_and_the_copy()
    {
        SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, true, Exe, Bin, Admin);
        var r = RestoreUndo.Apply(_journal, new UndoStore(Path.Combine(_dir.FullName, "undo")), new FakeTargetSystem(), new UndoServices { Tasks = _tasks });
        Assert.True(r.Complete, string.Join("; ", r.Failures));
        Assert.Empty(_tasks.Tasks);
        Assert.Empty(Directory.GetFiles(Bin));
    }

    // ---- hard rule 13 ----

    [Fact]
    public void Nothing_starts_from_a_folder_the_user_can_change_by_the_real_ACL_check()
    {
        // A temp folder: owned and writable by this (non-admin) user. The real check must refuse it.
        var r = SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, true, Exe, Bin, AdminOwnership.Instance);
        Assert.False(r.Made);
        Assert.Contains("not administrators", r.Why, StringComparison.Ordinal);
        Assert.Empty(_tasks.Tasks);
        Assert.Empty(Directory.GetFiles(Bin));
        Assert.NotNull(SignInTask.Verify(Exe, new string('0', 64), AdminOwnership.Instance));
    }

    [Fact]
    public void The_copy_does_not_start_when_it_was_swapped_or_is_missing()
    {
        SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, true, Exe, Bin, Admin);
        var copy = Path.Combine(Bin, SignInTask.ExeName);
        var hash = _journal.Meta(SignInTask.HashMeta)!;
        File.WriteAllBytes(copy, [0x4D, 0x5A, 9]);
        Assert.Contains("not the PCPorter", SignInTask.Verify(copy, hash, Admin), StringComparison.Ordinal);
        File.Delete(copy);
        Assert.Contains("missing", SignInTask.Verify(copy, hash, Admin), StringComparison.Ordinal);
        Assert.NotNull(SignInTask.Verify(Exe, hash, Admin));                        // the original on the stick: not admin-only
    }

    [Fact]
    public void Every_task_the_run_makes_starts_an_admin_only_path()
    {
        // Rule 13 over the run: whatever is registered, its command is inside the admin-only bin folder.
        SignInTask.Create(_journal, _tasks, "20261128T101500Z_abc123", Sid, true, Exe, Bin, Admin);
        foreach (var (xml, _) in _tasks.Tasks.Values)
        {
            var command = XDocument.Parse(xml).Descendants().Single(e => e.Name.LocalName == "Command").Value;
            Assert.True(Admin.IsAdminOnly(command), command);
            Assert.StartsWith(Bin, command, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_real_scheduler_is_refused_inside_a_test_run() =>
        Assert.Throws<InvalidOperationException>(() => new WindowsTaskScheduler());
}
