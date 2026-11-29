using PCPorter.App.Move;
using PCPorter.Core;
using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.3: the restore wizard's steps without the window: open the backup, Defender's scan (the test mode's), the
/// pairing, the review tree, the run with its steps announced, Retry failed, "Did we miss anything?" with Fix (done
/// again although an earlier run did it), the readable copy of Migration.html, Undo, and the kept runs the Move page
/// reads. The new PC is the test mode's redirected target (temp files and private hives).
/// </summary>
public sealed class RestoreSessionTests : IDisposable
{
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pcporter-restoresession");
    readonly MoveTools _tools;
    readonly string _backup;

    public RestoreSessionTests()
    {
        _tools = MoveFixture.Tools(_root.FullName);
        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        drive.AddSecrets();
        drive.AddAppData();
        var r = BackupSessionTests.BackUp(_tools, drive.Root, Directory.CreateDirectory(Path.Combine(_root.FullName, "usb")).FullName, out _backup);
        Assert.NotNull(r.Run);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TestKitTemp.Remove(_root.FullName);
    }

    string NewPcProfile => Path.Combine(_root.FullName, "newpc", "files", "C", "Users", MoveFixture.UserName);

    static GuidedStepGate Owner()
    {
        var gate = new GuidedStepGate();
        gate.Asked += _ => gate.Answer(true);                         // the owner does every guided step at once
        return gate;
    }

    [Fact]
    public void A_backup_is_opened_scanned_paired_reviewed_restored_checked_fixed_and_undone()
    {
        using var s = new RestoreSession(_tools, Owner());
        s.Open(RestoreFrom.BackupFolder, Path.Combine(_root.FullName, "usb", "PCPorter"), default);   // the drive's PCPorter folder: its one backup
        Assert.Equal(_backup, s.Reader.ScanRoot);
        Assert.Empty(s.Unfinished());

        Assert.True(s.RunScan(default).CanRestore);
        var bob = Assert.Single(s.Pairs, p => p.Old.Name == "bob");
        Assert.Equal(PairMode.Pair, bob.Mode);
        Assert.Equal(MoveFixture.Sid, bob.Account?.Sid);

        var tree = ReviewNode.Build(s.BuildReview(default));
        Assert.Contains(tree, n => n.ItemId == "files");
        var selected = ReviewNode.Selected(tree);
        Assert.NotEmpty(selected);
        Assert.False(Directory.Exists(Path.Combine(NewPcProfile, "Documents")));                     // the review wrote nothing

        var steps = new List<(int Done, int Total, string Label)>();
        var r = s.Run(selected, RestoreHooks.None with { Step = (d, t, l) => steps.Add((d, t, l)) }, default);
        Assert.True(r.Done > 10, $"{r.Done} done, {r.Failed} failed");
        Assert.Equal(Enumerable.Range(0, steps.Count), steps.Select(x => x.Done));
        Assert.All(steps, x => Assert.Equal(selected.Count, x.Total));
        Assert.True(Directory.EnumerateFiles(Path.Combine(NewPcProfile, "Documents"), "*", SearchOption.AllDirectories).Any());
        if (r.Failed > 0) Assert.True(s.RetryFailed(RestoreHooks.None, default).Failed < r.Failed);

        // Migration.html: written in the admin-only run folder, copied where the signed-in user can open it.
        var page = s.ReadablePage(r.RunId, MoveFiles.Migration);
        Assert.NotNull(page);
        Assert.True(Infrastructure.CaseLinks.IsPageIn(page, _tools.ReadablePagesRoot()));

        // A restored file deleted since: "Did we miss anything?" finds it, and Fix brings it back (not skipped as done earlier).
        var names = selected.Where(a => a.ItemId == "files").Select(a => Path.GetFileName(a.Label)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = Directory.EnumerateFiles(Path.Combine(NewPcProfile, "Documents"), "*", SearchOption.AllDirectories).First(f => names.Contains(Path.GetFileName(f)));
        File.Delete(gone);
        var miss = s.CheckMissing(default);
        var row = Assert.Single(miss.Rows, m => !m.Here && m.Group == "Files" && m.Fix.Count > 0 && m.Detail.Contains(Path.GetFileName(gone), StringComparison.Ordinal));
        var fix = s.Fix(row.Fix, RestoreHooks.None, default);
        Assert.Equal(0, fix.Failed);
        Assert.DoesNotContain(fix.Actions, a => a.Note == RestoreRun.DoneEarlier);
        Assert.True(File.Exists(gone));

        // The kept runs say where the backup was (Continue, the sign-in task's start).
        var kept = KeptRuns.Read(s.Paths);
        Assert.Contains(kept, k => k.Run.RunId == r.RunId && KeptRuns.SourceOf(k) is { From: RestoreFrom.BackupFolder });

        foreach (var id in kept.Select(k => k.Run.RunId).Reverse()) Assert.True(s.Undo(id, default).Complete);
        Assert.False(File.Exists(gone));
        Assert.All(KeptRuns.Read(s.Paths), k => Assert.Equal(RunState.Undone, k.Run.State));
        Assert.False(MoveRules.FinishMyMoveWaiting(KeptRuns.Read(s.Paths), MoveFixture.Sid));
    }

    [Fact]
    public void Something_that_is_not_a_backup_is_refused_as_the_owners_pick()
    {
        using var s = new RestoreSession(_tools, Owner());
        var empty = Directory.CreateDirectory(Path.Combine(_root.FullName, "empty")).FullName;
        Assert.Throws<SourceRejectedException>(() => s.Open(RestoreFrom.BackupFolder, empty, default));
        Assert.Throws<InvalidOperationException>(() => s.Reader);
    }

    [Fact]
    public void The_sign_in_tasks_start_continues_only_a_pending_run_from_the_admin_only_copy()
    {
        var paths = _tools.Paths();
        Assert.NotNull(RestoreSession.ResumeRefusal(paths, "not-a-run", null, AdminOwnership.Instance));
        Assert.NotNull(RestoreSession.ResumeRefusal(paths, "20261128T101500Z_3fa2c1", null, AdminOwnership.Instance));  // not on this PC

        using var s = new RestoreSession(_tools, Owner());
        s.Open(RestoreFrom.BackupFolder, _backup, default);
        s.RunScan(default);
        var one = ReviewNode.Selected(ReviewNode.Build(s.BuildReview(default))).Where(a => a.ItemId == "files").Take(1).ToList();
        var pause = new RestorePause();
        pause.RequestPause();
        pause.Paused += pause.Stop;                                   // the owner stops at the first pause: the run stays pending
        var r = s.Run(one, RestoreHooks.None with { Control = pause }, default);
        Assert.True(r.Stopped);
        Assert.Equal(RunState.Pending, r.State);
        Assert.Contains(s.Unfinished(), u => u.RunId == r.RunId);
        var why = RestoreSession.ResumeRefusal(paths, r.RunId, Path.Combine(paths.BinFolder, "PCPorter.exe"), AdminOwnership.Instance);
        Assert.Contains("sign-in task", why, StringComparison.Ordinal);       // this run made none: PCPorter does not continue by itself

        var done = s.Continue(r.RunId, afterSignIn: false, RestoreHooks.None, default);
        Assert.NotEqual(RunState.Pending, done.State);
        Assert.Empty(s.Unfinished());
    }

    [Fact]
    public void A_run_stopped_at_a_guided_step_by_closing_PCPorter_continues_after_a_restart_and_retry_clears_its_failures()
    {
        string runId;
        using (var cts = new CancellationTokenSource())
        {
            var closing = new GuidedStepGate();
            closing.Asked += _ => cts.Cancel();                          // PCPorter closes while the run waits for the owner
            using var s = new RestoreSession(_tools, closing);
            s.Open(RestoreFrom.BackupFolder, _backup, default);
            s.RunScan(default);
            var selected = ReviewNode.Selected(ReviewNode.Build(s.BuildReview(default)));
            try { runId = s.Run(selected, RestoreHooks.None, cts.Token).RunId; }
            catch (OperationCanceledException) { runId = Assert.Single(s.Unfinished()).RunId; }
        }
        Assert.Equal(RunState.Pending, RestoreRuns.All(_tools.Paths()).Single(x => x.RunId == runId).State);

        // The next start: new tools (the test mode's fakes start again), the same backup, Continue.
        var restarted = MoveFixture.Tools(_root.FullName);
        using var again = new RestoreSession(restarted, Owner());
        again.Open(RestoreFrom.BackupFolder, _backup, default);
        Assert.Contains(again.Unfinished(), u => u.RunId == runId);
        again.RunScan(default);
        var r = again.Continue(runId, afterSignIn: false, RestoreHooks.None, default);
        Assert.NotEqual(RunState.Pending, r.State);
        if (r.Failed > 0)
        {
            var retry = again.RetryFailed(RestoreHooks.None, default);
            Assert.True(retry.Failed == 0, string.Join("; ", retry.Actions.Where(a => a.Status == ActionStatus.Failed).Select(a => $"{a.ItemId} {a.Label}: {a.Note}")));
        }
    }
}
