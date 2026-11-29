using PCPorter.Migration;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Move;

/// <summary>
/// The backup's selection tree (plan 5.6; task 6.5): in the move plan preview the owner picks the folders (each user,
/// Public, the data folders) and the steps of the other items (apps, settings groups, browsers, app data), not only the
/// exclude categories. It is shown with the review tree's lines (<see cref="ReviewNode"/>: three-state ticks, sizes)
/// and read back into the <see cref="BackupChoice"/>: unticked folders become <see cref="BackupChoice.LeftOutFolders"/>,
/// ticks that differ from an item's default become <see cref="BackupChoice.Picks"/>. Items that always take everything
/// (the checklist, game libraries, the secrets, which have their own choice) are not in the tree.
/// </summary>
public static class BackupTree
{
    public const string FoldersGroup = "folders";

    static readonly HashSet<string> Fixed = new(StringComparer.Ordinal) { ChecklistItem.ItemId, GameLibrariesItem.ItemId, MigrationIds.Secrets };

    /// <summary>The preview as a tree, ticked as <paramref name="choice"/> says (by default: what the item ticks).</summary>
    public static RestoreReview Build(MovePlanPreview preview, BackupChoice choice)
    {
        var items = new List<ReviewItem>();
        if (preview.Items.GetValueOrDefault(MigrationIds.Files) is { } files)
        {
            var folders = files.Where(e => e.Key.StartsWith(FilesItem.RootKey, StringComparison.Ordinal))
                .Select(e => new ReviewEntry(e.Key, e.Label, !choice.LeftOutFolders.Contains(e.Key[FilesItem.RootKey.Length..]), false, e.Bytes, FileConflict.None,
                    e.Count is { } n ? $"{n:N0} files" : null, ""))
                .ToList();
            if (folders.Count > 0) items.Add(new ReviewItem(MigrationIds.Files, null, [new ReviewGroup(FoldersGroup, "Folders", folders)], null));
        }
        foreach (var (id, entries) in preview.Items.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (id == MigrationIds.Files || Fixed.Contains(id) || entries.Count == 0) continue;
            var list = entries.Select(e => new ReviewEntry(e.Key, e.Label, choice.Picks.TryGetValue((id, e.Key), out var on) ? on : e.Selected, false, e.Bytes,
                FileConflict.None, e.Note, "")).ToList();
            items.Add(new ReviewItem(id, null, [new ReviewGroup(id, ReviewNode.ItemLabel(id), list)], null));
        }
        return new RestoreReview(items, [], null);
    }

    /// <summary>The owner's ticks in the tree, applied to <paramref name="choice"/>.</summary>
    public static BackupChoice Apply(BackupChoice choice, MovePlanPreview preview, IEnumerable<(string ItemId, string Key, bool On)> ticks)
    {
        var leftOut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picks = new Dictionary<(string, string), bool>();
        foreach (var (item, key, on) in ticks)
        {
            if (item == MigrationIds.Files)
            {
                if (!on && key.StartsWith(FilesItem.RootKey, StringComparison.Ordinal)) leftOut.Add(key[FilesItem.RootKey.Length..]);
                continue;
            }
            var entry = preview.Items.GetValueOrDefault(item)?.FirstOrDefault(e => e.Key == key);
            if (entry is not null && entry.Selected != on) picks[(item, key)] = on;
        }
        return choice with { LeftOutFolders = leftOut, Picks = picks };
    }
}
