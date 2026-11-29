using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6c: mouse, pointer scheme, keyboard repeat, wheel and touchpad settings.</summary>
public sealed class InputSettingsTests
{
    [Fact]
    public void Mouse_keyboard_and_touchpad_settings_are_kept_with_the_pointer_scheme()
    {
        using var f = new SettingsFixture(plantFiles: false);
        var json = f.Read(WindowsSettings.Input);
        var bob = ItemJson.Read<SettingsPayload>(json).Users.Single();
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Mouse", Name: "SwapMouseButtons", Text: "1" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Cursors", Name: "", Text: "Windows Black" });          // the scheme is the default value
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Cursors", Name: "Arrow", Type: Collectors.Sources.RegType.ExpandString });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Keyboard", Name: "KeyboardDelay", Text: "1" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Desktop", Name: "WheelScrollLines", Text: "5" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", Name: "ScrollDirection" });
        Assert.DoesNotContain(bob.Values, v => v.Name == "WallPaper");                                                        // another group's value
        Assert.Equal("Windows Black", bob.Facts!["pointerScheme"]);
        Golden.Check("settings-input.json", f.Scrub(json));
    }
}
