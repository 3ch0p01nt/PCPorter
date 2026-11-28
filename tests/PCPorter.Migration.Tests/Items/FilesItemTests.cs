using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.2: the files item on the fixture drive (users, Public, data folders, finds, secrets routed by SecretPaths).</summary>
public sealed class FilesItemTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-files-item");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public FilesItemTests()
    {
        _drive.AddBackupEdgeCases();
        Plant(@"C:\Users\bob\Documents\Money\household.qdf", "quicken");
        Plant(@"C:\Users\bob\Documents\Taxes\return.tax2025", "turbotax");
        Plant(@"C:\Users\bob\Documents\OneNote Notebooks\Home\Recipes.one", "onenote");
        Plant(@"C:\Users\bob\OneDrive\Notes\Synced.one", "in the cloud");
        Plant(@"C:\Users\bob\Documents\Keys\release.keystore", "java keystore");
        Plant(@"C:\Projects\site\index.html", "<p>hi</p>");
        Plant(@"C:\Projects\Old.vhdx", "vhdx");
        Plant(@"C:\Intel\Logs\a.log", "vendor log");
    }

    void Plant(string oldPcPath, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_drive.At(oldPcPath))!);
        File.WriteAllText(_drive.At(oldPcPath), text);
    }

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    [Theory]
    [InlineData(@"Documents\Passwords.kdbx", FindKind.PasswordVault)]
    [InlineData(@"AppData\Roaming\Exodus\exodus.wallet\seed.seco", FindKind.CryptoWallet)]
    [InlineData(@"Documents\wallet.dat", FindKind.CryptoWallet)]
    [InlineData(@"Documents\Outlook Files\bob.pst", FindKind.OutlookData)]
    [InlineData(@"VMs\dev.vmdk", FindKind.VirtualDisk)]
    [InlineData(@"Documents\return.tax2024", FindKind.MoneyData)]
    [InlineData(@"Documents\Shop.qbw", FindKind.MoneyData)]
    [InlineData(@"Documents\OneNote Notebooks\a.one", FindKind.OneNote)]
    public void The_finder_recognises_what_people_miss(string path, FindKind kind) => Assert.Equal(kind, DontLoseIt.Classify(path, 10)!.Kind);

    [Theory]
    [InlineData(@"AppData\Local\Microsoft\Outlook\bob.ost")]
    [InlineData(@"OneDrive\Notes\a.one")]
    [InlineData(@"Documents\notes.tax")]
    [InlineData(@"Documents\photo.jpg")]
    public void The_finder_leaves_other_files_alone(string path) => Assert.Null(DontLoseIt.Classify(path, 10));

    [Fact]
    public void A_large_virtual_disk_is_flagged() => Assert.True(DontLoseIt.Classify(@"VMs\a.vhdx", DontLoseIt.LargeBytes)!.Large);

    [Fact]
    public void The_selection_takes_profiles_Public_and_data_folders_but_not_Windows_program_or_vendor_folders()
    {
        using var source = BackupSource.OldDrive(_drive.Root, FilesItem.Selection([@"D:\"]), runningWindowsDrive: @"Z:\");
        Assert.Equal([@"users\bob", @"users\Public", @"drives\C\Projects", @"drives\C\Tools"], source.Roots.Select(r => r.RelPrefix));
        Assert.Equal([@"C:\Users\bob", @"C:\Users\Public", @"C:\Projects", @"C:\Tools"], source.Roots.Select(r => r.OriginalPath));
        Assert.Contains(source.Notes, n => n.StartsWith(@"D:\ was on another drive", StringComparison.Ordinal));
    }

    PreflightInput Input() => new()
    {
        BackupFolder = BackupFolder,
        EstimateBytes = 1 << 20,
        Kind = SourceKind.OldDrive,
        OldDriveRoot = _drive.Root,
        Location = CaseLocation.Check(BackupFolder, scannedRoot: _drive.Root),
        Power = new PowerStatus(false, null, null),
    };

    [Fact]
    public void The_fixture_backup_writes_the_files_payload_with_finds_secrets_and_users()
    {
        var before = _drive.Fingerprint();
        IReadOnlyList<PlanEntry>? inventory = null;
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(_drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, Input(), [new FilesItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick },
                select: (_, found) => inventory = found);
        Assert.True(result.Items.Single().Ok, result.Items.Single().Error);
        Assert.Equal(before, _drive.Fingerprint());

        // Before the copy: the finds with their sizes; vaults ticked and noted as secrets, the cloud copy not listed.
        var vault = Assert.Single(inventory!, e => e.Key == @"find:users\bob\Documents\Passwords.kdbx");
        Assert.True(vault.Selected);
        Assert.Equal("Kept in the secrets folder.", vault.Note);
        Assert.DoesNotContain(inventory!, e => e.Key.Contains("Synced.one"));
        Assert.Contains(inventory!, e => e.Key == @"root:drives\C\Projects");

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
        var payload = ItemJson.Read<FilesPayload>(store.Payload(MigrationIds.Files, FilesItem.PayloadKey)!);
        var kdbx = Assert.Single(payload.Finds, f => f.Kind == FindKind.PasswordVault);
        Assert.Equal(@"secrets\users\bob\Documents\Passwords.kdbx", kdbx.StoredAt);
        Assert.True(File.Exists(Path.Combine(BackupFolder, kdbx.StoredAt!)));
        Assert.Equal(@"secrets\users\bob\Documents\Keys\release.keystore", Assert.Single(payload.Finds, f => f.Kind == FindKind.CryptoWallet).StoredAt);
        Assert.Null(Assert.Single(payload.Finds, f => f.Kind == FindKind.VirtualDisk).StoredAt);            // a disk image: quarantine list
        Assert.False(File.Exists(Path.Combine(BackupFolder, MigrationIds.Files, "users", "bob", "Documents", "Passwords.kdbx")));
        Assert.Equal(("bob", true), store.Users().Select(u => (u.Name, u.Selected)).Single());

        Golden.Check("files-payload.json", store.Payload(MigrationIds.Files, FilesItem.PayloadKey)!);
    }
}
