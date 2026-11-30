using PCPorter.Collectors.Sources;
using PCPorter.Core.IO;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>
/// Plan section 13 "Fixture": the fake old drive with every backup edge case, backed up from the drive (dead-PC mode) to
/// a temp NTFS folder by the real enumerator, copier, sidecars, quarantine and verify. The drive must not change.
/// </summary>
public sealed class FixtureBackupTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-fixture-backup");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public FixtureBackupTests() => _drive.AddBackupEdgeCases();

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    string InFiles(string rel) => LongPath.Prefix(Path.Combine(Backup, MigrationIds.Files, "users", "bob", rel));
    string InSecrets(string rel) => LongPath.Prefix(Path.Combine(Backup, MigrationIds.Secrets, "users", "bob", rel));

    [Fact]
    public void The_fixture_drive_is_backed_up_with_every_edge_case_and_left_unchanged()
    {
        var before = _drive.Fingerprint();
        var reads = new System.Collections.Concurrent.ConcurrentBag<string>();
        BackupRunResult r;
        using (var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
        using (source.Confine())
        using (SourceFiles.Observe((kind, path) => { if (kind == "read") reads.Add(path); }))
            r = new BackupRun(new BackupRunOptions { BackupFolder = Backup, Roots = source.Roots, Source = source.Reader, RetryWait = (_, _) => { } }).Run();

        Assert.Null(r.Pause);
        Assert.Equal(0, r.Failed);
        Assert.True(r.Verify!.Ok, string.Join("; ", r.Verify.Problems.Select(p => p.RelPath + ": " + p.Why)));
        Assert.Equal(before, _drive.Fingerprint());

        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        var rows = store.Entries().ToDictionary(e => e.RelPath, StringComparer.Ordinal);
        BackupEntry Row(string rel) => rows[@"users\bob\" + rel];

        // Long path and unicode.
        Assert.Equal("far down", File.ReadAllText(InFiles(OldPcDrive.LongPathFile[@"C:\Users\bob\".Length..])));
        Assert.Equal("unicode", File.ReadAllText(InFiles(@"Documents\Résumé 履歴書.txt")));

        // Names the drive cannot hold: stored under a safe name, the original kept in the row.
        Assert.Equal((@"users\bob\Documents\_aux.txt", NameMap.ReservedNote), (Row(@"Documents\aux.txt").StoredPath, Row(@"Documents\aux.txt").NameNote));
        Assert.Equal("trailing dot", File.ReadAllText(InFiles(@"Documents\notes_")));
        Assert.Equal("trailing space", File.ReadAllText(InFiles(@"Documents\draft_")));

        // Mark of the Web in the sidecar.
        var guide = Row(@"Downloads\guide.pdf");
        Assert.True(guide.HasSidecar);
        using (var db = BackupStore.OpenReadOnly(BackupLayout.Db(Backup)))
            Assert.Equal(OldPcDrive.ZoneIdentifier, System.Text.Encoding.UTF8.GetString(Sidecars.Read(db.Sidecar(guide.Id)!).Streams.Single(s => s.Name == "Zone.Identifier").Data!));

        // The junction loop is recorded, not walked; the hard link is stored once.
        var loop = Row(@"Documents\Loop");
        Assert.Equal((EntryKind.Junction, EntryStatus.Skipped), (loop.Kind, loop.Status));
        Assert.EndsWith(@"Users\bob", loop.LinkTarget);
        Assert.DoesNotContain(rows.Keys, k => k.Contains(@"\Loop\"));
        var names = new[] { Row(@"Desktop\report (shortcut copy).docx"), Row(@"Documents\report.docx") };
        var stored = Assert.Single(names, e => e.Kind == EntryKind.File);
        var link = Assert.Single(names, e => e.Kind == EntryKind.HardLink);
        Assert.Equal(stored.RelPath, link.LinkTarget);
        Assert.Equal(stored.HardLinkGroup, link.HardLinkGroup);

        // The placeholder is skipped and was never opened.
        Assert.Equal(EntryStatus.Skipped, Row(@"Documents\cloud-only.docx").Status);
        Assert.DoesNotContain(reads, p => p.EndsWith("cloud-only.docx", StringComparison.OrdinalIgnoreCase));

        // The sparse file over 4 GB: whole, and still sparse on NTFS.
        var raw = Row(@"Videos\capture.raw");
        Assert.Equal((EntryStatus.Copied, OldPcDrive.SparseSize), (raw.Status, raw.Size));
        Assert.Equal(OldPcDrive.SparseSize, new FileInfo(InFiles(@"Videos\capture.raw")).Length);
        Assert.True(Win32FileTree.Instance.Allocated(InFiles(@"Videos\capture.raw")) < 16L << 20, "the copy is not sparse");

        // Quarantine: listed with the reason and hash, never in files\.
        var quarantine = store.Quarantine().ToDictionary(q => Path.GetFileName(q.SourcePath), StringComparer.OrdinalIgnoreCase);
        foreach (var (name, rel, reason) in new[]
                 {
                     ("holiday.jpg", @"Pictures\holiday.jpg", "mz-header"), ("setup.exe", @"Downloads\setup.exe", "extension"),
                     ("clean.ps1", @"Documents\tools\clean.ps1", "extension"), ("budget.xlsm", @"Documents\budget.xlsm", "macro"),
                     ("installer.iso", @"Downloads\installer.iso", "disk-image"),
                 })
        {
            Assert.Equal(reason, quarantine[name].Reason);
            Assert.Matches("^[0-9a-f]{64}$", quarantine[name].Sha256);
            Assert.StartsWith(Copier.QuarantinePrefix, Row(rel).Error);
            Assert.False(File.Exists(InFiles(rel)), rel);
        }

        // Secrets only under secrets\.
        foreach (var rel in new[] { @"Documents\Passwords.kdbx", @"Downloads\Chrome Passwords.csv", @".ssh\id_ed25519" })
        {
            Assert.Equal(MigrationIds.Secrets, Row(rel).ItemId);
            Assert.True(File.Exists(InSecrets(rel)), rel);
            Assert.False(File.Exists(InFiles(rel)), rel);
        }

        // Hard rules and what later items handle.
        Assert.Equal(EntryStatus.Skipped, Row("NTUSER.DAT").Status);
        Assert.True(File.Exists(InFiles(@"Documents\Outlook Files\bob.pst")));
        Assert.True(File.Exists(InFiles(@"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState\plum.sqlite")));
        Assert.True(File.Exists(InFiles(@"Saved Games\Contoso Quest\slot1.sav")));
        Assert.DoesNotContain(rows.Keys, k => k.Contains("Wlansvc") || k.Contains("steamapps"));     // machine folders: Phase 2 items

        if (_drive.HasCaseSensitiveFolder)
        {
            var upper = Row(@"Documents\wsl\Makefile");
            var lower = Row(@"Documents\wsl\makefile");
            Assert.Equal("upper", File.ReadAllText(LongPath.Prefix(BackupLayout.PathOf(Backup, upper))));
            Assert.Equal("lower", File.ReadAllText(LongPath.Prefix(BackupLayout.PathOf(Backup, lower))));
            Assert.Equal(NameMap.CaseNote, lower.NameNote);
        }
    }

    [Fact]
    public void The_secrets_folder_of_an_NTFS_backup_is_private_to_the_owner()
    {
        Assert.Equal("NTFS", new DriveInfo(Path.GetPathRoot(_dir.FullName)!).DriveFormat);
        using (var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
        using (source.Confine())
            new BackupRun(new BackupRunOptions { BackupFolder = Backup, Roots = source.Roots, Source = source.Reader, Verify = VerifyMode.Quick }).Run();

        var acl = new DirectoryInfo(Path.Combine(Backup, MigrationIds.Secrets)).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected, "secrets\\ inherits the backup folder's permissions");
        var allowed = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>()
            .Select(r => (System.Security.Principal.SecurityIdentifier)r.IdentityReference).ToHashSet();
        Assert.Equal(Core.Case.CaseFolder.PrivateSids().ToHashSet(), allowed);
        // The secret files inside inherit it.
        var key = new FileInfo(InSecrets(@".ssh\id_ed25519")).GetAccessControl();
        Assert.All(key.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>(),
            r => Assert.Contains((System.Security.Principal.SecurityIdentifier)r.IdentityReference, allowed));
    }

    [Fact]
    public void A_top_up_of_the_unchanged_fixture_copies_nothing()
    {
        BackupRunResult Run()
        {
            using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
            using var confine = source.Confine();
            return new BackupRun(new BackupRunOptions { BackupFolder = Backup, Roots = source.Roots, Source = source.Reader, Verify = VerifyMode.Quick }).Run();
        }
        var first = Run();
        Assert.True(first.Copied > 20);
        var second = Run();
        Assert.Equal((0, 0, 0), (second.Copied, second.Failed, second.Gone));
    }
}
