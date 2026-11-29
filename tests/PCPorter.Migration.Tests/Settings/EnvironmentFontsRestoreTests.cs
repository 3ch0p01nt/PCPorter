using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.4f: environment variables merged (PATH appended, nothing overwritten, every variable judged again) for the
/// user and the PC, and the user's fonts installed and registered; undone byte for byte; the same whoever runs PCPorter.
/// </summary>
public sealed class EnvironmentFontsRestoreTests : IDisposable
{
    static readonly byte[] Font = [0x00, 0x01, 0x00, 0x00, 0, 12, 0, 0, 0, 0, 0, 0, 7, 7];
    const string FontPath = Profile + @"\" + FontsRestore.FontsFolder + @"\Fira.ttf";
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Payloads()
    {
        static EnvVariable V(string name, string value, RegType type = RegType.String) => EnvironmentGroup.Decide(name, type, value);
        _h.Payload("environment", ItemJson.Write(new EnvironmentPayload(
            [new EnvUser("bob", Bob,
            [
                V("Path", @"C:\Tools\;C:\Python312;%USERPROFILE%\bin", RegType.ExpandString),
                V("JAVA_HOME", @"C:\Java\17"),
                V("EDITOR", "vim"),
                V("GITHUB_TOKEN", "ghp_abcdefghijklmnopqrstuvwxyz0123456789"),
                V("TEMP", @"C:\OldTemp"),
                new EnvVariable("COR_PROFILER", RegType.String, "{evil}", null, true, null),           // tampered: "restore" claimed
            ])],
            [V("Path", @"C:\Windows;C:\Program Files\Tool", RegType.ExpandString), V("TOOL_HOME", @"C:\Program Files\Tool")], [])));
        var kept = _h.Keep("font", @"settings\fonts\bob\Fira.ttf", Font, @"C:\Users\bob\AppData\Local\Microsoft\Windows\Fonts\Fira.ttf");
        _h.Payload("fonts", ItemJson.Write(new FontsPayload(
            [new FontsUser("bob", Bob,
            [
                new FontEntry("Fira Code (TrueType)", @"C:\Users\bob\AppData\Local\Microsoft\Windows\Fonts\Fira.ttf", kept, null),
                new FontEntry("Old Bitmap", @"C:\Users\bob\AppData\Local\Microsoft\Windows\Fonts\old.fon", null, "Only TrueType and OpenType fonts (.ttf, .otf, .ttc) are carried over."),
            ])], [])));
    }

    static FakeTargetSystem NewPc(bool callerIsUser = true) => new FakeTargetSystem(Me, callerIsUser)
        .PlantValue(RegistryRoot.User, EnvironmentRestore.UserKey, "Path", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;C:\Tools")))
        .PlantValue(RegistryRoot.User, EnvironmentRestore.UserKey, "EDITOR", TargetValue.String("notepad"))
        .PlantValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "Path", new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(@"C:\Windows\system32;C:\Windows")));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Variables_are_merged_and_fonts_installed_the_same_whoever_runs_PCPorter_and_undo_restores_the_new_PC(bool callerIsUser)
    {
        Payloads();
        var fake = NewPc(callerIsUser);
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);

        Assert.Equal(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;C:\Tools;C:\Python312;%USERPROFILE%\bin", TextOf(fake, "Environment", "Path"));
        Assert.Equal(RegType.ExpandString, fake.GetValue(RegistryRoot.User, "Environment", "Path")!.Type);
        Assert.Equal(@"C:\Java\17", TextOf(fake, "Environment", "JAVA_HOME"));
        Assert.Equal("notepad", TextOf(fake, "Environment", "EDITOR"));                                    // this PC's is kept
        Assert.Contains("EDITOR is set differently", ran.Action("environment:bob").Note, StringComparison.Ordinal);
        Assert.Null(fake.GetValue(RegistryRoot.User, "Environment", "GITHUB_TOKEN"));
        Assert.Null(fake.GetValue(RegistryRoot.User, "Environment", "TEMP"));
        Assert.Null(fake.GetValue(RegistryRoot.User, "Environment", "COR_PROFILER"));

        var machinePath = fake.GetValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "Path")!;
        Assert.Equal(@"C:\Windows\system32;C:\Windows;C:\Program Files\Tool", RegValueDecoder.AsString((machinePath.Type, machinePath.Data)));
        Assert.Equal(@"C:\Program Files\Tool", RegValueDecoder.AsString(fake.GetValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "TOOL_HOME") is { } t ? (t.Type, t.Data) : null));

        Assert.Equal(Font, fake.Content(FontPath));
        Assert.Equal(FontPath, TextOf(fake, FontsRestore.FontsKey, "Fira Code (TrueType)"));
        Assert.Contains("Old Bitmap", ran.Action("fonts:bob").Note, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void A_font_file_that_is_not_a_font_is_not_installed()
    {
        Payloads();
        _h.Backup.AddStored(@"settings\fonts\bob\Fira.ttf", [0x4D, 0x5A, 0, 0]);
        var fake = NewPc();
        var ran = _h.Run(fake);
        Assert.Null(fake.Content(FontPath));
        Assert.Null(fake.GetValue(RegistryRoot.User, FontsRestore.FontsKey, "Fira Code (TrueType)"));
        Assert.Contains("not the file that was saved", ran.Action("fonts:bob").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void On_the_redirected_target_variables_and_fonts_are_restored_and_undone()
    {
        Payloads();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        real.SetValue(RegistryRoot.User, "Environment", "Path", TargetValue.String(@"C:\Tools"));
        real.SetValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "Path", TargetValue.String(@"C:\Windows"));   // a real PC has it
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(@"C:\Tools;C:\Python312;%USERPROFILE%\bin", TextOf(real, "Environment", "Path"));
        Assert.Equal(Font, File.ReadAllBytes(Path.Combine(_h.Folder, "pc", "files", "C", FontPath[3..])));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
