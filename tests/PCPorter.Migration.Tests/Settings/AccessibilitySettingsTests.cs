using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6e: Narrator, magnifier, contrast themes, text size, sticky keys and the tools that start at sign-in.</summary>
public sealed class AccessibilitySettingsTests
{
    [Fact]
    public void Accessibility_settings_are_kept_with_what_they_mean()
    {
        using var f = new SettingsFixture(plantFiles: false);
        var json = f.Read(WindowsSettings.Accessibility);
        var bob = ItemJson.Read<SettingsPayload>(json).Users.Single();
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Accessibility\StickyKeys", Name: "Flags", Text: "506" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\ScreenMagnifier", Name: "Magnification", Text: "200" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Narrator\NoRoam", Name: "SpeechSpeed" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Accessibility", Name: "Configuration", Text: "magnifierpane" });
        Assert.Equal(("125%", "off", "magnifierpane"), (bob.Facts!["textSize"], bob.Facts["highContrast"], bob.Facts["startsAtSignIn"]));
        Golden.Check("settings-accessibility.json", f.Scrub(json));
    }
}
