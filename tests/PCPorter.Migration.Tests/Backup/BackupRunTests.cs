using PCPorter.Core.IO;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class BackupRunTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-run");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public BackupRunTests()
    {
        for (int i = 0; i < 30; i++) Put($@"Documents\doc{i:D2}.txt", $"document {i}");
        Put(@"Pictures\2024\a.jpg", new string('p', 50_000));
        Directory.CreateDirectory(Path.Combine(Old, "Empty"));
    }

    public void Dispose() => TempTree.Remove(_dir.FullName);

    void Put(string rel, string text)
    {
        var p = Path.Combine(Old, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    BackupRunOptions Options(IFileWriter? writer = null) => new()
    {
        BackupFolder = Backup,
        Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
        Source = new NoRecallSource(),
        Writer = writer ?? new FileSystemWriter(),
        RetryWait = (_, _) => { },
    };

    string Stored(string rel) => Path.Combine(Backup, MigrationIds.Files, "users", "bob", rel);

    [Fact]
    public void A_run_copies_every_file_and_makes_the_folders_with_their_times()
    {
        var emptyTime = new DateTime(2019, 5, 5, 5, 5, 5, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(Path.Combine(Old, "Empty"), emptyTime);

        var r = new BackupRun(Options()).Run();

        Assert.Equal((31, 31, 0, 0), (r.Planned, r.Copied, r.Skipped, r.Failed));
        Assert.Null(r.Pause);
        Assert.Equal("document 7", File.ReadAllText(Stored(@"Documents\doc07.txt")));
        Assert.True(Directory.Exists(Stored("Empty")));
        Assert.Equal(emptyTime, Directory.GetLastWriteTimeUtc(Stored("Empty")));
        Assert.Equal(Directory.GetLastWriteTimeUtc(Path.Combine(Old, "Pictures", "2024")), Directory.GetLastWriteTimeUtc(Stored(@"Pictures\2024")));
        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        Assert.Empty(store.Entries(status: EntryStatus.Planned));
        Assert.All(store.Entries(), e => Assert.Equal(EntryStatus.Copied, e.Status));
    }

    [Fact]
    public void An_interrupted_run_completes_on_the_next_run_and_its_partial_files_are_removed()
    {
        using (var cts = new CancellationTokenSource())
        {
            var writer = new FailingWriter { FailCreate = (n, _) => { if (n == 12) cts.Cancel(); return null; } };
            var first = new BackupRun(Options(writer)).Run(cts.Token);
            Assert.True(first.Cancelled);
            Assert.True(first.Copied < 31);
        }
        // A crash or power loss leaves a half-written file behind.
        var stray = Stored(@"Documents\doc03.txt") + Copier.PartialSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "half");
        int copiedBefore;
        using (var store = BackupStore.Open(BackupLayout.Db(Backup))) copiedBefore = store.Entries(status: EntryStatus.Copied).Count(e => e.Kind == EntryKind.File);

        var resume = new FailingWriter();
        var second = new BackupRun(Options(resume)).Run();

        Assert.Equal(1, second.PartialsRemoved);
        Assert.False(File.Exists(stray));
        Assert.Equal(31 - copiedBefore, second.Copied);
        Assert.Equal(31 - copiedBefore, resume.Creates);                     // nothing copied twice
        Assert.Null(second.Pause);
        using var after = BackupStore.Open(BackupLayout.Db(Backup));
        Assert.Empty(after.Entries(status: EntryStatus.Planned));
        Assert.Empty(Directory.GetFiles(Path.Combine(Backup, MigrationIds.Files), "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_top_up_copies_only_what_changed_and_marks_what_is_gone()
    {
        new BackupRun(Options()).Run();
        File.AppendAllText(Path.Combine(Old, "Documents", "doc01.txt"), " edited");
        File.SetLastWriteTimeUtc(Path.Combine(Old, "Documents", "doc01.txt"), DateTime.UtcNow.AddMinutes(1));
        Put(@"Documents\new.txt", "new");
        File.Delete(Path.Combine(Old, "Documents", "doc02.txt"));

        var writer = new FailingWriter();
        var r = new BackupRun(Options(writer)).Run();

        Assert.Equal((2, 2), (r.Copied, writer.Creates));
        Assert.Equal(1, r.Gone);
        Assert.Equal("document 1 edited", File.ReadAllText(Stored(@"Documents\doc01.txt")));
        using (var store = BackupStore.Open(BackupLayout.Db(Backup)))
        {
            var gone = store.Entries().Single(e => e.RelPath.EndsWith("doc02.txt"));
            Assert.Equal((EntryStatus.Skipped, BackupRun.GoneReason), (gone.Status, gone.Error));
        }

        var third = new BackupRun(Options(writer)).Run();                     // nothing changed: nothing copied, nothing new gone
        Assert.Equal((0, 0, 2), (third.Copied, third.Gone, writer.Creates));
    }

    /// <summary>tool.exe and other.exe are signed; unsigned.exe is not.</summary>
    sealed class Signed : Collectors.ISignatureChecker
    {
        public Collectors.SignatureInfo Check(string path) => Path.GetFileName(path) == "unsigned.exe"
            ? new(Collectors.SignatureStatus.Unsigned, null, false) : new(Collectors.SignatureStatus.Valid, "Contoso Ltd", false);
    }

    [Fact]
    public void An_opted_in_signed_program_is_copied_on_the_next_run_and_the_backup_folder_holds_it()
    {
        byte[] tool = [0x4D, 0x5A, 1, 2, 3], other = [0x4D, 0x5A, 4], unsigned = [0x4D, 0x5A, 5];
        Directory.CreateDirectory(Path.Combine(Old, "Tools"));
        File.WriteAllBytes(Path.Combine(Old, "Tools", "tool.exe"), tool);
        File.WriteAllBytes(Path.Combine(Old, "Tools", "other.exe"), other);
        File.WriteAllBytes(Path.Combine(Old, "Tools", "unsigned.exe"), unsigned);
        var options = Options() with { Signatures = new Signed() };
        new BackupRun(options).Run();
        using (var store = BackupStore.Open(BackupLayout.Db(Backup)))
        {
            Assert.Equal(3, store.Quarantine().Count);
            store.SetOptIn(Path.Combine(Old, "Tools", "tool.exe"), true);
            store.SetOptIn(Path.Combine(Old, "Tools", "unsigned.exe"), true);   // the owner cannot opt an unsigned file in
        }

        var r = new BackupRun(options).Run();                                       // a top-up: nothing else changed

        Assert.Equal((0, 1), (r.Copied, r.OptedIn));
        Assert.Empty(Directory.GetFiles(Path.Combine(Backup, MigrationIds.Files, "users", "bob", "Tools")));   // never among the files
        using (var reader = new Migration.Restore.FolderBackupReader(Backup))
        {
            var rows = reader.Quarantine().ToDictionary(q => Path.GetFileName(q.SourcePath));
            var held = reader.QuarantinedFile(rows["tool.exe"]);
            Assert.NotNull(held);
            Assert.StartsWith(Path.Combine(Backup, BackupLayout.OptedInFolder), held, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(tool, File.ReadAllBytes(held));
            using (var s = reader.OpenQuarantined(rows["tool.exe"])) Assert.Equal(tool.Length, s.Length);
            Assert.Throws<UnauthorizedAccessException>(() => reader.OpenQuarantined(rows["other.exe"]));
            Assert.Null(reader.QuarantinedFile(rows["other.exe"]));                 // not opted in
            Assert.Null(reader.QuarantinedFile(rows["unsigned.exe"]));              // opted in, not signed
        }
        Assert.Equal(0, new BackupRun(options).Run().OptedIn);                      // already held: not copied again
    }

    [Fact]
    public void An_opted_in_program_that_changed_since_the_opt_in_is_not_held()
    {
        Directory.CreateDirectory(Path.Combine(Old, "Tools"));
        var exe = Path.Combine(Old, "Tools", "tool.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A, 1]);
        var options = Options() with { Signatures = new Signed() };
        new BackupRun(options).Run();
        using (var store = BackupStore.Open(BackupLayout.Db(Backup))) store.SetOptIn(exe, true);
        new BackupRun(options).Run();
        var held = Path.Combine(Backup, BackupLayout.OptedInFolder);
        var copy = Directory.GetFiles(held, "tool.exe", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(copy, [0x4D, 0x5A, 9]);                                  // tampered with on the backup drive

        using var reader = new Migration.Restore.FolderBackupReader(Backup);
        Assert.Null(reader.QuarantinedFile(reader.Quarantine().Single()));          // not the file the owner opted in
    }

    [Fact]
    public void An_opt_in_is_for_the_content_the_owner_saw_and_ends_when_the_program_changes()
    {
        Directory.CreateDirectory(Path.Combine(Old, "Tools"));
        var exe = Path.Combine(Old, "Tools", "tool.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A, 1]);
        var options = Options() with { Signatures = new Signed() };
        new BackupRun(options).Run();
        using (var store = BackupStore.Open(BackupLayout.Db(Backup))) store.SetOptIn(exe, true);
        File.WriteAllBytes(exe, [0x4D, 0x5A, 2]);
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(1));

        var r = new BackupRun(options).Run();

        Assert.Equal(0, r.OptedIn);
        using var after = BackupStore.Open(BackupLayout.Db(Backup));
        Assert.False(after.Quarantine().Single().OptedIn);
        Assert.False(Directory.Exists(Path.Combine(Backup, BackupLayout.OptedInFolder)));
    }
}
