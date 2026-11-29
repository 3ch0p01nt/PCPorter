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
public sealed record RestoreContext(Restore.IBackupReader Backup, ITargetSystem Target);

/// <summary>One step a restore would take, as the review lists it (dry run).</summary>
public sealed record RestoreAction(string ItemId, string Key, string Label, string Json, bool Selected = true);

/// <summary>What undoes one restored action (journalled before the next action starts).</summary>
public sealed record UndoRecord(string ItemId, string Key, string Json);

public sealed record ActionResult(bool Ok, string? Error, UndoRecord? Undo)
{
    public static ActionResult Done(UndoRecord undo) => new(true, null, undo);
    public static ActionResult Failed(string error) => new(false, error, null);
}

/// <summary>The restore half (Phase 3/4). <see cref="Preview"/> never writes (hard rule 9).</summary>
public interface IRestoreItem
{
    string Id { get; }
    IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct);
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
    string IRestoreItem.Id => Id;
}

/// <summary>The items of a run, by id. Ids are unique, valid, and never a backup folder name the engine owns.</summary>
public sealed partial class ItemRegistry
{
    static readonly string[] Reserved = [BackupLayout.MetaFolder];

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
}
