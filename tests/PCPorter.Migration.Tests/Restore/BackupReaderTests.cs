using Microsoft.Data.Sqlite;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.2: the three ways a restore reads the old PC (a backup folder, the old drive itself, a disk image of it) give
/// the same plan on the fixture drive, and a backup.db that is not ours cannot lead the reader astray.
/// </summary>
public sealed class BackupReaderTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-reader");
    string Backup => Path.Combine(_dir.FullName, "backup");
    string Staging => Path.Combine(_dir.FullName, "staging");

    public BackupReaderTests() => _drive.AddBackupEdgeCases();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    void BackUp()
    {
        using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var input = new PreflightInput
        {
            BackupFolder = Backup,
            EstimateBytes = 1 << 20,
            Kind = SourceKind.OldDrive,
            OldDriveRoot = _drive.Root,
            Location = CaseLocation.Check(Backup, scannedRoot: _drive.Root),
            Power = new PowerStatus(false, null, null),
        };
        var result = BackupJob.Run(source, input, [new FilesItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick });
        Assert.True(result.Complete, string.Join("; ", result.Items.Select(i => i.Error)));
    }

    OldDriveReader Direct() =>
        OldDriveReader.Open(BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"), Staging, [new FilesItem()]);

    /// <summary>Every file row with what a restore does with it: restore it, or why not.</summary>
    static List<string> Plan(IBackupReader r) => r.Entries().Where(e => e.Kind == EntryKind.File)
        .Select(e => $"{e.ItemId} {e.RelPath} {e.Size} " + (e.Status == EntryStatus.Copied ? "restore"
            : e.Error?.StartsWith(Copier.QuarantinePrefix, StringComparison.Ordinal) == true ? "quarantine" : e.Status.ToString()))
        .Order(StringComparer.Ordinal).ToList();

    static List<string> QuarantineList(IBackupReader r) => r.Quarantine().Select(q => $"{q.SourcePath} {q.OriginalPath} {q.Reason} {q.Sha256} {q.Size}").ToList();

    static byte[] Bytes(Stream s)
    {
        using (s)
        {
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    [Fact]
    public void A_backup_folder_the_old_drive_and_an_image_of_it_give_the_same_plan()
    {
        var before = _drive.Fingerprint();
        BackUp();
        using var folder = new FolderBackupReader(Backup);
        var plan = Plan(folder);
        Assert.Contains(plan, l => l.EndsWith(@"users\bob\Downloads\guide.pdf 8 restore", StringComparison.Ordinal));
        Assert.Contains(plan, l => l.StartsWith(@"files users\bob\Pictures\holiday.jpg 6 quarantine", StringComparison.Ordinal));
        Assert.Contains(plan, l => l.StartsWith(@"secrets users\bob\.ssh\id_ed25519 ", StringComparison.Ordinal) && l.EndsWith(" restore", StringComparison.Ordinal));
        Assert.Contains(plan, l => l.StartsWith(@"files users\bob\Documents\cloud-only.docx ", StringComparison.Ordinal) && l.EndsWith(" Skipped", StringComparison.Ordinal));

        using (var direct = Direct())
        {
            Assert.Equal(BackupReaderKind.OldDrive, direct.Kind);
            Assert.Empty(direct.Notes);
            Assert.Equal(plan, Plan(direct));
            Assert.Equal(QuarantineList(folder), QuarantineList(direct));
            Assert.All(direct.Quarantine(), q => Assert.StartsWith(@"C:\Users\", q.OriginalPath, StringComparison.Ordinal));   // the old PC's path, not the drive's
            Assert.Equal(folder.Payload(MigrationIds.Files, FilesItem.PayloadKey), direct.Payload(MigrationIds.Files, FilesItem.PayloadKey));
            Assert.Equal(folder.Users(), direct.Users());

            // The same bytes come out of both.
            var rows = direct.Entries(status: EntryStatus.Copied).Where(e => e.Kind == EntryKind.File && e.Size < 1 << 20).ToList();
            Assert.True(rows.Count > 10);
            var inFolder = folder.Entries(status: EntryStatus.Copied).ToDictionary(e => (e.ItemId, e.RelPath));
            foreach (var row in rows) Assert.Equal(Bytes(folder.OpenEntry(inFolder[(row.ItemId, row.RelPath)])), Bytes(direct.OpenEntry(row)));
        }
        Assert.False(Directory.Exists(Staging));                                   // the staging folder went with the reader

        var imageFile = Path.Combine(_dir.FullName, "old-pc.vhdx");
        File.WriteAllBytes(imageFile, [0]);
        var mounter = new DriveAsImage(_drive.Root);
        using (var image = OldDriveReader.Open(BackupSource.Image(imageFile, mounter, BackupSelection.Default, root => new OfflineSource(root, @"Z:\")), Staging, [new FilesItem()]))
        {
            Assert.Equal(BackupReaderKind.Image, image.Kind);
            Assert.Equal(plan, Plan(image));
            Assert.Equal(QuarantineList(folder), QuarantineList(image));
            Assert.False(mounter.Unmounted);
        }
        Assert.True(mounter.Unmounted);
        Assert.Equal(before, _drive.Fingerprint());                                // the old drive was only read
    }

    sealed class DriveAsImage(string root) : IDiskImageMounter
    {
        public bool Unmounted;
        public IMountedImage MountReadOnly(string imagePath) => new Mounted(root, this);
        sealed class Mounted(string root, DriveAsImage owner) : IMountedImage
        {
            public IReadOnlyList<string> VolumeRoots => [root];
            public void Dispose() => owner.Unmounted = true;
        }
    }

    [Fact]
    public void Each_reader_says_where_the_pre_scan_sees_a_file_and_which_quarantined_files_it_holds()
    {
        BackUp();
        using (var folder = new FolderBackupReader(Backup))
        {
            var row = folder.Entries(MigrationIds.Files, EntryStatus.Copied).Single(e => e.RelPath == @"users\bob\Documents\aux.txt");
            Assert.Equal(Path.Combine(Backup, MigrationIds.Files, @"users\bob\Documents\_aux.txt"), folder.ScanPathOf(row));   // the stored name
            Assert.All(folder.Quarantine(), q => Assert.Null(folder.QuarantinedFile(q)));                                 // listed, not copied
        }
        using var direct = Direct();
        var guide = direct.Entries(MigrationIds.Files, EntryStatus.Copied).Single(e => e.RelPath == @"users\bob\Downloads\guide.pdf");
        Assert.Equal(guide.SourcePath, direct.ScanPathOf(guide));
        var setup = direct.Quarantine().Single(q => q.SourcePath.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(setup.SourcePath, direct.QuarantinedFile(setup));
        Assert.Null(direct.QuarantinedFile(setup with { SourcePath = Path.Combine(_dir.FullName, "elsewhere.exe") }));   // outside the drive
        using (var s = direct.OpenQuarantined(setup))
            Assert.Equal(setup.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s)));
        Assert.Throws<UnauthorizedAccessException>(() => direct.OpenQuarantined(setup with { SourcePath = Path.Combine(_dir.FullName, "elsewhere.exe") }));
        using (var folder = new FolderBackupReader(Backup))
            Assert.All(folder.Quarantine(), q => Assert.Throws<UnauthorizedAccessException>(() => folder.OpenQuarantined(q)));   // not opted in: not held
    }

    [Fact]
    public void A_direct_restore_re_checks_the_content_of_a_file_when_it_is_read()
    {
        using var direct = Direct();
        var row = direct.Entries(MigrationIds.Files, EntryStatus.Copied).Single(e => e.RelPath == @"users\bob\Downloads\guide.pdf");
        File.WriteAllBytes(@"\\?\" + _drive.At(@"C:\Users\bob\Downloads\guide.pdf"), [0x4D, 0x5A, 1, 2]);     // became a program since
        Assert.Throws<UnauthorizedAccessException>(() => direct.OpenEntry(row));
        var skipped = direct.Entries(MigrationIds.Files, EntryStatus.Skipped).First();
        Assert.Throws<InvalidOperationException>(() => direct.OpenEntry(skipped));
    }

    [Fact]
    public void Reading_a_backup_changes_nothing_in_its_folder_not_even_a_journal_left_beside_backup_db()
    {
        BackUp();
        var journal = BackupLayout.Db(Backup) + "-journal";
        File.WriteAllBytes(journal, [1, 2, 3, 4]);
        var before = Listing(Backup);
        using (var r = new FolderBackupReader(Backup))
        {
            Assert.Equal("oldDrive".ToLowerInvariant(), r.Meta("source_kind"));
            Assert.NotEmpty(r.Users());
            foreach (var e in r.Entries(status: EntryStatus.Copied).Where(e => e.Kind == EntryKind.File && e.Size < 1 << 20)) Bytes(r.OpenEntry(e));
            Assert.Equal(Backup, r.ScanRoot);
        }
        Assert.Equal(before, Listing(Backup));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(journal));
    }

    static List<string> Listing(string folder) => Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .Select(p => new FileInfo(p)).Select(f => $"{f.FullName} {(f.Attributes.HasFlag(FileAttributes.Directory) ? -1 : f.Length)} {f.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void A_tampered_backup_db_is_refused()
    {
        BackUp();
        Sql("ALTER TABLE entries RENAME TO e2; CREATE VIEW entries AS SELECT * FROM e2;");
        Assert.Throws<InvalidDataException>(() => new FolderBackupReader(Backup));
    }

    [Fact]
    public void A_folder_without_a_backup_is_refused() =>
        Assert.Throws<FileNotFoundException>(() => new FolderBackupReader(_dir.FullName));

    [Theory]
    [InlineData(@"..\..\outside.txt")]
    [InlineData(@"users\bob\..\..\..\outside.txt")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\server\share\x.txt")]
    public void A_row_pointing_outside_the_backup_is_not_read(string storedPath)
    {
        BackUp();
        File.WriteAllText(Path.Combine(_dir.FullName, "outside.txt"), "not part of the backup");
        Sql($"UPDATE entries SET stored_path = '{storedPath}' WHERE rel_path = 'users\\bob\\Downloads\\guide.pdf'");
        using var r = new FolderBackupReader(Backup);
        var row = r.Entries(MigrationIds.Files, EntryStatus.Copied).Single(e => e.RelPath == @"users\bob\Downloads\guide.pdf");
        Assert.Throws<UnauthorizedAccessException>(() => r.OpenEntry(row));
        Assert.Throws<UnauthorizedAccessException>(() => r.OpenStored(storedPath));
    }

    [Fact]
    public void A_junction_inside_the_backup_is_not_followed()
    {
        BackUp();
        var outside = Directory.CreateDirectory(Path.Combine(_dir.FullName, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "guide.pdf"), "%PDF-1.7");
        var documents = Path.Combine(Backup, MigrationIds.Files, "users", "bob", "Downloads");
        TempTree.Remove(documents);
        Assert.True(TempTree.Cmd("mklink", "/J", documents, outside));
        using var r = new FolderBackupReader(Backup);
        var row = r.Entries(MigrationIds.Files, EntryStatus.Copied).Single(e => e.RelPath == @"users\bob\Downloads\guide.pdf");
        Assert.Throws<UnauthorizedAccessException>(() => r.OpenEntry(row));
    }

    void Sql(string sql)
    {
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = BackupLayout.Db(Backup), Pooling = false }.ToString()))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }
}
