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
}
