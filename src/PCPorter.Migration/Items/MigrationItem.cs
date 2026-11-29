using System.Text.RegularExpressions;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Items;

public enum ItemCategory { Files, Apps, Settings, Checklist }

/// <summary>What an item may use on the backup side.</summary>
/// <param name="OldPc">The old PC (its registry hives, users, mapped paths); null when the caller has none (a live run without a scan source).</param>
/// <param name="Rules">The app rules in force (built-in, the owner's, game saves): the same set the excludes use.</param>
/// <param name="Excludes">The excludes of this run (what the file copy takes, skips or sends to secrets\).</param>
public sealed record BackupContext(ISystemSource? OldPc, BackupSource Source, string BackupFolder, RuleSet Rules, ExcludeRules Excludes, TimeProvider Time)
{
    readonly string? _workFolder;

    /// <summary>
    /// The case's private work folder on this PC (exports such as Wi-Fi profiles land here first, never in %TEMP%);
    /// default <see cref="Core.Case.CaseFolder.WorkFolderFor"/>. Items make their own subfolder and delete it.
    /// </summary>
    public string WorkFolder
    {
        get => _workFolder ?? Core.Case.CaseFolder.WorkFolderFor(BackupFolder);
        init => _workFolder = value;
    }

    /// <exception cref="InvalidOperationException">No old-PC view was given.</exception>
    public ISystemSource RequireOldPc() => OldPc ?? throw new InvalidOperationException("This item needs the old PC's registry, which this run does not have.");
}

/// <summary>One thing an item found (a row of the move plan preview, plan 4.1 step 3), ticked by default or not.</summary>
/// <param name="Count">How many files it stands for, when it is more than one (a folder, the skipped files of a kind).</param>
public sealed record PlanEntry(string ItemId, string Key, string Label, long? Bytes = null, bool Selected = true, string? Note = null, int? Count = null);

/// <summary>Plain-language notes for the report (what was left out and why).</summary>
public sealed record ItemResult(IReadOnlyList<string> Notes)
{
    public static readonly ItemResult Ok = new([]);
}

/// <summary>
/// The backup half of a migration item (plan 5.1: "items' Backup" runs after the file copy). <see cref="Inventory"/> runs
/// before the copy (read-only, for the preview and the selection); <see cref="Backup"/> after it, writing payloads into
/// backup.db (and its own files under a folder named after <see cref="Id"/>).
/// </summary>
public interface IBackupItem
{
    /// <summary>Lowercase letters, digits and dashes; as stored in backup.db (item_payloads.item_id).</summary>
    string Id { get; }
    ItemCategory Category { get; }
    IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct);
    ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct);
}

/// <summary>
/// What an item may use on the restore side: the backup (read-only: a backup folder, or the old drive read directly)
/// and the new PC, only through the target.
/// </summary>
public sealed record RestoreContext(Restore.IBackupReader Backup, ITargetSystem Target)
{
    /// <summary>Where each old user goes (task 3.4); none: nothing of a user's profile is restored.</summary>
    public IReadOnlyList<Restore.UserPair> Pairs { get; init; } = [];
    /// <summary>Rows Defender found a threat in (task 3.3): never restored.</summary>
    public IReadOnlySet<(string ItemId, string RelPath)> Blocked { get; init; } = new HashSet<(string, string)>();
    /// <summary>
    /// The verdicts on the quarantined programs the owner opted back in (<see cref="Restore.OptInCheck"/>: signed, not
    /// revoked online, clean in Defender's scan). Only an allowed one is restored; none given: none is.
    /// </summary>
    public IReadOnlyList<Restore.OptInVerdict> OptIns { get; init; } = [];
    /// <summary>
    /// A Finish my move run (task 4.8, <see cref="Restore.FinishMyMove"/>): only the signed-in user's own part. What the
    /// main restore does once for the whole PC (machine settings, the Public folder and other drives, apps for all users,
    /// Wi-Fi, the hosts file, scheduled tasks) is locked in the previews; per-user parts of PC-wide groups (mapped
    /// drives, printers, startup apps) become steps of their own.
    /// </summary>
    public bool Finishing { get; init; }
}

/// <summary>A file the restore would write, against what is there: nothing, the same file, or a different one (both are kept).</summary>
public enum FileConflict { None, Identical, Different }

/// <summary>One step a restore would take, as the review lists it (dry run).</summary>
/// <param name="Selected">Ticked by the safe defaults.</param>
public sealed record RestoreAction(string ItemId, string Key, string Label, string Json, bool Selected = true)
{
    /// <summary>The review group (a user's folder, a settings group, an app source); its label for the tree.</summary>
    public string Group { get; init; } = "";
    public string? GroupLabel { get; init; }
    public long? Bytes { get; init; }
    public FileConflict Conflict { get; init; }
    /// <summary>Why it is ticked or not, in plain words.</summary>
    public string? Reason { get; init; }
    /// <summary>The owner cannot tick it (checklist only, blocked, another account's move).</summary>
    public bool Locked { get; init; }
}

/// <summary>What undoes one restored action (journalled before the next action starts).</summary>
public sealed record UndoRecord(string ItemId, string Key, string Json);

/// <param name="Undo">What only the item can take back (a caller operation, an app install); its changes through the
/// target are journalled and undone by the run itself. Null when there is nothing more.</param>
public sealed record ActionResult(bool Ok, string? Error, UndoRecord? Undo)
{
    /// <summary>What the owner should know about a done action (an owner that could not be set, a file kept under another name).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public static ActionResult Done(UndoRecord undo) => new(true, null, undo);
    public static ActionResult Failed(string error) => new(false, error, null);
}

/// <summary>
/// The dry run of an item's restore (task 3.5): what it would do, for the review and <c>--plan-only</c>. It may read the
/// backup and the new PC, never write (hard rule 9).
/// </summary>
public interface IRestorePreview
{
    string Id { get; }
    IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct);
}

/// <summary>
/// When an item's actions run (plan 8 "Order"), after the restore point and the pre-scan's findings: apps, per-app data
/// (after the apps are installed), files, Windows settings, shortcuts, best-effort items, the checklist.
/// <see cref="AfterSignIn"/> is the sign-out-first group (plan 7.4, task 4.6): what Explorer would overwrite from memory
/// at sign-out (desktop icon positions) and the removal of the one-time policies (Start and taskbar pins) that the
/// first sign-in applies. It runs only in a start after the signed-in user signed out and in again (the sign-in task's
/// start, <see cref="Restore.RestoreRunOptions.AfterSignIn"/>); until then the run waits and the task is kept.
/// </summary>
public enum RestorePhase { Apps, AppData, Files, Settings, Shortcuts, BestEffort, Checklist, AfterSignIn }

/// <summary>The restore half (Phase 4): the preview, the restore of one action, its undo.</summary>
public interface IRestoreItem : IRestorePreview
{
    RestorePhase Phase { get; }

    ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct);
    void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct);
}

/// <summary>
/// A migration item plug-in (design 2026-11-27 section 2.1): Inventory, Backup, Preview, Restore, Undo. Items whose
/// restore half is not built yet implement <see cref="IBackupItem"/> only.
/// </summary>
public interface IMigrationItem : IBackupItem, IRestoreItem
{
    new string Id { get; }
    string IBackupItem.Id => Id;
    string IRestorePreview.Id => Id;
}

/// <summary>The items of a run, by id. Ids are unique, valid, and never a backup folder name the engine owns.</summary>
public sealed partial class ItemRegistry
{
    static readonly string[] Reserved = [BackupLayout.MetaFolder, BackupLayout.OptedInFolder];

    readonly Dictionary<string, IBackupItem> _byId = new(StringComparer.Ordinal);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant)] private static partial Regex IdPattern();

    /// <exception cref="ArgumentException">An id is invalid, reserved or used twice.</exception>
    public ItemRegistry(IEnumerable<IBackupItem> items)
    {
        var list = new List<IBackupItem>();
        foreach (var item in items)
        {
            if (!IdPattern().IsMatch(item.Id) || Reserved.Contains(item.Id))
                throw new ArgumentException($"\"{item.Id}\" is not a valid item id (lowercase letters, digits and dashes; not \"meta\").", nameof(items));
            if (!_byId.TryAdd(item.Id, item)) throw new ArgumentException($"Two items use the id \"{item.Id}\".", nameof(items));
            list.Add(item);
        }
        Items = list;
    }

    /// <summary>In the order given (the order their Backup runs).</summary>
    public IReadOnlyList<IBackupItem> Items { get; }

    public IBackupItem? this[string id] => _byId.GetValueOrDefault(id);

    /// <summary>The restore half of the item that wrote a payload; null when it has none (yet).</summary>
    public IRestoreItem? RestoreItem(string id) => _byId.GetValueOrDefault(id) as IRestoreItem;

    /// <summary>The dry run of the item that wrote a payload; null when it has none (yet).</summary>
    public IRestorePreview? Preview(string id) => _byId.GetValueOrDefault(id) as IRestorePreview;
}
