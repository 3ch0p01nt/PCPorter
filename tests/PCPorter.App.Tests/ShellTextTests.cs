using PCPorter.App.Views;
using PCPorter.Core.Drives;

namespace PCPorter.App.Tests;

/// <summary>The window title and the save-folder picker's first suggestion (drive search and ranking: Core and Collectors tests).</summary>
public class ShellTextTests
{
    [Fact]
    public void Title_says_administrator_only_when_elevated()
    {
        Assert.Contains("administrator", MainWindow.TitleFor(true));
        Assert.DoesNotContain("administrator", MainWindow.TitleFor(false));
    }

    static SaveDrive Drive(string root) => new(root, null, 100L * 1024 * 1024 * 1024, false, false, false);

    [Fact]
    public async Task Save_folder_shows_the_default_at_once_and_the_backup_drive_when_found()
    {
        var box = "";
        using var release = new SemaphoreSlim(0);
        var pending = SaveFolderPicker.SuggestSaveFolderAsync(() => box, s => box = s, () => { release.Wait(); return [Drive(@"F:\")]; });
        Assert.Equal(SaveDrives.DefaultSaveFolder, box);     // before the (slow) drive lookup has answered
        release.Release();
        Assert.Single(await pending);
        Assert.Equal(@"F:\", box);
    }

    [Fact]
    public async Task Save_folder_typed_meanwhile_is_kept()
    {
        var box = "";
        using var release = new SemaphoreSlim(0);
        var pending = SaveFolderPicker.SuggestSaveFolderAsync(() => box, s => box = s, () => { release.Wait(); return [Drive(@"F:\")]; });
        box = @"D:\Mine";
        release.Release();
        await pending;
        Assert.Equal(@"D:\Mine", box);
    }

    [Fact]
    public async Task No_other_drive_keeps_the_default()
    {
        var box = "";
        Assert.Empty(await SaveFolderPicker.SuggestSaveFolderAsync(() => box, s => box = s, () => []));
        Assert.Equal(SaveDrives.DefaultSaveFolder, box);
    }
}
