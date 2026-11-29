using PCPorter.App.Move;
using PCPorter.Migration;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.5, the backup's selection tree: the preview's folders and item steps as tree lines with their default ticks,
/// the fixed items left out of it, and the owner's ticks read back as left-out folders and picks.
/// </summary>
public class BackupTreeTests
{
    static MovePlanPreview Preview() => new([], 0, [], [], [], TimeSpan.Zero, null, null, null,
        new Dictionary<string, IReadOnlyList<PlanEntry>>
        {
            [MigrationIds.Files] =
            [
                new(MigrationIds.Files, FilesItem.RootKey + @"users\bob", @"C:\Users\bob", 2_000, Count: 12),
                new(MigrationIds.Files, FilesItem.RootKey + @"users\Public", @"C:\Users\Public", 100, Count: 1),
                new(MigrationIds.Files, FilesItem.SkipKey + @"caches:users\bob", "caches", 5_000, false),
                new(MigrationIds.Files, FilesItem.SpaceKey, "space", 9_000, false),
            ],
            [SettingsItem.ItemId] = [new(SettingsItem.ItemId, "wallpaper", "Desktop background"), new(SettingsItem.ItemId, "mouse", "Mouse", Selected: false)],
            [ChecklistItem.ItemId] = [new(ChecklistItem.ItemId, "x", "A checklist line")],
            [MigrationIds.Secrets] = [new(MigrationIds.Secrets, "wifi", "Wi-Fi")],
            ["empty"] = [],
        }, []);

    [Fact]
    public void The_tree_has_the_folders_and_the_choosable_steps_with_their_default_ticks()
    {
        var p = Preview();
        var tree = ReviewNode.Build(BackupTree.Build(p, new BackupChoice(BackupFrom.OtherDrive, @"E:\")));
        Assert.Equal([MigrationIds.Files, SettingsItem.ItemId], tree.Select(n => n.ItemId));
        var ticks = ReviewNode.Ticks(tree);
        Assert.Equal([FilesItem.RootKey + @"users\bob", FilesItem.RootKey + @"users\Public", "wallpaper", "mouse"], ticks.Select(t => t.Key));
        Assert.Equal([true, true, true, false], ticks.Select(t => t.On));
        Assert.Contains("12 files", tree[0].Children[0].Children[0].Detail, StringComparison.Ordinal);

        // Nothing changed: nothing is left out and no pick is made.
        var same = BackupTree.Apply(new BackupChoice(BackupFrom.OtherDrive, @"E:\"), p, ticks);
        Assert.Empty(same.LeftOutFolders);
        Assert.Empty(same.Picks);
    }

    [Fact]
    public void Unticked_folders_are_left_out_and_changed_steps_become_picks_and_the_tree_shows_them_again()
    {
        var p = Preview();
        var tree = ReviewNode.Build(BackupTree.Build(p, new BackupChoice(BackupFrom.OtherDrive, @"E:\")));
        var leaves = tree.SelectMany(n => n.Children).SelectMany(g => g.Children).ToList();
        Assert.True(leaves.Single(l => l.Entry!.Key.EndsWith("Public", StringComparison.Ordinal)).Toggle());   // Space on the line
        leaves.Single(l => l.Entry!.Key == "wallpaper").IsChecked = false;
        leaves.Single(l => l.Entry!.Key == "mouse").IsChecked = true;

        var choice = BackupTree.Apply(new BackupChoice(BackupFrom.OtherDrive, @"E:\"), p, ReviewNode.Ticks(tree));
        Assert.Equal([@"users\Public"], choice.LeftOutFolders);
        Assert.False(choice.Picks[(SettingsItem.ItemId, "wallpaper")]);
        Assert.True(choice.Picks[(SettingsItem.ItemId, "mouse")]);
        Assert.False(choice.Keeps(new Migration.Backup.SelectedFolder(@"C:\Users\Public", @"users\Public", Migration.Backup.RootKind.Profile)));

        var again = ReviewNode.Ticks(ReviewNode.Build(BackupTree.Build(p, choice)));
        Assert.Equal([true, false, false, true], again.Select(t => t.On));
    }
}
