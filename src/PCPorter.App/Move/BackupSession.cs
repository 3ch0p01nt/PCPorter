using System.IO;
using PCPorter.Collectors;
using PCPorter.Collectors.Health;
using PCPorter.Collectors.Offline;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Migration;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;

namespace PCPorter.App.Move;

public enum BackupFrom { ThisPc, OtherDrive, Image }

/// <summary>What the owner picked for a backup (the wizard's first steps, or the command line's options).</summary>
/// <param name="SaveRoot">The backup drive or folder; a backup folder made earlier is topped up.</param>
public sealed record BackupChoice(BackupFrom From, string SaveRoot)
{
    /// <summary>The old PC's drive (<see cref="BackupFrom.OtherDrive"/>).</summary>
    public string? DriveRoot { get; init; }
    /// <summary>The disk image (<see cref="BackupFrom.Image"/>).</summary>
    public string? ImagePath { get; init; }
    /// <summary>"Back up anyway" for an old drive that was not shut down cleanly.</summary>
    public bool AcceptUncleanDrive { get; init; }
    /// <summary>The exclude categories the owner unticked (<see cref="ExcludeRules.Categories"/>), "secrets" among them.</summary>
    public IReadOnlySet<string> LeftOut { get; init; } = new HashSet<string>();
    public VerifyMode Verify { get; init; } = VerifyMode.Full;
    /// <summary>Only these users' profiles are backed up (the command line's --users; C:\Users\Public stays); null: every user.</summary>
    public IReadOnlySet<string>? OnlyUsers { get; init; }
    /// <summary>The folders unticked in the selection tree, by their place in the backup (for example users\bob).</summary>
    public IReadOnlySet<string> LeftOutFolders { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>The selection tree's ticks that differ from an item's default, by item id and entry key.</summary>
    public IReadOnlyDictionary<(string Item, string Key), bool> Picks { get; init; } = new Dictionary<(string, string), bool>();

    /// <summary>Whether a folder of the old PC is backed up: not unticked, and for a profile, one of <see cref="OnlyUsers"/>.</summary>
    public bool Keeps(SelectedFolder folder)
    {
        if (LeftOutFolders.Contains(folder.RelPrefix)) return false;
        if (OnlyUsers is null || folder.Kind != RootKind.Profile || folder.RelPrefix.Equals(PublicFolder, StringComparison.OrdinalIgnoreCase)) return true;
        return OnlyUsers.Contains(UserOf(folder)) || OnlyUsers.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.OriginalPath)));
    }

    /// <summary>The user name a profile root is stored under ("users\bob" is bob).</summary>
    public static string UserOf(SelectedFolder folder) => folder.RelPrefix[(folder.RelPrefix.LastIndexOf('\\') + 1)..];

    public const string PublicFolder = @"users\Public";

    /// <summary>The folder choice in one string: a source opened for another one is opened again before the run.</summary>
    internal string FolderKey() =>
        string.Join("|", LeftOutFolders.Order(StringComparer.OrdinalIgnoreCase)) + "#" + (OnlyUsers is null ? "*" : string.Join("|", OnlyUsers.Order(StringComparer.OrdinalIgnoreCase)));

    /// <summary>An item's entries as the run takes them: the default ticks, changed by <see cref="Picks"/>.</summary>
    public IReadOnlyList<PlanEntry> Pick(string itemId, IReadOnlyList<PlanEntry> found) =>
        found.Where(e => Picks.TryGetValue((itemId, e.Key), out var on) ? on : e.Selected).ToList();
}

/// <summary>
/// One backup from the owner's choice to the result (plan 4.1, 4.2; task 6.2): the pre-flight, the move plan preview
/// (read-only), then the run with pause, unplug and verify, all through <see cref="MoveTools"/>. No window in here: the
/// wizard and the command line (task 6.4) drive the same steps.
/// </summary>
public sealed class BackupSession(MoveTools tools, BackupChoice choice) : IDisposable
{
    readonly RuleSet _rules = RuleSet.Default();
    ISystemSource? _live;
    BackupSource? _source;
    IReadOnlyList<IBackupItem>? _items;
    IReadOnlyList<PhysicalDiskInfo>? _disks;
    bool _disksRead;

    /// <summary>The owner's choice; the later steps change it (Back up anyway, what to leave out, verify).</summary>
    public BackupChoice Choice { get; set; } = choice;
    public MovePlanPreview? Preview { get; private set; }
    /// <summary>The backup folder once the run started (a new case folder, or the earlier backup topped up).</summary>
    public string? BackupFolder { get; private set; }
    /// <summary>Notes from opening the source (no snapshot of a drive, a folder on another drive).</summary>
    public IReadOnlyList<string> SourceNotes => _source?.Notes ?? [];

    /// <summary>True when <paramref name="folder"/> is a backup PCPorter made (it holds backup.db): it is topped up.</summary>
    public static bool IsBackupFolder(string folder) =>
        !string.IsNullOrWhiteSpace(folder) && File.Exists(BackupLayout.Db(Path.TrimEndingDirectorySeparator(folder)));

    /// <summary>
    /// The checks before copying (plan 5.3). Without <paramref name="estimateBytes"/> (the first step) the drive, the
    /// format, the battery and the old drive are checked; after the preview the space too. Reads the disks' health
    /// once (slow: call off the UI thread).
    /// </summary>
    public PreflightResult Check(long estimateBytes = 0) => Preflight.Check(Input(Target, estimateBytes));

    string Target => IsBackupFolder(Choice.SaveRoot) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Choice.SaveRoot)) : Choice.SaveRoot;

    string? OldDriveRoot => Choice.From == BackupFrom.OtherDrive ? Choice.DriveRoot : null;

    PreflightInput Input(string folder, long estimateBytes)
    {
        if (Choice.From == BackupFrom.ThisPc && !_disksRead) { _disks = tools.SourceDisks(); _disksRead = true; }
        var root = OldDriveRoot;
        return new PreflightInput
        {
            BackupFolder = folder,
            EstimateBytes = estimateBytes,
            Kind = Choice.From switch { BackupFrom.ThisPc => SourceKind.Live, BackupFrom.OtherDrive => SourceKind.OldDrive, _ => SourceKind.Image },
            OldDriveRoot = root,
            LiveSystemDrive = Choice.From == BackupFrom.ThisPc ? tools.LiveSystemDrive : null,
            Location = CaseLocation.Check(Choice.SaveRoot, root),
            Probe = tools.Volumes,
            SourceDisks = _disks,
            // Only a whole drive has a hibernation file and a dirty bit to read (the test mode's fake drive is a folder).
            OldDriveSafety = root is { Length: 3 } ? VolumeSafety.Check(root) : null,
            Power = tools.Power(),
            CloudFolders = _source?.OldPc is { } pc ? Preflight.CloudFoldersOf(pc) : [],
            AcceptUncleanOldDrive = Choice.AcceptUncleanDrive,
        };
    }

    /// <summary>
    /// Opens the old PC (snapshots of this PC's drives, the old drive, or the mounted image) and makes the move plan
    /// preview: who and what moves, what is left out and why, the old disk's health, the time and whether it fits.
    /// Read-only. The source stays open for the run.
    /// </summary>
    /// <exception cref="InvalidOperationException">Backing up this PC needs administrator rights (or the test mode refuses it).</exception>
    /// <exception cref="SourceRejectedException">Not another PC's Windows drive, or no Windows in the image.</exception>
    public MovePlanPreview MakePreview(CancellationToken ct)
    {
        if (_source is not null && _openedFor != Choice.FolderKey()) CloseSource();   // the folders picked changed: open them again
        _source ??= Open();
        _items ??= tools.BackupItems();
        var inventory = MovePlanPreview.Inventory(_source, _items, Target, _rules, ct: ct);
        var target = tools.Volumes.Read(Target);
        return Preview = MovePlanPreview.Build(inventory, Choice.From == BackupFrom.ThisPc ? _disks ?? tools.SourceDisks() : null, target);
    }

    /// <summary>The user names asked for with <see cref="BackupChoice.OnlyUsers"/> that are not on the old PC (after the preview).</summary>
    public IReadOnlyList<string> UnknownUsers()
    {
        if (Choice.OnlyUsers is not { } wanted || _source is null) return [];
        var found = _source.Roots.Where(r => r.Kind == RootKind.Profile)
            .SelectMany(r => new[] { r.RelPrefix[(r.RelPrefix.LastIndexOf('\\') + 1)..], Path.GetFileName(Path.TrimEndingDirectorySeparator(r.OriginalPath ?? r.ReadPath)) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return wanted.Where(u => !found.Contains(u)).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    string? _openedFor;

    void CloseSource()
    {
        _source?.Dispose();
        _live?.Dispose();
        _source = null;
        _live = null;
        Preview = null;
    }

    BackupSource Open()
    {
        var choice = Choice;
        _openedFor = choice.FolderKey();
        var all = FilesItem.Selection();
        Func<ISystemSource, IEnumerable<SelectedFolder>> selection = pc => all(pc).Where(choice.Keeps);
        switch (Choice.From)
        {
            case BackupFrom.ThisPc:
                if (!tools.CanBackUpThisPc)
                    throw new InvalidOperationException(tools.IsTestMode ? "The test mode never backs up this PC." : "Close PCPorter and start it again as administrator to back up this PC.");
                _live = tools.LiveSystem();
                return BackupSource.Live(selection(_live), tools.Volumes, tools.Snapshots, _live);
            case BackupFrom.OtherDrive:
                return BackupSource.OldDrive(Choice.DriveRoot ?? throw new InvalidOperationException("Pick the old PC's drive."), selection, tools.RunningWindowsDrive);
            default:
                var running = tools.RunningWindowsDrive;
                return BackupSource.Image(Choice.ImagePath ?? throw new InvalidOperationException("Pick the disk image."), tools.Images, selection,
                    running is null ? null : root => new OfflineSource(root, running));
        }
    }

    /// <summary>The bytes the files take on the backup drive (cluster-aware), from the preview; 0 before it.</summary>
    public long EstimateBytes =>
        Preview?.Items.GetValueOrDefault(MigrationIds.Files)?.FirstOrDefault(e => e.Key == FilesItem.SpaceKey)?.Bytes ?? Preview?.Bytes ?? 0;

    /// <summary>
    /// The backup itself (plan 5.1): a new private case folder on the backup drive (or the earlier backup, topped up),
    /// then <see cref="BackupJob.Run"/> with the owner's control (pause, unplugged or full drive), progress and verify.
    /// A new case folder that ends up empty (refused by the pre-flight) is removed again.
    /// </summary>
    public BackupJobResult Run(IBackupControl control, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        if (Preview is null || _openedFor != Choice.FolderKey()) MakePreview(ct);
        CaseFolderInfo? created = null;
        string folder;
        if (IsBackupFolder(Choice.SaveRoot))
        {
            var check = CaseLocation.Check(Target, OldDriveRoot);
            if (!check.IsAllowed) throw new CaseLocationRejectedException(check.Reason!);
            folder = Target;
        }
        else
        {
            if (CaseLocation.Check(Choice.SaveRoot, OldDriveRoot) is { IsAllowed: false } refused) throw new CaseLocationRejectedException(refused.Reason!);
            created = CaseFolder.Create(Choice.SaveRoot, DateTimeOffset.UtcNow, Choice.From == BackupFrom.ThisPc ? tools.ComputerName : "OldPC");
            folder = created.Path;
        }
        BackupFolder = folder;
        var work = tools.WorkFolderFor(folder);
        var signatures = tools.Signatures();
        try
        {
            var choice = Choice;
            var excludes = new ExcludeRules(_rules, choice.LeftOut);
            var result = BackupJob.Run(_source!, Input(folder, EstimateBytes), _items, o => o with
            {
                Control = control, Progress = progress, Verify = choice.Verify, Signatures = signatures, Excludes = excludes,
            }, ct, _rules, select: (item, found) => choice.Pick(item.Id, found), workFolder: work);
            if (result.Run is null && created is not null) RemoveUnused(created);
            return result;
        }
        catch (OperationCanceledException)
        {
            if (created is not null && !File.Exists(BackupLayout.Db(folder))) RemoveUnused(created);
            throw;
        }
        finally
        {
            (signatures as IDisposable)?.Dispose();
            TryDelete(work);
        }
    }

    static void RemoveUnused(CaseFolderInfo folder)
    {
        try { CaseFolder.RemoveUnused(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Serilog.Log.Warning(e, "the unused backup folder could not be removed"); }
    }

    static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Serilog.Log.Warning(e, "a folder of the backup could not be removed"); }
    }

    public void Dispose() => CloseSource();

    /// <summary>
    /// "Verify later" (plan 4.1 step 6; <c>pcporter verify</c>): reads every copy of an earlier backup back from the
    /// drive and compares it with its row (quick: sizes; full: xxHash3). A copy that does not match becomes a failed row,
    /// so a top-up copies it again. Nothing else is changed.
    /// </summary>
    /// <exception cref="Core.SourceRejectedException">Not a PCPorter backup, or one from a newer PCPorter.</exception>
    public static VerifyResult Verify(string folder, VerifyMode mode, CancellationToken ct, Action<int, int>? progress = null)
    {
        var full = RestoreSession.FolderOf(folder);
        if (!IsBackupFolder(full)) throw new Core.SourceRejectedException($"There is no PCPorter backup in {full} (backup.db is missing).");
        try
        {
            using var store = BackupStore.Open(BackupLayout.Db(full));
            return BackupVerifier.Verify(store, full, mode, ct, progress);
        }
        catch (BackupTooNewException e) { throw new Core.SourceRejectedException(e.Message); }
    }
}
