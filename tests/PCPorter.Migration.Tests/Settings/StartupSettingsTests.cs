using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6h: startup apps and non-Microsoft scheduled tasks, with the signer recorded and unsigned ones flagged.</summary>
public sealed class StartupSettingsTests
{
    /// <summary>sync.exe is signed; every other program that exists is not.</summary>
    sealed class FakeSignatures : ISignatureChecker
    {
        public List<string> Checked { get; } = [];

        public SignatureInfo Check(string path)
        {
            Checked.Add(path);
            if (!File.Exists(path)) return new(SignatureStatus.FileMissing, null, false);
            return Path.GetFileName(path).Equals("sync.exe", StringComparison.OrdinalIgnoreCase)
                ? new(SignatureStatus.Valid, "Sync Tool Ltd", false)
                : new(SignatureStatus.Unsigned, null, false);
        }
    }

    [Fact]
    public void Startup_apps_and_tasks_are_kept_with_signer_and_flags_and_no_passwords()
    {
        var signatures = new FakeSignatures();
        using var f = new SettingsFixture(plantFiles: false, tools: new SettingsTools(signatures));
        var json = f.Read(new StartupGroup());
        var p = ItemJson.Read<StartupPayload>(json);

        var sync = p.Apps.Single(a => a.Name == "Sync");
        Assert.Equal(("bob", "Sync Tool Ltd", SignatureStatus.Valid, false), (sync.User, sync.Signer, sync.Signature, sync.Unsigned));
        Assert.Contains("***", sync.Command);
        Assert.DoesNotContain(OldPcDrive.Canary, json, StringComparison.Ordinal);

        var updater = p.Apps.Single(a => a.Name == "Updater");
        Assert.True(updater.Unsigned);
        Assert.NotNull(updater.Flagged);                                    // random name in AppData: the Health report flags it
        Assert.Equal(@"C:\Users\bob\AppData\Roaming\x7f3kq9zpw.exe", updater.Program);
        Assert.Contains(p.Apps, a => a.Location.StartsWith("Startup folder", StringComparison.Ordinal) && a.Name == "run.bat");

        Assert.Equal([@"\Backup", @"\Leftover", @"\Updater"], p.Tasks.Select(t => t.Path));
        var backup = p.Tasks.Single(t => t.Path == @"\Backup");
        Assert.Contains("backup.exe", backup.Definition);                   // the task file, to recreate it
        Assert.Equal(SignatureStatus.FileMissing, backup.Signature);
        Assert.True(p.Tasks.Single(t => t.Path == @"\Updater").Unsigned);
        Assert.Contains(p.Notes, n => n.Contains("not signed", StringComparison.Ordinal));
        Assert.NotEmpty(signatures.Checked);
        Golden.Check("settings-startup.json", f.Scrub(json));
    }

    [Theory]
    [InlineData(@"Task Scheduler\Microsoft", true)]
    [InlineData(@"Task Scheduler\Microsoft\Windows\Defrag", true)]
    [InlineData(@"Task Scheduler\MicrosoftEdgeUpdate", false)]          // Edge's updater is an app's task, not part of Windows
    [InlineData(@"Task Scheduler", false)]
    [InlineData(@"Task Scheduler\Contoso", false)]
    public void Windows_own_tasks_are_left_out(string location, bool microsoft) => Assert.Equal(microsoft, StartupGroup.IsMicrosoftTask(location));
}
