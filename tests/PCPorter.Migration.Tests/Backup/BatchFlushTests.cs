using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>
/// Backup speed F1 (docs/plans/2026-11-30-backup-speed.md): instead of forcing every file onto the drive one by one,
/// the run forces the whole drive once before each commit of backup.db, so a row is committed only after the files it
/// describes are on the drive. Without a drive-wide flush (no admin rights, a network folder) each file is flushed as before.
/// </summary>
public sealed class BatchFlushTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-batchflush");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public BatchFlushTests()
    {
        for (int i = 0; i < 40; i++)
        {
            var p = Path.Combine(Old, "Documents", $"doc{i:D2}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, $"document number {i}");
        }
    }

    public void Dispose() => TempTree.Remove(_dir.FullName);

    static readonly FileTimes Times = new(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    static BackupEntry Entry(string name) => new(MigrationIds.Files, name, @"C:\old\" + name, EntryKind.File, 1, Times, FileAttributes.Archive);

    BackupRunOptions Options(IFileWriter writer, Func<string, IVolumeFlusher?> flusher) => new()
    {
        BackupFolder = Backup,
        Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
        Source = new NoRecallSource(),
        Writer = writer,
        Flusher = flusher,
        Metadata = null,
        RetryWait = (_, _) => { },
    };

    int Rows(EntryStatus status)
    {
        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        return store.Entries(status: status).Count(e => e.Kind == EntryKind.File);
    }

    [Fact]
    public void The_drive_is_flushed_before_each_commit_and_a_failed_flush_commits_nothing()
    {
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        store.UpsertPlanned([Entry("a.bin"), Entry("b.bin")]);
        var (a, b) = (store.Entries()[0], store.Entries()[1]);
        int flushes = 0;
        store.BeforeCommit = () => flushes++;

        store.MarkCopied(a.Id, "00", 1, Times);
        store.Flush();
        Assert.Equal(1, flushes);
        Assert.Equal(EntryStatus.Copied, store.Entries()[0].Status);

        store.Flush();                                                       // nothing waiting: no flush
        Assert.Equal(1, flushes);

        store.BeforeCommit = () => throw new IOException("The device is not connected.");
        store.MarkCopied(b.Id, "00", 1, Times);
        Assert.ThrowsAny<IOException>(() => store.Flush());
        Assert.Equal(EntryStatus.Planned, store.Entries()[1].Status);         // rolled back: copied again next time
    }

    [Fact]
    public void With_a_drive_wide_flush_no_file_is_flushed_on_its_own()
    {
        var writer = new CountingWriter();
        var flusher = new FakeFlusher();
        var r = new BackupRun(Options(writer, _ => flusher)).Run();

        Assert.Null(r.Pause);
        Assert.Equal(40, r.Copied);
        Assert.Equal(0, writer.Flushes);
        Assert.True(flusher.Calls >= 1);
        Assert.Equal(40, Rows(EntryStatus.Copied));
    }

    [Fact]
    public void Without_a_drive_wide_flush_every_file_is_flushed_as_before()
    {
        var writer = new CountingWriter();
        var r = new BackupRun(Options(writer, _ => null)).Run();

        Assert.Null(r.Pause);
        Assert.Equal(40, writer.Flushes);
        Assert.Equal(40, Rows(EntryStatus.Copied));
    }

    [Fact]
    public void A_drive_flush_that_fails_pauses_the_run_and_commits_no_copy_then_the_next_run_copies_all()
    {
        var gone = new FakeFlusher { Fails = true };
        var r = new BackupRun(Options(new CountingWriter(), _ => gone)).Run();
        Assert.Equal(PauseKind.TargetGone, r.Pause?.Kind);
        Assert.Equal(0, Rows(EntryStatus.Copied));

        var again = new BackupRun(Options(new CountingWriter(), _ => new FakeFlusher())).Run();
        Assert.Null(again.Pause);
        Assert.Equal(40, Rows(EntryStatus.Copied));
        for (int i = 0; i < 40; i++)
            Assert.Equal($"document number {i}", File.ReadAllText(Path.Combine(Backup, MigrationIds.Files, "users", "bob", "Documents", $"doc{i:D2}.txt")));
    }

    [Theory]
    [InlineData(@"\\server\share\backup")]
    [InlineData(@"\\?\Volume{12345678-0000-0000-0000-000000000000}\backup")]
    public void A_folder_without_a_drive_letter_has_no_drive_wide_flush(string folder) => Assert.Null(VolumeFlusher.TryFor(folder));

    sealed class FakeFlusher : IVolumeFlusher
    {
        public bool Fails { get; init; }
        public int Calls { get; private set; }
        public void Flush()
        {
            Calls++;
            if (Fails) throw new IOException("The device is not connected.", unchecked((int)0x8007048F));
        }
    }

    /// <summary>The real writer, counting the files flushed one by one.</summary>
    sealed class CountingWriter : IFileWriter
    {
        readonly FileSystemWriter _real = new();
        int _flushes;
        public int Flushes => Volatile.Read(ref _flushes);
        public Stream? CreateNew(string finalPath) => _real.CreateNew(finalPath);
        public Stream CreatePartial(string partialPath) => _real.CreatePartial(partialPath);
        public void FlushToDisk(Stream stream) { Interlocked.Increment(ref _flushes); _real.FlushToDisk(stream); }
        public void Replace(string partialPath, string finalPath) => _real.Replace(partialPath, finalPath);
        public void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes) => _real.SetTimesAndAttributes(stream, times, attributes);
        public void Delete(string path) => _real.Delete(path);
    }
}
