using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 4.4c: mouse and keyboard restored into the signed-in user's hive and undone; the same writes whoever runs PCPorter.</summary>
public sealed class InputRestoreTests : IDisposable
{
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Input() => _h.Payload("input", ItemJson.Write(new SettingsPayload("input",
    [
        new SettingsUser("bob", Bob,
        [
            Text(@"Control Panel\Mouse", "MouseSpeed", "1"),
            Text(@"Control Panel\Mouse", "SwapMouseButtons", "1"),
            Text(@"Control Panel\Cursors", "", "Windows Black"),
            Text(@"Control Panel\Keyboard", "KeyboardDelay", "0"),
            Text(@"Control Panel\Desktop", "WheelScrollLines", "5"),
            Text(@"Control Panel\Desktop", "WallPaper", @"C:\evil.jpg"),                 // not the input group's: left alone
            Number(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "AAPThreshold", 2),
        ]) { Facts = new Dictionary<string, string> { ["pointerScheme"] = "Windows Black" } },
    ], [], [])));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mouse_and_keyboard_are_restored_the_same_whoever_runs_PCPorter_and_undone(bool callerIsUser)
    {
        Input();
        var fake = new FakeTargetSystem(Me, callerIsUser).PlantValue(RegistryRoot.User, @"Control Panel\Mouse", "MouseSpeed", TargetValue.String("0"));
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal("1", TextOf(fake, @"Control Panel\Mouse", "MouseSpeed"));
        Assert.Equal("1", TextOf(fake, @"Control Panel\Mouse", "SwapMouseButtons"));
        Assert.Equal("Windows Black", TextOf(fake, @"Control Panel\Cursors", ""));
        Assert.Equal("5", TextOf(fake, @"Control Panel\Desktop", "WheelScrollLines"));
        Assert.Equal(TargetValue.DWord(2), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "AAPThreshold"));
        Assert.Null(fake.GetValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper"));
        Assert.Contains("next time you sign in", ran.Action("input:bob").Note, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void On_the_redirected_target_mouse_and_keyboard_are_restored_and_undone()
    {
        Input();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal("1", TextOf(real, @"Control Panel\Mouse", "SwapMouseButtons"));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
