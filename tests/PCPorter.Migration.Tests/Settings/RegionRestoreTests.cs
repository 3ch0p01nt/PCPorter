using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 4.4d: formats, languages and keyboards restored and undone; the PC's time zone only reported; the same writes whoever runs PCPorter.</summary>
public sealed class RegionRestoreTests : IDisposable
{
    const string International = @"Control Panel\International";
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Region() => _h.Payload("region", ItemJson.Write(new SettingsPayload("region",
    [
        new SettingsUser("bob", Bob,
        [
            Text(International, "LocaleName", "de-DE"),
            Text(International, "sShortDate", "dd.MM.yyyy"),
            new(@"HKCU\Control Panel\International\User Profile", "Languages", RegType.MultiString, Items: ["de-DE", "en-US"]),
            Number(@"Control Panel\International\User Profile\de-DE", "0407:00000407", 1),
            Text(@"Keyboard Layout\Preload", "1", "00000407"),
            Text(@"Keyboard Layout\Preload", "2", "00000409"),
        ]) { Facts = new Dictionary<string, string> { ["languages"] = "de-DE, en-US" } },
    ], [new(@"HKLM\SYSTEM\CurrentControlSet\Control\TimeZoneInformation", "TimeZoneKeyName", RegType.String, Text: "W. Europe Standard Time")], [])
    { Facts = new Dictionary<string, string> { ["timeZone"] = "W. Europe Standard Time" } }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Formats_languages_and_keyboards_are_restored_the_same_whoever_runs_PCPorter_and_undone(bool callerIsUser)
    {
        Region();
        var fake = new FakeTargetSystem(Me, callerIsUser).PlantValue(RegistryRoot.User, International, "LocaleName", TargetValue.String("en-US"));
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal("de-DE", TextOf(fake, International, "LocaleName"));
        Assert.Equal("dd.MM.yyyy", TextOf(fake, International, "sShortDate"));
        Assert.Equal(["de-DE", "en-US"], RegValueDecoder.AsMulti(fake.GetValue(RegistryRoot.User, International + @"\User Profile", "Languages") is { } v ? (v.Type, v.Data) : null)!);
        Assert.Equal(TargetValue.DWord(1), fake.GetValue(RegistryRoot.User, International + @"\User Profile\de-DE", "0407:00000407"));
        Assert.Equal("00000409", TextOf(fake, @"Keyboard Layout\Preload", "2"));
        Assert.Contains("de-DE, en-US", ran.Action("region:bob").Note, StringComparison.Ordinal);

        Assert.Contains("W. Europe Standard Time", ran.Action("region:machine").Note, StringComparison.Ordinal);       // reported, not changed
        Assert.DoesNotContain(fake.Writes, w => w.Target.StartsWith("Machine", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void On_the_redirected_target_the_region_is_restored_and_undone()
    {
        Region();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal("de-DE", TextOf(real, International, "LocaleName"));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
