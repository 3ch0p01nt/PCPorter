using System.IO;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Migration;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;

namespace PCPorter.App.Move;

/// <summary>What the page gives a restore run: Pause, the restore point question, and the step being done.</summary>
/// <param name="AskTurnOnProtection">System Protection is off: may PCPorter turn it on (asked on the run's thread).</param>
/// <param name="Step">An action starts: how many started before it, how many there are (0: unknown), its label.</param>
public sealed record RestoreHooks(IRestoreControl Control, Func<bool> AskTurnOnProtection, Action<int, int, string>? Step = null)
{
    public static readonly RestoreHooks None = new(NoRestorePause.Instance, () => false);
}

/// <summary>
/// One restore from the owner's pick of the backup to the results (plan 4.3, 8; task 6.3): open the backup (a backup
/// folder, the old drive read directly, or a disk image), Defender's pre-scan and the opt-in re-check, the pairing of
/// users, the review (dry run), the run, then Retry failed, Undo, "Did we miss anything?" with Fix, the secrets
/// deletion and Finish my move. Everything acts through <see cref="MoveTools"/>; no window in here, so the command line
/// (task 6.4) runs the same steps.
/// </summary>
public sealed class RestoreSession : IDisposable
{
    readonly MoveTools _tools;
    readonly IGuidedSteps _guide;
    RestorePaths? _paths;
    IBackupReader? _reader;
    ITargetSystem? _target;
    IReadOnlyList<IRestoreItem>? _items;

    public RestoreSession(MoveTools tools, IGuidedSteps guide)
    {
        _tools = tools;
        _guide = guide;
    }

    public RestoreFrom From { get; private set; }
    public string SourcePath { get; private set; } = "";
    public IBackupReader Reader => _reader ?? throw new InvalidOperationException("No backup is open.");
    public ITargetSystem Target => _target ?? throw new InvalidOperationException("No backup is open.");
    public RestorePaths Paths => _paths ??= _tools.Paths();
    public IReadOnlyList<IRestoreItem> Items => _items ??= _tools.RestoreItems(_guide);
    public string BackupId => RestoreRuns.BackupIdOf(Reader);
    public IReadOnlyList<NewPcAccount> Accounts { get; private set; } = [];
    public PreScanResult? Scan { get; private set; }
    public IReadOnlyList<OptInVerdict> OptIns { get; private set; } = [];
    public IReadOnlyList<UserPair> Pairs { get; private set; } = [];
    public bool Finishing { get; private set; }
    public RestoreReview? Review { get; private set; }
    /// <summary>The run the results are about (the last one started or continued).</summary>
    public RestoreRunResult? LastRun { get; private set; }
    public MissCheckResult? Miss { get; private set; }
    /// <summary>Items whose backup half failed while reading the old drive directly.</summary>
    public IReadOnlyList<string> OpenNotes { get; private set; } = [];

    /// <summary>
    /// Opens the backup read-only and the new PC for the signed-in user. A direct restore reads the old drive (or the
    /// mounted image) the way a backup would, into a private staging folder on this PC.
    /// </summary>
    /// <exception cref="FileNotFoundException">No backup.db in the folder.</exception>
    /// <exception cref="InvalidDataException">Not a PCPorter backup, or tampered with.</exception>
    /// <exception cref="SourceRejectedException">Not another PC's Windows drive, or no Windows in the image.</exception>
    public void Open(RestoreFrom from, string path, CancellationToken ct)
    {
        if (_reader is not null) throw new InvalidOperationException("A backup is already open.");
        From = from;
        SourcePath = path;
        try
        {
            _reader = from switch
            {
                RestoreFrom.BackupFolder => new FolderBackupReader(FolderOf(path)),
                _ => OpenDirect(from, path, ct),
            };
        }
        // Not a backup, a tampered one, one from a newer PCPorter: the owner's pick is refused ("Can't start"), not a failure.
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException or BackupTooNewException or DirectoryNotFoundException)
        {
            throw new Core.SourceRejectedException(e.Message);
        }
        if (_reader is OldDriveReader direct) OpenNotes = direct.Notes;
        try
        {
            _target = _tools.OpenTarget();
            Accounts = _tools.Accounts();
            Pairs = UserPairing.Default(_reader, Accounts, _target, _tools.Cloud);
        }
        // Its users or the files item's payload are damaged (a stranger's or tampered backup.db): refused like a file that is not a backup.
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
        {
            Dispose();
            throw new Core.SourceRejectedException($"The backup was not read: {e.Message}");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The folder that holds backup.db: the one picked, or the single backup inside it (a drive's PCPorter folder).</summary>
    public static string FolderOf(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (File.Exists(BackupLayout.Db(full))) return full;
        return BackupFinder.In(full) is [var only] ? only.Folder : full;
    }

    IBackupReader OpenDirect(RestoreFrom from, string path, CancellationToken ct)
    {
        var selection = FilesItem.Selection();
        var running = _tools.RunningWindowsDrive;
        var source = from == RestoreFrom.OldDrive
            ? BackupSource.OldDrive(path, selection, running)
            : BackupSource.Image(path, _tools.Images, selection, running is null ? null : root => new OfflineSource(root, running));
        var signatures = _tools.Signatures();
        try { return OldDriveReader.Open(source, _tools.NewStagingFolder(), _tools.BackupItems(), signatures: signatures, ct: ct); }
        catch { source.Dispose(); throw; }
        finally { (signatures as IDisposable)?.Dispose(); }
    }

    /// <summary>Runs of this backup left pending on this PC (stopped, a crash, a forced restart, waiting for the sign-in).</summary>
    public IReadOnlyList<RunInfo> Unfinished() => RestoreRuns.Unfinished(Paths).Where(r => r.BackupId == BackupId).ToList();

    // ---- Defender and the opt-ins ----

    /// <summary>Defender scans the backup (or the old drive) first; its findings are never restored. Then the opted-in programs are checked online.</summary>
    public PreScanResult RunScan(CancellationToken ct)
    {
        Scan = _tools.PreScan(Reader, ct);
        OptIns = OptInCheck.Check(Reader, Scan, _tools.Revocation);
        return Scan;
    }

    /// <summary>The owner scanned the backup with their own antivirus (Defender is not in charge here).</summary>
    public PreScanResult ConfirmOwnScan()
    {
        Scan = (Scan ?? throw new InvalidOperationException("The scan has not run.")).ConfirmOwnScan();
        OptIns = OptInCheck.Check(Reader, Scan, _tools.Revocation);
        return Scan;
    }

    // ---- pairing ----

    public void ChangePair(string oldSid, PairMode mode, string? accountSid) =>
        Pairs = UserPairing.Change(Pairs, oldSid, mode, accountSid, Reader, Accounts, Target, _tools.Cloud);

    public void ChooseFolder(string oldSid, string oldFolder, OneDriveChoice choice) => Pairs = UserPairing.Choose(Pairs, oldSid, oldFolder, choice);

    public RestoreContext Context() => new(Reader, Target)
    {
        Pairs = Pairs,
        Blocked = Scan?.Blocked(Reader) ?? new HashSet<(string, string)>(),
        OptIns = OptIns,
        Finishing = Finishing,
    };

    // ---- review and run ----

    /// <summary>The dry run of every item as a tree, with the safe defaults ticked (nothing is written: hard rule 9).</summary>
    public RestoreReview BuildReview(CancellationToken ct) => Review = RestoreReview.Build(MoveTools.Previews(Items), Context(), Scan, ct);

    /// <summary>A new run of the ticked actions (the one click after the review).</summary>
    public RestoreRunResult Run(IReadOnlyList<RestoreAction> selected, RestoreHooks hooks, CancellationToken ct) =>
        Start(o => o with { Selected = selected }, selected.Count, hooks, ct);

    /// <summary>Continues a pending run of this backup; <paramref name="afterSignIn"/>: the paired user signed out and in again.</summary>
    public RestoreRunResult Continue(string runId, bool afterSignIn, RestoreHooks hooks, CancellationToken ct) =>
        Start(o => o with { RunId = runId, AfterSignIn = afterSignIn }, 0, hooks, ct);

    /// <summary>Retry failed: the failed actions of the last run, each rolled back first.</summary>
    public RestoreRunResult RetryFailed(RestoreHooks hooks, CancellationToken ct)
    {
        var run = LastRun ?? throw new InvalidOperationException("No restore has run.");
        return Start(o => o with { RunId = run.RunId, RetryFailed = true }, run.Failed, hooks, ct);
    }

    /// <summary>Fix from "Did we miss anything?": a run of just these steps, done again even when an earlier run did them.</summary>
    public RestoreRunResult Fix(IReadOnlyList<RestoreAction> fix, RestoreHooks hooks, CancellationToken ct) =>
        Start(o => o with { Selected = fix, Redo = true }, fix.Count, hooks, ct);

    RestoreRunResult Start(Func<RestoreRunOptions, RestoreRunOptions> configure, int total, RestoreHooks hooks, CancellationToken ct)
    {
        int started = 0;
        IReadOnlyList<IRestoreItem> items = hooks.Step is { } step
            ? Items.Select(i => (IRestoreItem)new Announced(i, label => step(started++, total, label))).ToList()
            : Items;
        var options = configure(new RestoreRunOptions
        {
            Context = Context(),
            Items = items,
            Paths = Paths,
            RestorePoints = _tools.RestorePoints(),
            AskTurnOnProtection = hooks.AskTurnOnProtection,
            Scan = Scan,
            Control = hooks.Control,
            SignIn = _tools.SignInExe is { } exe ? new SignInOptions(_tools.Tasks, exe, _tools.IsAdministrator(Target.UserSid)) { Ownership = _tools.Ownership } : null,
            WriterPrivilege = _tools.WriterPrivilege,
        });
        var result = new RestoreRun(options).Run(ct);
        using (var journal = RestoreJournal.Open(Paths.RunFolder(result.RunId)))
            journal.SetMeta(KeptRuns.SourceMeta, KeptRuns.Source(From, SourcePath));
        Miss = null;
        return LastRun = result;
    }

    /// <summary>Undo of a whole run (journal rows in reverse); the last run when none is named.</summary>
    public UndoResult Undo(string? runId, CancellationToken ct)
    {
        var id = runId ?? LastRun?.RunId ?? throw new InvalidOperationException("No restore has run.");
        var r = RestoreRuns.Undo(Paths, id, Target, new UndoServices { Items = Items, Context = Context(), Tasks = _tools.Tasks }, ct);
        if (LastRun?.RunId == id && r.Complete) LastRun = LastRun with { State = RunState.Undone };
        return r;
    }

    // ---- after the run ----

    /// <summary>"Did we miss anything?": the new PC against the backup (read-only); Migration.html then shows it too.</summary>
    public MissCheckResult CheckMissing(CancellationToken ct)
    {
        Miss = MissCheck.Run(Context(), _tools.Wifi(), _tools.InstalledApps(), ct);
        if (LastRun is { } run)
            using (var journal = RestoreJournal.Open(Paths.RunFolder(run.RunId)))
                Migration.Reports.RestorePages.Write(Paths.RunFolder(run.RunId), run.RunId, journal, Reader, DateTimeOffset.UtcNow, Miss);
        return Miss;
    }

    string? BackupFolderOnDrive => Reader.Kind == BackupReaderKind.Folder ? Reader.ScanRoot : null;

    /// <summary>What "Delete the secrets" would delete: the backup's secrets folder, the undo copies of secrets, temporary password files.</summary>
    public SecretsCleanupPlan SecretsPlan() => SecretsCleanup.Plan(BackupFolderOnDrive, Paths, BackupId, _tools.Imports());

    public SecretsCleanupResult DeleteSecrets() => SecretsCleanup.Delete(BackupFolderOnDrive, Paths, BackupId, _tools.Imports());

    /// <summary>
    /// A page of the run (Migration.html, the checklists) copied where the signed-in user can open it (the run folder
    /// is admin-only); null when the run has no such page.
    /// </summary>
    public string? ReadablePage(string runId, string page)
    {
        var source = Path.Combine(Paths.RunFolder(runId), page);
        if (!File.Exists(source)) return null;
        var root = _tools.ReadablePagesRoot();
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, runId);
        CaseFolder.CreatePrivate(folder);
        var copy = Path.Combine(folder, Path.GetFileName(page));
        File.Copy(source, copy, overwrite: true);
        return copy;
    }

    // ---- Finish my move ----

    /// <summary>The old user whose move the signed-in account finishes; null when none waits for it in this backup.</summary>
    public BackupUser? FinishUser(string? oldSid = null)
    {
        var me = Accounts.FirstOrDefault(a => a.Sid.Equals(Target.UserSid, StringComparison.OrdinalIgnoreCase));
        return me is null ? null : FinishMyMove.OldUserFor(Reader, me, Paths, oldSid);
    }

    /// <summary>
    /// Switches the session to Finish my move for <paramref name="old"/> (only the signed-in user's part) and returns
    /// its plan: the ticked steps an earlier run of this backup did not do.
    /// </summary>
    public IReadOnlyList<RestoreAction> StartFinish(BackupUser old, CancellationToken ct)
    {
        Pairs = FinishMyMove.Pairs(Reader, Accounts, Target, old, _tools.Cloud);
        Finishing = true;
        return FinishMyMove.Plan(Context(), MoveTools.Previews(Items), Paths, ct);
    }

    /// <summary>Finish my move's plan as a review tree (item &gt; group &gt; step), all ticked.</summary>
    public RestoreReview ReviewOf(IReadOnlyList<RestoreAction> plan) => Review = new RestoreReview(
        plan.GroupBy(a => a.ItemId, StringComparer.Ordinal).Select(i => new ReviewItem(i.Key, null,
            i.GroupBy(a => a.Group, StringComparer.Ordinal).Select(g => new ReviewGroup(g.Key, g.First().GroupLabel ?? g.Key,
                g.Select(a => new ReviewEntry(a.Key, a.Label, a.Selected && !a.Locked, a.Locked, a.Bytes, a.Conflict, a.Reason, a.Json)).ToList())).ToList(),
            null)).ToList(), Pairs, Scan);

    /// <summary>
    /// The sign-in task's start (<c>--resume &lt;run&gt;</c>, plan 8): only a pending run of this PC, started from the
    /// admin-only copy whose SHA-256 the run recorded. Null when it may continue; otherwise why not.
    /// </summary>
    public static string? ResumeRefusal(RestorePaths paths, string runId, string? exe, IAdminOwnership ownership)
    {
        if (!RestorePaths.IsRunId(runId)) return "That is not a restore run of this PC.";
        var info = RestoreRuns.All(paths).FirstOrDefault(r => r.RunId == runId);
        if (info is null) return "That restore run is not on this PC.";
        if (info.State != RunState.Pending) return "That restore is already finished or undone.";
        using var j = RestoreJournal.Open(paths.RunFolder(runId));
        if (j.Meta(SignInTask.HashMeta) is not { } hash) return "That restore did not make a sign-in task.";
        var expected = Path.Combine(paths.BinFolder, SignInTask.ExeName);
        if (exe is null || !string.Equals(Path.GetFullPath(exe), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
            return "PCPorter was not started from its own admin-only copy, so it does not continue by itself.";
        return SignInTask.Verify(expected, hash, ownership);
    }

    public void Dispose()
    {
        (_target as IDisposable)?.Dispose();
        _target = null;
        _reader?.Dispose();
        _reader = null;
    }

    /// <summary>A restore item that says when each of its actions starts (the run has no progress of its own).</summary>
    sealed class Announced(IRestoreItem inner, Action<string> started) : IRestoreItem
    {
        public string Id => inner.Id;
        public RestorePhase Phase => inner.Phase;
        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct) => inner.Preview(context, ct);
        public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
        {
            started(action.Label);
            return inner.Restore(context, action, ct);
        }
        public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) => inner.Undo(context, undo, ct);
    }
}

/// <summary>A backup folder found on a drive (Restore onto this PC lists them).</summary>
public sealed record FoundBackup(string Folder, string Label, DateTime Written);

/// <summary>Finds PCPorter backups: folders with a backup.db, in &lt;drive&gt;\PCPorter\ (where a backup is made) or in a folder picked.</summary>
public static class BackupFinder
{
    /// <summary>The backups on the connected drives, newest first (slow for a sleeping USB disk: call off the UI thread).</summary>
    public static IReadOnlyList<FoundBackup> OnDrives()
    {
        var list = new List<FoundBackup>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return list; }
        foreach (var d in drives)
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable) || !d.IsReady) continue;
                list.AddRange(In(Path.Combine(d.RootDirectory.FullName, "PCPorter")));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return list.OrderByDescending(b => b.Written).ToList();
    }

    /// <summary>The backups in <paramref name="folder"/>: itself, or its subfolders (one level, links never followed).</summary>
    public static IReadOnlyList<FoundBackup> In(string folder)
    {
        var list = new List<FoundBackup>();
        void Add(string dir)
        {
            var db = BackupLayout.Db(dir);
            if (!File.Exists(db)) return;
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
            var written = File.GetLastWriteTime(db);
            list.Add(new FoundBackup(dir, $"{name}  ({written:g})", written));
        }
        try
        {
            if (!Directory.Exists(folder)) return list;
            Add(folder);
            if (list.Count > 0) return list;
            foreach (var dir in Directory.EnumerateDirectories(folder))
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                Add(dir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return list.OrderByDescending(b => b.Written).ToList();
    }
}
