using PCPorter.Collectors.Health;
using PCPorter.Collectors.Offline;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class PreflightTests
{
    sealed class Probe(string fileSystem = "NTFS", long free = 1L << 40, bool? dirty = false, bool missing = false) : IVolumeProbe
    {
        public VolumeFacts? Read(string path) => missing ? null : new(Path.GetPathRoot(path)!, fileSystem, 4096, free, 2L << 40, 7, dirty);
    }

    static PreflightInput Input(IVolumeProbe? probe = null) => new()
    {
        BackupFolder = @"E:\PCPorter\Backup",
        EstimateBytes = 10L << 30,
        Kind = SourceKind.Live,
        LiveSystemDrive = "C:",
        Probe = probe ?? new Probe(),
        Location = new CaseLocationResult(true, null),
        Power = new PowerStatus(HasBattery: true, OnBattery: false, Percent: 90),
    };

    static PreflightFinding Only(PreflightResult r, string id) => Assert.Single(r.Findings, f => f.Id == id);

    [Fact]
    public void A_good_usb_drive_and_a_healthy_pc_start_without_findings()
    {
        var r = Preflight.Check(Input());
        Assert.True(r.CanStart);
        Assert.Empty(r.Findings);
        Assert.False(r.ImportantFirst);
    }

    [Fact]
    public void A_refused_location_stops_the_run()
    {
        var r = Preflight.Check(Input() with { Location = new CaseLocationResult(false, "Network folders are not allowed.") });
        Assert.False(r.CanStart);
        Assert.Equal(PreflightLevel.Refuse, Only(r, "target-location").Level);
    }

    [Theory]
    [InlineData("FAT32", "4 GB")]
    [InlineData("NTFS", "needs about")]       // too little room (see the probe below)
    public void Fat32_and_a_too_small_drive_are_refused(string fileSystem, string words)
    {
        var r = Preflight.Check(Input(new Probe(fileSystem, free: fileSystem == "NTFS" ? 1L << 30 : 1L << 40)));
        Assert.False(r.CanStart);
        Assert.Contains(words, Only(r, "target-drive").Message);
    }

    [Fact]
    public void An_unplugged_target_is_refused() => Assert.False(Preflight.Check(Input(new Probe(missing: true))).CanStart);

    [Fact]
    public void Exfat_is_allowed_with_its_warnings_and_a_dirty_drive_is_warned_about()
    {
        var r = Preflight.Check(Input(new Probe("exFAT", dirty: true)));
        Assert.True(r.CanStart);
        Assert.Equal(3, r.Findings.Count(f => f.Id == "target-note" && f.Level == PreflightLevel.Warn));
        Assert.Contains(r.Findings, f => f.Message.Contains("anyone with the drive"));
        Assert.Contains(r.Findings, f => f.Message.Contains("not removed safely"));
    }

    [Fact]
    public void A_live_backup_onto_the_pcs_own_windows_drive_is_refused()
    {
        var r = Preflight.Check(Input() with { BackupFolder = @"C:\PCPorterCases\backup" });
        Assert.Contains("own Windows drive", Only(r, "target-system-drive").Message);
        Assert.False(r.CanStart);
        // From an old drive, this PC's C: is a fine target.
        Assert.True(Preflight.Check(Input() with { BackupFolder = @"C:\PCPorterCases\backup", Kind = SourceKind.OldDrive, OldDriveRoot = @"F:\" }).CanStart);
    }

    [Fact]
    public void The_old_drive_itself_is_refused_as_the_target()
    {
        var r = Preflight.Check(Input() with { Kind = SourceKind.OldDrive, OldDriveRoot = @"E:\" });
        Assert.Equal(PreflightLevel.Refuse, Only(r, "target-old-drive").Level);
    }

    [Theory]
    [InlineData("Warning", null, "source-disk-health")]
    [InlineData("Unhealthy", null, "source-disk-health")]
    [InlineData("Healthy", 95, "source-disk-wear")]
    public void A_failing_old_disk_warns_and_copies_the_important_folders_first(string health, int? wear, string id)
    {
        var disk = new PhysicalDiskInfo("0", "Samsung SSD", "SSD", "NVMe", 512L << 30, health, wear, 40, 20000);
        var r = Preflight.Check(Input() with { SourceDisks = [disk] });
        Assert.True(r.CanStart);
        Assert.Equal(PreflightLevel.Warn, Only(r, id).Level);
        Assert.Contains("Documents, Desktop and Pictures", Only(r, id).Message);
        Assert.True(r.ImportantFirst);
    }

    [Fact]
    public void A_hot_disk_is_a_warning_but_does_not_change_the_order()
    {
        var r = Preflight.Check(Input() with { SourceDisks = [new PhysicalDiskInfo("0", "Disk", "HDD", "SATA", 1L << 40, "Healthy", null, 75, null)] });
        Assert.Equal(PreflightLevel.Warn, Only(r, "source-disk-temperature").Level);
        Assert.False(r.ImportantFirst);
    }

    [Fact]
    public void A_bitlocker_locked_drive_is_refused_with_where_to_find_the_key()
    {
        var r = Preflight.Check(Input() with { Kind = SourceKind.OldDrive, OldDriveRoot = @"F:\", OldDriveLocked = true });
        var f = Only(r, "old-drive-locked");
        Assert.Equal(PreflightLevel.Refuse, f.Level);
        Assert.Contains("File Explorer", f.Message);
        Assert.Contains("aka.ms/myrecoverykey", f.Message);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(null, true)]
    public void A_hibernated_or_dirty_old_drive_is_refused_with_the_fix_unless_the_owner_backs_up_anyway(bool? hibernated, bool? dirty)
    {
        var unclean = Input() with { Kind = SourceKind.OldDrive, OldDriveRoot = @"F:\", OldDriveSafety = new VolumeSafetyReport(hibernated, dirty, null) };
        var r = Preflight.Check(unclean);
        Assert.False(r.CanStart);
        Assert.Contains("hold Shift", Only(r, "old-drive-unclean").Message);

        var anyway = Preflight.Check(unclean with { AcceptUncleanOldDrive = true });
        Assert.True(anyway.CanStart);
        Assert.Equal(PreflightLevel.Warn, Only(anyway, "old-drive-unclean").Level);
    }

    [Theory]
    [InlineData(true, 30, true)]
    [InlineData(true, 49, true)]
    [InlineData(true, 50, false)]
    [InlineData(false, 10, false)]     // plugged in
    public void Low_battery_on_battery_power_is_warned_about(bool onBattery, int percent, bool warned)
    {
        var r = Preflight.Check(Input() with { Power = new PowerStatus(true, onBattery, percent) });
        Assert.Equal(warned, r.Findings.Any(f => f.Id == "battery" && f.Level == PreflightLevel.Warn));
        Assert.True(r.CanStart);
    }

    [Fact]
    public void A_desktop_without_a_battery_gets_no_battery_warning() =>
        Assert.Empty(Preflight.Check(Input() with { Power = new PowerStatus(false, null, null) }).Findings);

    [Fact]
    public void Onedrive_folder_backup_is_explained_per_user()
    {
        var bob = new UserProfile("S-1-5-21-1-2-3-1001", "bob", @"D:\Users\bob", null, @"C:\Users\bob");
        var shell = RegSpec.Root().Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", k => k
            .Exp("Personal", @"%USERPROFILE%\OneDrive\Documents").Exp("Desktop", @"C:\Users\bob\OneDrive - Contoso\Desktop").Exp("My Pictures", @"%USERPROFILE%\Pictures"));
        using var source = new FakeSystemSource(@"D:\", userHives: new Dictionary<string, RegSpec> { [bob.Sid] = shell }, users: [bob]);

        var folders = Preflight.CloudFoldersOf(source);
        Assert.Equal(["Documents", "Desktop"], folders.Select(f => f.Folder));

        var r = Preflight.Check(Input() with { CloudFolders = folders });
        var note = Only(r, "cloud-folders");
        Assert.Equal(PreflightLevel.Note, note.Level);
        Assert.StartsWith("bob's Documents and Desktop are kept in OneDrive", note.Message);
        Assert.True(r.CanStart);
    }

    [Fact]
    public void Power_status_of_this_pc_can_be_read() => Assert.NotNull(PowerStatus.Read());
}

public sealed class ImportantFirstTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-important");
    public void Dispose() => TempTree.Remove(_dir.FullName);

    [Fact]
    public void A_failing_disk_has_documents_desktop_and_pictures_copied_before_the_rest()
    {
        var old = Path.Combine(_dir.FullName, "bob");
        foreach (var rel in new[] { @"AppData\Roaming\app.ini", @"Music\song.mp3", @"Pictures\p.jpg", @"Desktop\d.txt", @"Documents\a.txt", @"Contacts\c.vcf" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(old, rel))!);
            File.WriteAllText(Path.Combine(old, rel), rel);
        }
        var order = new List<string>();
        var source = new RecordingSource(order);
        new BackupRun(new BackupRunOptions
        {
            BackupFolder = Path.Combine(_dir.FullName, "backup"),
            Roots = [new BackupRoot(old, @"users\bob", RootKind.Profile)],
            Source = source,
            Tuning = CopyTuning.Serial,
            ImportantFirst = true,
            Metadata = null,
            Verify = VerifyMode.None,
        }).Run();

        Assert.Equal(["a.txt", "d.txt", "p.jpg"], order.Take(3).Select(Path.GetFileName));
    }

    sealed class RecordingSource(List<string> order) : ISourceReader
    {
        public Stream OpenRead(string path)
        {
            lock (order) order.Add(path);
            return SourceFiles.OpenReadNoRecall(path);
        }
    }
}
