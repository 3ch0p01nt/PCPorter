using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6g: the active power plan (a custom plan with its settings) and the sound scheme with custom sound files.</summary>
public sealed class PowerSoundSettingsTests
{
    [Fact]
    public void The_active_custom_power_plan_is_kept_with_its_settings()
    {
        using var f = new SettingsFixture(plantFiles: false);
        var json = f.Read(WindowsSettings.Power);
        var p = ItemJson.Read<SettingsPayload>(json);
        Assert.Empty(p.Users);
        Assert.Contains(p.Machine, v => v is { Name: "ActivePowerScheme", Text: OldPcDrive.QuietPlan });
        Assert.Contains(p.Machine, v => v.Name == "ACSettingIndex" && v.Key.EndsWith(@"\29f6c1db-86da-48c5-9fdb-f2b67b1f44da", StringComparison.Ordinal));
        Assert.DoesNotContain(p.Machine, v => v.Key.Contains("381b4222", StringComparison.Ordinal));          // a built-in plan the new PC has too
        Assert.Equal(("Quiet", "no"), (p.Facts!["activePlan"], p.Facts["activePlanBuiltIn"]));
        Golden.Check("settings-power.json", f.Scrub(json));
    }

    [Theory]
    [InlineData("381b4222-f694-41f0-9685-ff5bb260df2e", "Balanced")]
    [InlineData("8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C", "High performance")]
    [InlineData("a1841308-3541-4fab-bc81-f71556f20b4a", "Power saver")]
    [InlineData("e9a42b02-d5df-448d-aa00-03f14749eb61", "Ultimate Performance")]
    public void Built_in_plans_are_known_by_their_id(string id, string name) => Assert.Equal(name, WindowsSettings.BuiltInPlan(id));

    [Theory]
    [InlineData(@"@%SystemRoot%\system32\powrprof.dll,-12,Quiet", "Quiet")]
    [InlineData("My plan", "My plan")]
    [InlineData(@"@%SystemRoot%\system32\powrprof.dll,-12", null)]
    public void A_plan_name_comes_from_its_friendly_name(string friendly, string? name) => Assert.Equal(name, WindowsSettings.PlanName(friendly));

    [Fact]
    public void The_sound_scheme_and_its_custom_sounds_are_kept()
    {
        using var f = new SettingsFixture();
        var json = f.Read(WindowsSettings.Sound);
        var bob = ItemJson.Read<SettingsPayload>(json).Users.Single();
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\AppEvents\Schemes", Name: "", Text: ".Current" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\AppEvents\Schemes\Apps\.Default\SystemAsterisk\.Current", Text: OldPcDrive.CustomSound });
        Assert.Contains(bob.Values, v => v.Key == @"HKCU\AppEvents\Schemes\Apps\.Default\.Default\.Current");
        Assert.DoesNotContain(bob.Values, v => v.Key.EndsWith(@"\.Default\.Default", StringComparison.Ordinal));   // only what is in use
        var sound = bob.Files!.Single();                                                    // Windows' own sounds are on the new PC
        Assert.Equal((OldPcDrive.CustomSound, "sound"), (sound.OriginalPath, sound.Role));
        Assert.Equal("Changed by you", bob.Facts!["scheme"]);
        Golden.Check("settings-sound.json", f.Scrub(json));
    }
}
