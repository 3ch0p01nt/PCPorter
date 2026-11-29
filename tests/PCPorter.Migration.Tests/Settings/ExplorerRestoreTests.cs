using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 4.4b: Explorer options and Quick Access pins restored and undone; icon layout left to the sign-in step; same writes whoever runs PCPorter.</summary>
public sealed class ExplorerRestoreTests : IDisposable
{
    const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    static readonly byte[] JumpList = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3];
    static readonly string Pins = Profile + @"\" + WindowsSettings.QuickAccessJumpList;
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Explorer()
    {
        var pins = _h.Keep("Quick Access pins", @"settings\explorer\bob\f01b4d95cf55d32a.automaticDestinations-ms", JumpList);
        var user = new SettingsUser("bob", Bob,
        [
            Number(Advanced, "HideFileExt", 0),
            Number(Advanced, "Hidden", 1),
            Number(@"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent", 0),
            new(@"HKCU\Software\Microsoft\Windows\Shell\Bags\1\Desktop", "IconLayouts", Collectors.Sources.RegType.Binary, Data: "AAAA"),
        ]) { Files = [pins] };
        _h.Payload("explorer", ItemJson.Write(new SettingsPayload("explorer", [user], [], [])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explorer_options_and_Quick_Access_pins_are_restored_the_same_whoever_runs_PCPorter_and_undone(bool callerIsUser)
    {
        Explorer();
        var fake = new FakeTargetSystem(Me, callerIsUser).PlantFile(Pins, [9, 9]).PlantValue(RegistryRoot.User, Advanced, "HideFileExt", TargetValue.DWord(1));
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(TargetValue.DWord(0), fake.GetValue(RegistryRoot.User, Advanced, "HideFileExt"));
        Assert.Equal(TargetValue.DWord(1), fake.GetValue(RegistryRoot.User, Advanced, "Hidden"));
        Assert.Equal(TargetValue.DWord(0), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent"));
        Assert.Equal(JumpList, fake.Content(Pins));
        Assert.Null(fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows\Shell\Bags\1\Desktop", "IconLayouts"));
        Assert.Contains("sign-in step", ran.Action("explorer:bob").Note, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void On_the_redirected_target_Explorer_settings_are_restored_and_undone()
    {
        Explorer();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal(TargetValue.DWord(1), real.GetValue(RegistryRoot.User, Advanced, "Hidden"));
        Assert.Equal(JumpList, File.ReadAllBytes(Path.Combine(_h.Folder, "pc", "files", "C", Pins[3..])));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
