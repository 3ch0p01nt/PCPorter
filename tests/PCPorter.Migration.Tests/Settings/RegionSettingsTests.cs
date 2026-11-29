using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6d: region formats, display languages, keyboards (input methods) and the PC's time zone.</summary>
public sealed class RegionSettingsTests
{
    [Fact]
    public void Region_languages_and_keyboards_are_kept()
    {
        using var f = new SettingsFixture(plantFiles: false);
        var json = f.Read(WindowsSettings.Region);
        var bob = ItemJson.Read<SettingsPayload>(json).Users.Single();
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\International", Name: "sShortDate", Text: "dd/MM/yyyy" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\International\Geo", Name: "Nation", Text: "242" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\International\User Profile\de-DE", Name: "0407:00000407" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Keyboard Layout\Preload", Name: "2", Text: "00000407" });
        Assert.Equal(("en-GB", "en-GB, de-DE", "2"), (bob.Facts!["locale"], bob.Facts["languages"], bob.Facts["keyboards"]));
        Golden.Check("settings-region.json", f.Scrub(json));
    }

    [Fact]
    public void The_time_zone_comes_from_the_old_PCs_current_control_set()
    {
        var dir = Directory.CreateTempSubdirectory("pcporter-region");
        try
        {
            var bob = new UserProfile(OldPcDrive.BobSid, "bob", dir.FullName, null, @"C:\Users\bob");
            var system = RegSpec.Root().Key("Select", k => k.Num("Current", 2))
                .Key(@"ControlSet001\Control\TimeZoneInformation", k => k.Str("TimeZoneKeyName", "Pacific Standard Time"))
                .Key(@"ControlSet002\Control\TimeZoneInformation", k => k.Str("TimeZoneKeyName", "GMT Standard Time").Num("DynamicDaylightTimeDisabled", 0));
            using var source = new FakeSystemSource(dir.FullName, system: system, userHives: new Dictionary<string, RegSpec> { [bob.Sid] = RegSpec.Root() }, users: [bob]);
            var p = WindowsSettings.Region.ReadPayload(new SettingsContext(source, [bob], dir.FullName, dir.FullName, new SettingsTools()), [], CancellationToken.None);
            Assert.Contains(p.Machine, v => v is { Key: @"HKLM\SYSTEM\CurrentControlSet\Control\TimeZoneInformation", Name: "TimeZoneKeyName", Text: "GMT Standard Time" });
            Assert.Equal("GMT Standard Time", p.Facts!["timeZone"]);
        }
        finally { TempTree.Remove(dir.FullName); }
    }
}
