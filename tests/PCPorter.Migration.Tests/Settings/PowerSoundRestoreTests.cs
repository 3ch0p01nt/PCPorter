using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.4g: Windows' own power plan made active again (undo switches back; a custom plan is only reported) and the
/// sound scheme with the old PC's own sounds; undone byte for byte; the same whoever runs PCPorter.
/// </summary>
public sealed class PowerSoundRestoreTests : IDisposable
{
    const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    const string Ding = @"AppEvents\Schemes\Apps\.Default\SystemAsterisk\.Current";
    static readonly byte[] Wave = [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8, 1, 2];
    static readonly string Kept = Profile + @"\" + SettingsWrite.SettingsFiles + @"\Sounds\01-ding.wav";
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    sealed class FakePower(string active) : IPowerPlans
    {
        public string ActivePlan { get; private set; } = active;
        public List<string> Set { get; } = [];
        public string? Active() => ActivePlan;
        public void SetActive(string planId) { Set.Add(planId); ActivePlan = planId; }
    }

    void Power(string plan, string name, bool builtIn) => _h.Payload("power", ItemJson.Write(new SettingsPayload("power", [],
        [new(@"HKLM\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme", RegType.String, Text: plan)], [])
    { Facts = new Dictionary<string, string> { ["activePlan"] = name, ["activePlanBuiltIn"] = builtIn ? "yes" : "no" } }));

    void Sound()
    {
        var file = _h.Keep("sound", @"settings\sound\bob\01-ding.wav", Wave, @"C:\Users\bob\Music\ding.wav");
        _h.Payload("sound", ItemJson.Write(new SettingsPayload("sound",
        [
            new SettingsUser("bob", Bob,
            [
                Text(@"AppEvents\Schemes", "", ".Current"),
                Text(Ding, "", @"C:\Users\bob\Music\ding.wav"),
                Text(@"AppEvents\Schemes\Apps\.Default\WindowsLogon\.Current", "", @"%SystemRoot%\media\Windows Logon.wav", RegType.ExpandString),
                Text(@"AppEvents\Schemes\Apps\.Default\Evil\Other", "", @"C:\evil.wav"),                // not an event's sound: left alone
            ]) { Files = [file], Facts = new Dictionary<string, string> { ["scheme"] = "Changed by you" } },
        ], [], [])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_built_in_power_plan_and_the_sounds_are_restored_the_same_whoever_runs_PCPorter_and_undone(bool callerIsUser)
    {
        Power(HighPerformance, "High performance", true);
        Sound();
        var power = new FakePower(Balanced);
        var fake = new FakeTargetSystem(Me, callerIsUser);
        var before = fake.Snapshot();
        var item = new SettingsItem(restoreTools: new SettingsRestoreTools(Power: power));
        var ran = _h.Run(fake, item);
        Assert.Equal(0, ran.Result.Failed);

        Assert.Equal(HighPerformance, power.ActivePlan);
        Assert.Equal(Wave, fake.Content(Kept));
        Assert.Equal(Kept, TextOf(fake, Ding, ""));
        Assert.Equal(@"%SystemRoot%\media\Windows Logon.wav", TextOf(fake, @"AppEvents\Schemes\Apps\.Default\WindowsLogon\.Current", ""));
        Assert.Equal(".Current", TextOf(fake, @"AppEvents\Schemes", ""));
        Assert.Null(fake.GetValue(RegistryRoot.User, @"AppEvents\Schemes\Apps\.Default\Evil\Other", ""));
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Equal(Balanced, power.ActivePlan);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void A_custom_power_plan_is_only_reported_and_nothing_is_switched()
    {
        Power("11111111-2222-3333-4444-555555555555", "Quiet nights", false);
        var power = new FakePower(Balanced);
        var ran = _h.Run(new FakeTargetSystem(Me), new SettingsItem(restoreTools: new SettingsRestoreTools(Power: power)));
        Assert.Empty(power.Set);
        Assert.Contains("Quiet nights", ran.Action("power:machine").Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c")]
    [InlineData("{8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C}", "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c")]
    [InlineData("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c /hibernate off", null)]
    [InlineData("scheme_min", null)]
    public void Only_a_bare_plan_id_reaches_powercfg(string text, string? id)
    {
        Assert.Equal(id, WindowsPowerPlans.PlanId(text));
        Assert.Throws<InvalidOperationException>(() => new WindowsPowerPlans());
    }

    [Fact]
    public void On_the_redirected_target_the_sounds_are_restored_and_undone()
    {
        Sound();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal(Kept, TextOf(real, Ding, ""));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
