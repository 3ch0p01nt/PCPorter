using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>The owner's side of a running restore: Pause, then Continue or stop (the run stays pending: Continue or Undo later).</summary>
public interface IRestoreControl
{
    bool PauseRequested { get; }
    /// <summary>Blocks until the owner presses Continue (true) or stops (false).</summary>
    bool WaitToContinue(CancellationToken ct);
}

/// <summary>No owner to ask: never pauses.</summary>
public sealed class NoRestorePause : IRestoreControl
{
    public static readonly NoRestorePause Instance = new();
    public bool PauseRequested => false;
    public bool WaitToContinue(CancellationToken ct) => false;
}

/// <summary>What a restore run needs. Everything with a default is a seam for tests.</summary>
public sealed record RestoreRunOptions
{
    /// <summary>The backup and the new PC (its target is not journalled: the run wraps it), with the pairs and the blocked rows.</summary>
    public required RestoreContext Context { get; init; }
    /// <summary>The restore halves of the items; an action whose item is missing stays planned.</summary>
    public required IReadOnlyList<IRestoreItem> Items { get; init; }
    public required RestorePaths Paths { get; init; }
    /// <summary>The actions the review ticked (a new run); null to continue a run whose journal has them.</summary>
    public IReadOnlyList<RestoreAction>? Selected { get; init; }
    /// <summary>The run to continue or retry; null starts a new one.</summary>
    public string? RunId { get; init; }
    /// <summary>Failed actions run again (each first rolled back): "Retry failed".</summary>
    public bool RetryFailed { get; init; }
    /// <summary>Null: no restore point step (the owner is told undo comes from the journal only).</summary>
    public IRestorePoints? RestorePoints { get; init; }
    public Func<bool> AskTurnOnProtection { get; init; } = () => false;
    /// <summary>The Defender pre-scan's result, applied before anything else: its findings are never restored.</summary>
    public PreScanResult? Scan { get; init; }
    public IRestoreControl Control { get; init; } = NoRestorePause.Instance;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>The sign-in task (task 3.8); null: none (Finish my move stays a manual start).</summary>
    public SignInOptions? SignIn { get; init; }
    /// <summary>
    /// Held on the dedicated writer thread for the files phase only (task 3.9): SeRestorePrivilege, so the paired
    /// account can be made the owner. Tests on the fake pass one that does nothing.
    /// </summary>
    public Func<IDisposable> WriterPrivilege { get; init; } = RestorePrivilege.EnableOnThisThread;
    /// <summary>
    /// This start comes after the paired user signed out and in again (the sign-in task started PCPorter, or the owner
    /// says so): the sign-out-first group runs (<see cref="RestorePhase.AfterSignIn"/>, task 4.6) and the one-time pins
    /// policies that sign-in applied are taken back. Otherwise a run with such work waits: it stays pending and keeps
    /// the sign-in task.
    /// </summary>
    public bool AfterSignIn { get; init; }
    /// <summary>
    /// "Fix" from "Did we miss anything?" (plan 10): the selected actions run again even when an earlier run of this
    /// backup did them (the owner deleted the file since, an app was removed). Without it such actions are skipped as
    /// done earlier.
    /// </summary>
    public bool Redo { get; init; }
}

/// <summary>What the sign-in task needs: the scheduler, PCPorter's running EXE, and whether the paired account is an administrator.</summary>
public sealed record SignInOptions(ITaskScheduler Tasks, string SourceExe, bool PairedIsAdmin)
{
    public IAdminOwnership Ownership { get; init; } = AdminOwnership.Instance;
}

/// <param name="Stopped">The owner stopped at a pause, or the run was cancelled: it stays pending (Continue or Undo).</param>
public sealed record RestoreRunResult(string RunId, RunState State, RestorePointResult? RestorePoint, IReadOnlyList<JournalAction> Actions, bool Stopped)
{
    /// <summary>The sign-in task made by this start of the run (null: none was asked for, or it was made before).</summary>
    public SignInTaskResult? SignIn { get; init; }
    /// <summary>Everything else is done; the sign-out-first group waits for the paired user's next sign-in (the run stays pending).</summary>
    public bool WaitingForSignIn { get; init; }
    /// <summary>What went wrong taking back the one-time policies after the sign-in (they stay; Continue tries again).</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
    /// <summary>Migration.html and the checklists in the run's folder, and what could not be written.</summary>
    public Reports.PagesResult? Pages { get; init; }
    public int Done => Actions.Count(a => a.Status == ActionStatus.Done);
    public int Failed => Actions.Count(a => a.Status == ActionStatus.Failed);
    public int Skipped => Actions.Count(a => a.Status == ActionStatus.Skipped);
}

/// <summary>A pending run the next start offers to Continue or Undo.</summary>
public sealed record RunInfo(string RunId, string? BackupId, RunState State, string? StartedUtc)
{
    /// <summary>Only the sign-out-first group is left: Continue after the paired user signed out and in again.</summary>
    public bool WaitingForSignIn { get; init; }
}

/// <summary>
/// One restore run (plan 8, task 3.7), in the plan's order: restore point, the pre-scan's findings applied, then the
/// items' actions by phase (apps, per-app data, files, Windows settings, shortcuts, best effort, checklist). Every change
/// goes through a <see cref="JournalledTarget"/>. The run is pending until its last action: Pause stops between actions,
/// Cancel and a crash or forced reboot leave it pending, and the next start offers Continue (this class again with the
/// run id) or Undo (<see cref="RestoreRuns.Undo"/>). An action left half done is rolled back before it runs again;
/// <see cref="RestoreRunOptions.RetryFailed"/> does the same for failed ones; an action done by an earlier run of the
/// same backup is skipped. The sign-out-first group (task 4.6) waits for a start after the paired user's next sign-in
/// (<see cref="RestoreRunOptions.AfterSignIn"/>); until it has run, the run stays pending and the sign-in task is kept.
/// </summary>
public sealed class RestoreRun(RestoreRunOptions options)
{
    public const string DoneEarlier = "Already restored by an earlier run of this backup.";
    public const string BlockedByDefender = "Microsoft Defender found a threat in it; it is not restored.";

    public RestoreRunResult Run(CancellationToken ct = default)
    {
        var context = options.Context;
        var runId = options.RunId ?? RestorePaths.NewRunId(options.Time);
        var backupId = RestoreRuns.BackupIdOf(context.Backup);
        using var journal = RestoreJournal.Open(options.Paths.RunFolder(runId));
        if (journal.Meta("backup") is { } other && other != backupId) throw new InvalidOperationException("This run restores another backup.");
        if (journal.State == RunState.Undone) throw new InvalidOperationException("This run was undone; start a new one.");
        journal.SetMeta("backup", backupId);
        if (journal.Meta("started_utc") is null) journal.SetMeta("started_utc", options.Time.GetUtcNow().UtcDateTime.ToString("O"));
        if (journal.Meta(FinishMyMove.PairsMeta) is null) journal.SetMeta(FinishMyMove.PairsMeta, FinishMyMove.Record(context.Pairs));    // who waits for Finish my move
        journal.State = RunState.Pending;
        if (options.Selected is { } selected) journal.Plan(selected);

        var store = new UndoStore(options.Paths.UndoFolder(runId));
        var target = new JournalledTarget(context.Target, journal, store);
        var run = context with { Target = target };
        var undo = new UndoServices { Items = options.Items, Context = context, Tasks = options.SignIn?.Tasks };
        var earlier = options.Redo ? new HashSet<(string, string)>() : RestoreRuns.DoneKeys(options.Paths, backupId, runId);
        var blocked = options.Scan?.Blocked(context.Backup) ?? context.Blocked;
        var byId = options.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);

        RestorePointResult? point = null;
        SignInTaskResult? signIn = null;
        bool stopped = false, waiting = false;
        var problems = new List<string>();
        try
        {
            // 1. Restore point, once per run.
            if (journal.Meta("restore_point") is null)
            {
                point = options.RestorePoints is { } points ? RestorePointStep.Run(points, target, options.AskTurnOnProtection)
                    : new RestorePointResult(null, "No restore point was asked for. Undo comes from PCPorter's journal only.");
                journal.SetMeta("restore_point", point.Sequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none");
                journal.SetMeta("restore_point_note", point.Message);
            }

            // Before anything can force a restart: the sign-in task that reopens PCPorter (once while it is there).
            if (options.SignIn is { } s && !journal.Rows().Any(r => r.Step.Kind == JournalStep.Task && r.State is RowState.Pending or RowState.Done))
            {
                signIn = SignInTask.Create(journal, s.Tasks, runId, context.Target.UserSid, s.PairedIsAdmin, s.SourceExe, options.Paths.BinFolder, s.Ownership);
                journal.SetMeta("signin_note", signIn.Why);
            }

            // 2. The pre-scan's findings: never restored.
            if (options.Scan is { } scan) journal.SetMeta("prescan", scan.State.ToString().ToLowerInvariant());
            foreach (var a in journal.Actions().Where(a => a.Status is ActionStatus.Planned && blocked.Contains((a.ItemId, a.Key))))
                journal.SetAction(a.Id, ActionStatus.Skipped, BlockedByDefender);

            // 3. The items, phase by phase; the files on a dedicated writer thread that holds the privilege. The
            //    sign-out-first group only in a start after the paired user signed in again.
            foreach (var phase in Enum.GetValues<RestorePhase>())
            {
                if (phase == RestorePhase.AfterSignIn && !options.AfterSignIn) continue;
                var work = journal.Actions().Where(a => Runs(a) && byId.TryGetValue(a.ItemId, out var item) && item.Phase == phase).ToList();
                bool RunPhase()
                {
                    foreach (var a in work)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (options.Control.PauseRequested && !options.Control.WaitToContinue(ct)) return true;
                        if (earlier.Contains((a.ItemId, a.Key))) { journal.SetAction(a.Id, ActionStatus.Skipped, DoneEarlier); continue; }
                        RunOne(journal, store, target, run, undo, byId[a.ItemId], a, ct);
                    }
                    return false;
                }
                stopped = work.Count > 0 && phase == RestorePhase.Files ? RestorePrivilege.OnWriterThread(options.WriterPrivilege, RunPhase) : RunPhase();
                if (stopped) break;
            }
            if (!stopped)
            {
                if (options.AfterSignIn)
                {
                    var back = SignOutFirst.RemoveOneTime(journal, store, context.Target, ct);
                    problems.AddRange(back.Failures);
                }
                waiting = !options.AfterSignIn && (SignOutFirst.HasOneTime(journal)
                    || journal.Actions().Any(a => Runs(a) && byId.TryGetValue(a.ItemId, out var item) && item.Phase == RestorePhase.AfterSignIn));
                if (waiting || problems.Count > 0) journal.SetMeta(SignOutFirst.WaitingMeta, "signin");   // pending; the sign-in task stays
                else
                {
                    journal.SetMeta(SignOutFirst.WaitingMeta, null);
                    if (options.SignIn is { } done) SignInTask.Remove(journal, done.Tasks);       // the move is finished: nothing reopens PCPorter
                    journal.State = RunState.Done;
                }
            }
        }
        catch (OperationCanceledException) { stopped = true; }
        var pages = Reports.RestorePages.Write(options.Paths.RunFolder(runId), runId, journal, context.Backup, options.Time.GetUtcNow());
        return new RestoreRunResult(runId, journal.State, point, journal.Actions(), stopped) { SignIn = signIn, WaitingForSignIn = waiting, Problems = problems, Pages = pages };
    }

    bool Runs(JournalAction a) => a.Status is ActionStatus.Planned or ActionStatus.Pending || (options.RetryFailed && a.Status == ActionStatus.Failed);

    void RunOne(RestoreJournal journal, UndoStore store, JournalledTarget target, RestoreContext run, UndoServices undo, IRestoreItem item, JournalAction a,
        CancellationToken ct)
    {
        // Left half done by a crash or a failure: take back what it did before it runs again.
        if (a.Status is ActionStatus.Pending or ActionStatus.Failed)
        {
            var back = RestoreUndo.Apply(journal, store, options.Context.Target, undo, a.Id, ct);
            if (!back.Complete) { journal.SetAction(a.Id, ActionStatus.Failed, "Its earlier attempt could not be taken back: " + string.Join("; ", back.Failures)); return; }
        }
        journal.SetAction(a.Id, ActionStatus.Pending);
        target.ActionId = a.Id;
        try
        {
            var result = item.Restore(run, new RestoreAction(a.ItemId, a.Key, a.Label, a.Json), ct);
            if (result.Undo is { } u)
            {
                var seq = journal.Begin(a.Id, new JournalStep(JournalStep.Item, $"{u.ItemId}:{u.Key}") { ItemId = u.ItemId, ItemKey = u.Key, ItemJson = u.Json }, false);
                journal.Mark(seq, RowState.Done);
            }
            journal.SetAction(a.Id, result.Ok ? ActionStatus.Done : ActionStatus.Failed, result.Ok ? Join(result.Notes) : result.Error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                                      or System.Text.Json.JsonException or NotSupportedException)
        {
            journal.SetAction(a.Id, ActionStatus.Failed, e.Message);
        }
        finally { target.ActionId = null; }
    }

    static string? Join(IReadOnlyList<string> notes) => notes.Count == 0 ? null : string.Join(" ", notes);
}

/// <summary>The runs kept on this PC: the pending ones (Continue or Undo), what earlier runs of a backup restored, and undo of a run.</summary>
public static class RestoreRuns
{
    /// <summary>Identifies a backup across runs: its folder's name (unique: PC, time, random), or the old drive's root.</summary>
    public static string BackupIdOf(IBackupReader backup)
    {
        var root = Path.TrimEndingDirectorySeparator(backup.ScanRoot);
        var name = Path.GetFileName(root);
        return (string.IsNullOrEmpty(name) ? root : name).ToLowerInvariant();
    }

    public static IReadOnlyList<RunInfo> All(RestorePaths paths)
    {
        var list = new List<RunInfo>();
        if (!Directory.Exists(paths.RunsRoot)) return list;
        foreach (var dir in Directory.EnumerateDirectories(paths.RunsRoot).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(dir);
            if (!RestorePaths.IsRunId(id) || !File.Exists(Path.Combine(dir, RestoreJournal.FileName))) continue;
            // A journal of a newer PCPorter, or a damaged one, cannot be continued or undone here: not listed, so it
            // never stops the start-up, the Move page or the other runs from being read.
            try
            {
                using var j = RestoreJournal.Open(dir);
                list.Add(new RunInfo(id, j.Meta("backup"), j.State, j.Meta("started_utc")) { WaitingForSignIn = j.State == RunState.Pending && j.Meta(SignOutFirst.WaitingMeta) == "signin" });
            }
            catch (Exception e) when (e is InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        return list;
    }

    /// <summary>Runs left pending (stopped, cancelled, a crash or a forced reboot): the next start offers Continue or Undo.</summary>
    public static IReadOnlyList<RunInfo> Unfinished(RestorePaths paths) => All(paths).Where(r => r.State == RunState.Pending).ToList();

    /// <summary>The (item, key) of every action earlier runs of this backup restored and that was not undone.</summary>
    public static IReadOnlySet<(string ItemId, string Key)> DoneKeys(RestorePaths paths, string backupId, string exceptRunId)
    {
        var set = new HashSet<(string, string)>();
        foreach (var run in All(paths).Where(r => r.RunId != exceptRunId && r.BackupId == backupId && r.State != RunState.Undone))
        {
            using var j = RestoreJournal.Open(paths.RunFolder(run.RunId));
            foreach (var a in j.Actions().Where(a => a.Status == ActionStatus.Done)) set.Add((a.ItemId, a.Key));
        }
        return set;
    }

    /// <summary>
    /// Undoes a whole run (journal rows in reverse) on <paramref name="target"/> (the new PC, not journalled). When every
    /// row is undone the run is marked undone and its undo copies are deleted; otherwise it stays as it is and undo can
    /// be tried again.
    /// </summary>
    public static UndoResult Undo(RestorePaths paths, string runId, ITargetSystem target, UndoServices services, CancellationToken ct = default)
    {
        using var journal = RestoreJournal.Open(paths.RunFolder(runId));
        var store = new UndoStore(paths.UndoFolder(runId));
        var r = RestoreUndo.Apply(journal, store, target, services, null, ct);
        if (r.Complete)
        {
            journal.State = RunState.Undone;
            store.Delete();
            Reports.RestorePages.Refresh(paths.RunFolder(runId), runId, journal);
        }
        return r;
    }
}
