using PCPorter.Collectors.Sources;
using PCPorter.Core;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class BackupSourceTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-source");
    public void Dispose() => TempTree.Remove(_dir.FullName);

    string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir.FullName, name)).FullName;

    sealed class Probe(string fileSystem) : IVolumeProbe
    {
        public VolumeFacts? Read(string path) => new(Path.GetPathRoot(path)!, fileSystem, 4096, 1L << 40, 2L << 40, 1, false);
    }

    sealed class FakeSnapshots(Func<string, string> map, bool fail = false) : ISnapshotProvider
    {
        public List<string> Created { get; } = [];
        public int Deleted;
        public ISnapshot Create(string volumeRoot)
        {
            if (fail) throw new UnauthorizedAccessException("Snapshots need administrator rights.");
            Created.Add(volumeRoot);
            return new Snap(this, map);
        }
        sealed class Snap(FakeSnapshots owner, Func<string, string> map) : ISnapshot
        {
            public string DeviceRoot => @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy99";
            public string Map(string livePath) => map(livePath);
            public void Dispose() => owner.Deleted++;
        }
    }

    [Fact]
    public void Ntfs_volumes_are_read_through_one_snapshot_each_deleted_afterwards()
    {
        var live = Folder("bob");
        var other = Folder("alice");
        var snap = Folder("snapshot");
        Folder(@"snapshot\bob");
        Folder(@"snapshot\alice");
        var snapshots = new FakeSnapshots(p => Path.Combine(snap, Path.GetFileName(p)));

        using (var source = BackupSource.Live([new(live, @"users\bob", RootKind.Profile), new(other, @"users\alice", RootKind.Profile)], new Probe("NTFS"), snapshots))
        {
            Assert.Single(snapshots.Created);                                       // both folders are on one volume
            Assert.Equal([Path.Combine(snap, "bob"), Path.Combine(snap, "alice")], source.Roots.Select(r => r.ReadPath));
            Assert.Empty(source.Notes);
            Assert.Equal(SourceKind.Live, source.Kind);
        }
        Assert.Equal(1, snapshots.Deleted);
    }

    [Fact]
    public void Exfat_volumes_are_read_live_with_a_note_about_locked_files()
    {
        var live = Folder("data");
        var snapshots = new FakeSnapshots(p => throw new InvalidOperationException("no snapshot expected"));
        using var source = BackupSource.Live([new(live, @"drives\D", RootKind.Drive)], new Probe("exFAT"), snapshots);
        Assert.Empty(snapshots.Created);
        Assert.Equal(live, source.Roots.Single().ReadPath);
        Assert.Contains("listed as failed", Assert.Single(source.Notes));
    }

    [Fact]
    public void A_snapshot_that_cannot_be_made_falls_back_to_live_reading_with_a_note()
    {
        var live = Folder("bob");
        using var source = BackupSource.Live([new(live, @"users\bob", RootKind.Profile)], new Probe("NTFS"), new FakeSnapshots(p => p, fail: true));
        Assert.Equal(live, source.Roots.Single().ReadPath);
        Assert.Contains("No snapshot", Assert.Single(source.Notes));
    }

    [Fact]
    public void A_locked_file_on_a_live_drive_without_a_snapshot_is_a_failed_row_and_the_rest_is_copied()
    {
        var live = Folder("data");
        File.WriteAllText(Path.Combine(live, "open.db"), "in use");
        File.WriteAllText(Path.Combine(live, "free.txt"), "free");
        using var source = BackupSource.Live([new(live, @"drives\D", RootKind.Drive)], new Probe("exFAT"), new FakeSnapshots(p => p));
        using var locked = new FileStream(Path.Combine(live, "open.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var backup = Path.Combine(_dir.FullName, "backup");
        var r = new BackupRun(new BackupRunOptions { BackupFolder = backup, Roots = source.Roots, Source = source.Reader, RetryWait = (_, _) => { } }).Run();

        Assert.Equal((1, 1), (r.Copied, r.Failed));
        using var store = BackupStore.Open(BackupLayout.Db(backup));
        var row = store.Entries().Single(e => e.RelPath.EndsWith("open.db"));
        Assert.Equal(EntryStatus.Failed, row.Status);
        Assert.Contains("kept the file open", row.Error);
    }

    [Fact]
    public void An_old_drive_is_backed_up_and_left_exactly_as_it_was()
    {
        using var drive = OldPcDrive.Create();
        var before = drive.Fingerprint();
        var backup = Path.Combine(_dir.FullName, "backup");

        using (var source = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
        using (source.Confine())
        {
            Assert.Equal(SourceKind.OldDrive, source.Kind);
            Assert.Equal([@"users\bob", @"users\Public"], source.Roots.Select(r => r.RelPrefix));
            Assert.Equal(Path.Combine(drive.Root, "Users", "bob"), source.Roots[0].ReadPath);
            var r = new BackupRun(new BackupRunOptions { BackupFolder = backup, Roots = source.Roots, Source = source.Reader, RetryWait = (_, _) => { } }).Run();
            Assert.Null(r.Pause);
            Assert.True(r.Copied >= 3, $"copied {r.Copied}");        // most of the base fixture is programs: quarantined
            Assert.Equal(0, r.Failed);
        }

        Assert.Equal(before, drive.Fingerprint());
        Assert.False(File.Exists(Path.Combine(backup, MigrationIds.Files, "users", "Public", "a.bat")));          // a script: quarantined
        using var store = BackupStore.Open(BackupLayout.Db(backup));
        Assert.Contains(store.Quarantine(), q => q.SourcePath.EndsWith(@"Public\a.bat") && q.Reason == "extension");
        Assert.True(File.Exists(Path.Combine(backup, MigrationIds.Files, "users", "bob", "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "PortaTool.lnk")));
        Assert.False(File.Exists(Path.Combine(backup, MigrationIds.Files, "users", "bob", "NTUSER.DAT")));
    }

    [Fact]
    public void The_running_windows_is_refused_as_an_old_drive() =>
        Assert.Throws<SourceRejectedException>(() => BackupSource.OldDrive(Path.GetPathRoot(Environment.SystemDirectory)!, BackupSelection.Default));

    [Fact]
    public void An_image_is_mounted_read_only_the_windows_volume_is_used_and_it_is_detached_afterwards()
    {
        using var drive = OldPcDrive.Create();
        var image = Path.Combine(_dir.FullName, "old.vhdx");
        File.WriteAllBytes(image, [0]);
        var empty = Folder("efi");
        var mounter = new FakeMounter([empty, drive.Root]);

        using (var source = BackupSource.Image(image, mounter, BackupSelection.Default, root => new OfflineSource(root, runningWindowsDrive: @"Z:\")))
        {
            Assert.Equal(SourceKind.Image, source.Kind);
            Assert.Equal([image], mounter.Mounted);
            Assert.StartsWith(drive.Root, source.Roots[0].ReadPath);
            Assert.False(mounter.Detached);
        }
        Assert.True(mounter.Detached);
    }

    [Fact]
    public void An_image_without_windows_is_refused_and_detached()
    {
        var image = Path.Combine(_dir.FullName, "data.vhd");
        File.WriteAllBytes(image, [0]);
        var mounter = new FakeMounter([Folder("just-data")]);
        Assert.Throws<SourceRejectedException>(() => BackupSource.Image(image, mounter, BackupSelection.Default, root => new OfflineSource(root, runningWindowsDrive: @"Z:\")));
        Assert.True(mounter.Detached);
    }

    [Fact]
    public void A_windows_backup_image_folder_gives_its_newest_backup_largest_disk_first()
    {
        var pc = Folder(@"E\WindowsImageBackup\OLDPC");
        var older = Folder(@"E\WindowsImageBackup\OLDPC\Backup 2024-01-01 100000");
        var newer = Folder(@"E\WindowsImageBackup\OLDPC\Backup 2025-06-01 100000");
        File.WriteAllBytes(Path.Combine(older, "a.vhdx"), new byte[10]);
        File.WriteAllBytes(Path.Combine(newer, "{efi}.vhdx"), new byte[10]);
        File.WriteAllBytes(Path.Combine(newer, "{windows}.vhdx"), new byte[1000]);
        File.WriteAllText(Path.Combine(newer, "BackupSpecs.xml"), "<x/>");
        Directory.SetLastWriteTimeUtc(older, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.SetLastWriteTimeUtc(newer, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var expected = new[] { Path.Combine(newer, "{windows}.vhdx"), Path.Combine(newer, "{efi}.vhdx") };
        Assert.Equal(expected, WindowsBackupImage.Find(Path.Combine(_dir.FullName, "E")));        // the drive holding it
        Assert.Equal(expected, WindowsBackupImage.Find(Path.Combine(_dir.FullName, @"E\WindowsImageBackup")));
        Assert.Equal(expected, WindowsBackupImage.Find(pc));
        Assert.Empty(WindowsBackupImage.Find(Folder("nothing")));
    }

    sealed class FakeMounter(IReadOnlyList<string> volumes) : IDiskImageMounter
    {
        public List<string> Mounted { get; } = [];
        public bool Detached { get; private set; }
        public IMountedImage MountReadOnly(string imagePath)
        {
            Mounted.Add(imagePath);
            return new Image(this, volumes);
        }
        sealed class Image(FakeMounter owner, IReadOnlyList<string> volumes) : IMountedImage
        {
            public IReadOnlyList<string> VolumeRoots => volumes;
            public void Dispose() => owner.Detached = true;
        }
    }
}
