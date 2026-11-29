using System.Text.Json;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.9: the checklist (plan 7.7) built from the other items, with live-only steps marked for a dead drive.</summary>
public sealed class ChecklistItemTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-checklist");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    [Fact]
    public void A_dead_drive_backup_gets_the_whole_checklist_with_the_live_only_steps_marked()
    {
        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        drive.AddBrowserExtras();
        drive.AddSecrets();
        var backup = Path.Combine(_dir.FullName, "backup");
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, [new AppsItem(), new SettingsItem(), new BrowsersItem(), new SecretsItem(), new ChecklistItem()],
                o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(backup));
        var json = store.Payload(ChecklistItem.ItemId, ChecklistItem.PayloadKey)!;
        var p = ItemJson.Read<ChecklistPayload>(json);
        Assert.False(p.FromRunningPc);
        var byId = p.Entries.ToDictionary(e => e.Id);
        Assert.True(byId["browsers/passwords"].LiveOnly);
        Assert.True(byId["security/credentials"].LiveOnly);
        Assert.True(byId["apps/start-pins"].LiveOnly);
        Assert.Contains(p.Entries, e => e is { Section: "wifi", LiveOnly: true } && e.Detail.Contains("Home WiFi", StringComparison.Ordinal));
        Assert.Contains(p.Entries, e => e is { Section: "security", LiveOnly: true } && e.Title.StartsWith("Certificates", StringComparison.Ordinal));
        Assert.Equal("https://aka.ms/myrecoverykey", byId["security/bitlocker"].Link);
        Assert.Contains("passkey", byId["security/passkeys"].Detail, StringComparison.Ordinal);
        Assert.Equal("ms-settings:activation", byId["licences/windows"].Link);
        Assert.Contains("HP Universal Printing PCL 6", byId["devices/printer-office-laser"].Detail, StringComparison.Ordinal);
        Assert.Contains(p.Entries, e => e.Section == "browsers" && e.Title.StartsWith("Google Chrome", StringComparison.Ordinal));
        Assert.Equal(p.Entries.Count, p.Entries.Select(e => e.Id).Distinct().Count());
        Assert.Equal(["accounts", "browsers", "wifi", "security", "licences", "devices", "apps"], p.Entries.Select(e => e.Section).Distinct());
        Golden.Check("checklist-dead-drive.json", json.Replace(JsonEncodedText.Encode(drive.Root.TrimEnd('\\')).ToString(), "<drive>"));
    }

    [Fact]
    public void From_the_running_old_PC_nothing_is_live_only_and_saved_sign_ins_are_listed_by_name()
    {
        var p = ChecklistItem.Build(new ChecklistInput(FromRunningPc: true)
        {
            Credentials = ["git:https://github.com", "Domain:target=nas"],
            Browsers = new BrowsersPayload([new BrowserProfileExport("bob", "Google Chrome", "Bob", @"browsers\bob\b.html", 2, [], "chrome://settings/importData")], [], []),
            EncryptedFiles = 3,
            Network = new NetworkPayload([], [new PrinterEntry(@"\\printsrv\Floor2", "bob", true, null, null)], [], [], []),
        });
        Assert.True(p.FromRunningPc);
        Assert.DoesNotContain(p.Entries, e => e.LiveOnly);
        var byId = p.Entries.ToDictionary(e => e.Id);
        Assert.Contains("git:https://github.com, Domain:target=nas", byId["security/credentials"].Detail, StringComparison.Ordinal);
        Assert.Contains("password-manager", byId["browsers/passwords"].Detail, StringComparison.Ordinal);    // the guided export
        Assert.Contains("certmgr.msc", byId["security/efs"].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("apps/start-pins", byId.Keys);
        Assert.DoesNotContain(p.Entries, e => e.Section == "devices");                                   // a network printer comes back by itself
    }

    [Fact]
    public void Credential_manager_names_are_read_from_cmdkey_without_secrets()
    {
        const string output = "\r\nCurrently stored credentials:\r\n\r\n    Target: LegacyGeneric:target=git:https://github.com\r\n    Type: Generic \r\n    User: bob\r\n    " +
            "Target: Domain:target=nas\r\n    Type: Domain Password\r\n    Target: https://api.example/?token=abcdefgh123\r\n";
        Assert.Equal(["LegacyGeneric:target=git:https://github.com", "Domain:target=nas", "https://api.example/?token=***"], ChecklistItem.CredentialTargets(output));
    }
}
