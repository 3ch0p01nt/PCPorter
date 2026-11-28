using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6b: Explorer options, Quick Access pins (the jump list file kept), desktop icon layout with the resolution it was made at.</summary>
public sealed class ExplorerSettingsTests
{
    [Fact]
    public void Explorer_options_quick_access_and_the_icon_layout_are_kept_with_the_resolution()
    {
        using var f = new SettingsFixture();
        var json = f.Read(WindowsSettings.Explorer);
        var p = ItemJson.Read<SettingsPayload>(json);
        var bob = p.Users.Single();
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", Name: "HideFileExt", Text: "0" });
        Assert.Contains(bob.Values, v => v is { Name: "ShowFrequent", Text: "0" });
        Assert.DoesNotContain(bob.Values, v => v.Name == "ShellState");                       // not picked
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Windows\Shell\Bags\1\Desktop", Name: "IconLayouts", Type: Collectors.Sources.RegType.Binary });
        var pins = bob.Files!.Single();
        Assert.Equal("Quick Access pins", pins.Role);
        Assert.Equal(File.ReadAllBytes(f.Drive.At(OldPcDrive.QuickAccessFile)), File.ReadAllBytes(Path.Combine(f.BackupFolder, pins.StoredAt)));
        Assert.Equal("2560x1440", p.Facts!["resolution"]);                                     // the newest display configuration
        Assert.Equal("2560x1440", bob.Facts!["iconLayoutResolution"]);
        Golden.Check("settings-explorer.json", f.Scrub(json));
    }

    [Fact]
    public void A_quick_access_file_that_is_not_a_jump_list_is_not_kept()
    {
        using var f = new SettingsFixture();
        File.WriteAllText(f.Drive.At(OldPcDrive.QuickAccessFile), "not a jump list");
        var bob = ItemJson.Read<SettingsPayload>(f.Read(WindowsSettings.Explorer)).Users.Single();
        Assert.Null(bob.Files);
    }
}
