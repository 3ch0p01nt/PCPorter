using System.Text;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.8: Wi-Fi, certificates, VPN and the secret files, only in secrets\; the canary never appears anywhere else.</summary>
public sealed class SecretsItemTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-secrets");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");
    string WorkFolder => Path.Combine(_dir.FullName, "work");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    BackupJobResult BackUp(OldPcDrive drive, IReadOnlyList<IBackupItem> items, IReadOnlySet<string>? unticked = null)
    {
        using var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\");
        var result = BackupJob.Run(source, new PreflightInput
        {
            BackupFolder = BackupFolder, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
            Location = CaseLocation.Check(BackupFolder, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
        }, items, o => unticked is null ? o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }
            : o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick, Excludes = new ExcludeRules(RuleSet.Default(), unticked) },
            workFolder: WorkFolder);
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
        return result;
    }

    static bool Holds(byte[] data, string text) =>
        data.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;

    [Fact]
    public void Canary_a_planted_secret_is_only_ever_in_the_secrets_folder()
    {
        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        drive.AddAppData();
        drive.AddBrowserExtras();
        drive.AddSecrets();
        BackUp(drive, [new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(), new SettingsItem(), new BrowsersItem(), new SecretsItem()]);

        var secrets = Path.Combine(BackupFolder, MigrationIds.Secrets) + Path.DirectorySeparatorChar;
        var all = Directory.EnumerateFiles(BackupFolder, "*", SearchOption.AllDirectories).ToList();
        var leaks = all.Where(f => !f.StartsWith(secrets, StringComparison.OrdinalIgnoreCase) && Holds(File.ReadAllBytes(f), OldPcDrive.Canary)).ToList();
        Assert.True(leaks.Count == 0, "The canary is outside secrets\\ in: " + string.Join(", ", leaks.Select(l => Path.GetRelativePath(BackupFolder, l))));
        // The test can see it: the planted secrets are in secrets\ (SSH key, vault, password export).
        Assert.True(all.Count(f => f.StartsWith(secrets, StringComparison.OrdinalIgnoreCase) && Holds(File.ReadAllBytes(f), OldPcDrive.Canary)) >= 3);
        Assert.Contains(all, f => f.EndsWith(BackupLayout.DbName, StringComparison.OrdinalIgnoreCase));         // backup.db was searched too
        Assert.False(Directory.Exists(WorkFolder) && Directory.EnumerateFileSystemEntries(WorkFolder, "*", SearchOption.AllDirectories).Any());

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
        var p = ItemJson.Read<SecretsPayload>(store.Payload(MigrationIds.Secrets, SecretsItem.PayloadKey)!);
        Assert.True(p.Kept);
        var home = p.Wifi.Single(w => w.Name == "Home WiFi");
        Assert.Equal(("wpa2psk", false), (home.Authentication, home.HasKey));                     // the key is stripped: it only works on the old Windows
        var xml = File.ReadAllText(Path.Combine(BackupFolder, home.StoredAt!));
        Assert.Contains("<name>Home WiFi</name>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("keyMaterial", xml, StringComparison.Ordinal);
        Assert.Contains(p.Checklist, c => c.StartsWith("Wi-Fi \"Home WiFi\": enter its password again", StringComparison.Ordinal));
        Assert.DoesNotContain(p.Checklist, c => c.Contains("CafeFree", StringComparison.Ordinal));          // open: nothing to re-enter
        Assert.Contains(p.Checklist, c => c.StartsWith("Certificates with private keys", StringComparison.Ordinal));   // live only
        Assert.Empty(p.Certificates);
        Assert.Equal(["bob", "all users"], p.Vpn.Select(v => v.Scope));
        Assert.Contains(p.Files, f => f is { Kind: SecretKind.SshKey } && f.Path.EndsWith(@"\.ssh\id_rsa", StringComparison.Ordinal));
        Assert.Contains(p.Files, f => f is { Kind: SecretKind.PasswordVault } && f.Path.EndsWith("Vault.kdbx", StringComparison.Ordinal));
        Assert.Contains(p.Files, f => f is { Kind: SecretKind.PasswordExport } && f.Path.EndsWith("Edge Passwords.csv", StringComparison.Ordinal));
        Assert.Contains(p.Files, f => f is { Kind: SecretKind.VpnConnection });                             // the file copy routes rasphone.pbk too
    }

    [Fact]
    public void With_back_up_secrets_off_nothing_is_written_to_secrets()
    {
        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        drive.AddSecrets();
        BackUp(drive, [new FilesItem(), new SecretsItem()], new HashSet<string> { "secrets" });
        Assert.False(Directory.Exists(Path.Combine(BackupFolder, MigrationIds.Secrets)));
        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
        var p = ItemJson.Read<SecretsPayload>(store.Payload(MigrationIds.Secrets, SecretsItem.PayloadKey)!);
        Assert.False(p.Kept);
        Assert.Empty(p.Wifi);
        Assert.Empty(p.Files);
        Assert.Contains(p.Notes, n => n.Contains("\"Back up secrets\" was off", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("exFAT", true)]
    [InlineData("FAT32", true)]
    [InlineData("NTFS", false)]
    public void Drives_without_permissions_get_the_secrets_warning(string fs, bool warned)
    {
        var w = SecretsItem.DriveWarning(fs);
        Assert.Equal(warned, w is not null);
        if (warned) Assert.Contains("Back up secrets", w);
    }

    sealed class NoVolume : IVolumeProbe { public VolumeFacts? Read(string path) => null; }
    sealed class NoSnapshots : ISnapshotProvider { public ISnapshot Create(string volumeRoot) => throw new InvalidOperationException("no snapshots here"); }

    sealed class FakeCertificates : ICertificateExporter
    {
        public List<string> Folders { get; } = [];
        public IReadOnlyList<CertificateResult> Export(string workFolder)
        {
            Folders.Add(workFolder);
            Directory.CreateDirectory(workFolder);
            var pfx = Path.Combine(workFolder, "AA11.pfx");
            File.WriteAllText(pfx, "pfx " + OldPcDrive.Canary);
            var pw = Path.Combine(workFolder, "AA11.password.txt");
            File.WriteAllText(pw, OldPcDrive.Canary);
            return [new("CN=Bob Signing", "AA11", pfx, pw, null), new("CN=Work VPN", "BB22", null, null, "Its private key is marked as not exportable.")];
        }
    }

    [Fact]
    public void On_the_running_old_PC_wifi_keys_and_certificates_are_exported_through_the_work_folder()
    {
        var profile = Directory.CreateDirectory(Path.Combine(_dir.FullName, "Users", "bob")).FullName;
        File.WriteAllText(Path.Combine(profile, "notes.txt"), "hi");
        var bob = new UserProfile(OldPcDrive.BobSid, "bob", profile, null, profile);
        using var oldPc = new FakeSystemSource(@"C:\", users: [bob], live: true);
        var netsh = new FakeProcessRunner((exe, args) =>
        {
            var folder = args.Single(a => a.StartsWith("folder=", StringComparison.Ordinal))["folder=".Length..];
            File.WriteAllText(Path.Combine(folder, "Wi-Fi-Home WiFi.xml"), OldPcDrive.WlanProfile("Home WiFi", "WPA2PSK", OldPcDrive.Canary).Replace("<protected>true</protected>", "<protected>false</protected>"));
            return new ProcessResult(0, "", false);
        });
        var certs = new FakeCertificates();
        using var source = BackupSource.Live([new SelectedFolder(profile, @"users\bob", RootKind.Profile)], new NoVolume(), new NoSnapshots(), oldPc);
        var rules = RuleSet.Default();
        var context = new BackupContext(oldPc, source, BackupFolder, rules, new ExcludeRules(rules), TimeProvider.System) { WorkFolder = WorkFolder };
        Directory.CreateDirectory(BackupFolder);
        var item = new SecretsItem(netsh, certs);
        using (var store = BackupStore.Open(BackupLayout.Db(BackupFolder)))
            item.Backup(context, store, item.Inventory(context, CancellationToken.None).Where(e => e.Selected).ToList(), CancellationToken.None);

        // netsh writes the clear-text keys into the case's private work folder, never %TEMP%.
        Assert.StartsWith("netsh.exe wlan export profile key=clear folder=" + WorkFolder + Path.DirectorySeparatorChar, netsh.Started.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(WorkFolder + Path.DirectorySeparatorChar, certs.Folders.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.EnumerateFileSystemEntries(WorkFolder, "*", SearchOption.AllDirectories).Any());           // nothing left behind

        using var read = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
        var payload = read.Payload(MigrationIds.Secrets, SecretsItem.PayloadKey)!;
        Assert.DoesNotContain(OldPcDrive.Canary, payload, StringComparison.Ordinal);
        var p = ItemJson.Read<SecretsPayload>(payload);
        var wifi = p.Wifi.Single();
        Assert.Equal(("Home WiFi", true), (wifi.Name, wifi.HasKey));
        Assert.Contains(OldPcDrive.Canary, File.ReadAllText(Path.Combine(BackupFolder, wifi.StoredAt!)));                 // for netsh add profile on the new PC
        Assert.StartsWith(Path.Combine("secrets", "wifi"), wifi.StoredAt);
        var signing = p.Certificates.Single(c => c.Thumbprint == "AA11");
        Assert.True(File.Exists(Path.Combine(BackupFolder, signing.StoredAt!)) && File.Exists(Path.Combine(BackupFolder, signing.PasswordFile!)));
        Assert.Contains(p.Checklist, c => c.StartsWith("Certificate \"CN=Work VPN\": Its private key is marked as not exportable.", StringComparison.Ordinal));
        var leaks = Directory.EnumerateFiles(BackupFolder, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(BackupFolder, f).StartsWith("secrets", StringComparison.OrdinalIgnoreCase) && Holds(File.ReadAllBytes(f), OldPcDrive.Canary));
        Assert.Empty(leaks);
    }
}
