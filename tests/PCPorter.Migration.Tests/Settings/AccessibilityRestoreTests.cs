using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 4.4e: accessibility restored into the signed-in user's hive and undone; the same writes whoever runs PCPorter.</summary>
public sealed class AccessibilityRestoreTests : IDisposable
{
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Accessibility() => _h.Payload("accessibility", ItemJson.Write(new SettingsPayload("accessibility",
    [
        new SettingsUser("bob", Bob,
        [
            Text(@"Control Panel\Accessibility\HighContrast", "Flags", "127"),
            Text(@"Control Panel\Accessibility\StickyKeys", "Flags", "510"),
            Number(@"Software\Microsoft\Accessibility", "TextScaleFactor", 150),
            Number(@"Software\Microsoft\ScreenMagnifier", "Magnification", 200),
            Number(@"Software\Microsoft\Narrator\NoRoam", "SpeechRate", 12),
            Text(@"Software\Microsoft\Windows NT\CurrentVersion\Accessibility", "Configuration", "narrator"),
            Text(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell", @"C:\evil.exe"),       // never the group's
        ]) { Facts = new Dictionary<string, string> { ["textSize"] = "150%" } },
    ], [], [])));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Accessibility_is_restored_the_same_whoever_runs_PCPorter_and_undone(bool callerIsUser)
    {
        Accessibility();
        var fake = new FakeTargetSystem(Me, callerIsUser);
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal("127", TextOf(fake, @"Control Panel\Accessibility\HighContrast", "Flags"));
        Assert.Equal("510", TextOf(fake, @"Control Panel\Accessibility\StickyKeys", "Flags"));
        Assert.Equal(TargetValue.DWord(150), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Accessibility", "TextScaleFactor"));
        Assert.Equal(TargetValue.DWord(200), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\ScreenMagnifier", "Magnification"));
        Assert.Equal(TargetValue.DWord(12), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Narrator\NoRoam", "SpeechRate"));
        Assert.Equal("narrator", TextOf(fake, @"Software\Microsoft\Windows NT\CurrentVersion\Accessibility", "Configuration"));
        Assert.Null(fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell"));
        Assert.Contains("150%", ran.Action("accessibility:bob").Note, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void On_the_redirected_target_accessibility_is_restored_and_undone()
    {
        Accessibility();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal("127", TextOf(real, @"Control Panel\Accessibility\HighContrast", "Flags"));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
