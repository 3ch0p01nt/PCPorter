using System.Diagnostics;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class ParallelCopierTests : IDisposable
{
    static readonly FileTimes T = new(new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-parallel");
    readonly List<TimeSpan> _waits = [];

    public void Dispose() => TempTree.Remove(_dir.FullName);

    /// <summary>Small and large files (a tuning with a 64 KB large-file limit), plus a locked one and a placeholder.</summary>
    static MemorySource Source(int files)
    {
        var s = new MemorySource();
        for (int i = 0; i < files; i++) s[$@"C:\old\f{i:D3}.bin"] = MemorySource.Bytes(i % 7 == 0 ? 200_000 + i : 1000 + i * 37, i);
        return s;
    }

    static readonly CopyTuning Small = CopyTuning.Default with { LargeFileBytes = 64 * 1024, LargeBufferBytes = 16 * 1024 };

    (BackupStore Store, List<CopyJob> Jobs) Plan(string name, MemorySource source)
    {
        var store = BackupStore.Open(Path.Combine(_dir.FullName, name + ".db"));
        store.UpsertPlanned(source.Paths.Select(p => new BackupEntry(MigrationIds.Files, Path.GetFileName(p), p, EntryKind.File,
            source[p].Length, T, p.EndsWith("f006.bin") ? FileAttributes.Offline : FileAttributes.Archive)));
        var jobs = store.Entries().Select(e => new CopyJob(e, Path.Combine(_dir.FullName, name, e.RelPath))).ToList();
        return (store, jobs);
    }

    CopyPassResult Run(string name, MemorySource source, CopyTuning tuning, out BackupStore store, IFileWriter? writer = null, Func<bool>? pause = null,
        CancellationToken ct = default)
    {
        (store, var jobs) = Plan(name, source);
        return new ParallelCopier(source, writer ?? new FileSystemWriter(), tuning, (t, _) => { lock (_waits) _waits.Add(t); }).Run(store, jobs, ct, pause);
    }

    [Fact]
    public void Parallel_copy_gives_the_same_backup_and_rows_as_a_serial_copy()
    {
        var source = Source(60);
        source.Faults[@"C:\old\f010.bin"] = FailingWriter.Win32(32);       // locked for good: a failed row both ways
        var serial = Run("serial", source, CopyTuning.Serial, out var serialStore);
        var parallel = Run("parallel", source, Small, out var parallelStore);
        using (serialStore) using (parallelStore)
        {
            Assert.Equal((58, 1, 1), (serial.Copied, serial.Skipped, serial.Failed));
            Assert.Equal((serial.Copied, serial.Skipped, serial.Failed, serial.Bytes), (parallel.Copied, parallel.Skipped, parallel.Failed, parallel.Bytes));
            Assert.Null(parallel.Pause);
            static string Rows(BackupStore s) => string.Join('\n', s.Entries().Select(e => $"{e.RelPath} {e.Status} {e.HashXx3} {e.Size} {e.Error}"));
            Assert.Equal(Rows(serialStore), Rows(parallelStore));
            Assert.Equal(Files("serial"), Files("parallel"));
            Assert.Equal(serialStore.Entries(status: EntryStatus.Copied).Count, Directory.GetFiles(Path.Combine(_dir.FullName, "parallel")).Length);
            Assert.DoesNotContain(source.Opened, p => p.EndsWith("f006.bin"));                   // the placeholder is never opened
        }
    }

    Dictionary<string, string> Files(string name) => Directory.GetFiles(Path.Combine(_dir.FullName, name))
        .ToDictionary(f => Path.GetFileName(f), f => FileHasher.HashFile(f) + " " + File.GetLastWriteTimeUtc(f).Ticks);

    [Fact]
    public void Readers_overlap_slow_opens_and_one_reader_never_does()
    {
        // Not a timing: how many opens are in flight at once (each open takes 25 ms, like a slow disk).
        int Peak(CopyTuning tuning, string name)
        {
            var source = new MemorySource { OpenDelay = TimeSpan.FromMilliseconds(25) };
            for (int i = 0; i < 40; i++) source[$@"C:\old\s{i:D2}.txt"] = MemorySource.Bytes(500, i);
            Run(name, source, tuning, out var store).Copied.ToString();
            store.Dispose();
            return source.PeakOpens;
        }
        Assert.Equal(1, Peak(CopyTuning.Default with { Readers = 1, SmallWriters = 1 }, "one"));
        Assert.InRange(Peak(CopyTuning.Default, "four"), 2, 4);
    }

    [Fact]
    [Trait("Category", "Live")]
    public void Several_readers_are_faster_than_one_when_opening_is_slow()
    {
        // Relative, not absolute: each open takes 25 ms (a slow disk). Four readers overlap the waits; one cannot.
        var source = new MemorySource { OpenDelay = TimeSpan.FromMilliseconds(25) };
        for (int i = 0; i < 40; i++) source[$@"C:\old\s{i:D2}.txt"] = MemorySource.Bytes(500, i);
        var sw = Stopwatch.StartNew();
        Run("one", source, CopyTuning.Default with { Readers = 1, SmallWriters = 1 }, out var a).Copied.ToString();
        var one = sw.Elapsed;
        sw.Restart();
        Run("four", source, CopyTuning.Default, out var b);
        var four = sw.Elapsed;
        a.Dispose(); b.Dispose();
        Assert.True(one > TimeSpan.FromMilliseconds(40 * 25), $"one reader: {one}");
        Assert.True(four.TotalMilliseconds < one.TotalMilliseconds * 0.6, $"four readers {four} vs one {one}");
    }

    [Fact]
    public void An_unplugged_drive_stops_the_pass_and_leaves_the_rest_planned()
    {
        var source = Source(50);
        var writer = new FailingWriter { FailCreate = (n, _) => n >= 10 ? 1167 : null };     // ERROR_DEVICE_NOT_CONNECTED from the 10th file on
        var r = Run("gone", source, Small, out var store, writer);
        using (store)
        {
            Assert.Equal(PauseKind.TargetGone, r.Pause?.Kind);
            Assert.False(r.Cancelled);
            Assert.True(r.Copied < 15, $"copied {r.Copied}");
            Assert.Equal(r.Copied, store.Entries(status: EntryStatus.Copied).Count);
            Assert.Empty(store.Entries(status: EntryStatus.Failed));
            Assert.True(store.Entries(status: EntryStatus.Planned).Count >= 50 - 15);
            Assert.Empty(Directory.GetFiles(Path.Combine(_dir.FullName, "gone"), "*.partial"));
        }
    }

    [Fact]
    public void A_full_drive_pauses_with_its_own_reason()
    {
        var writer = new FailingWriter { FailCreate = (n, _) => n == 3 ? 112 : null };
        var r = Run("full", Source(20), Small, out var store, writer);
        store.Dispose();
        Assert.Equal(PauseKind.DiskFull, r.Pause?.Kind);
    }

    [Fact]
    public void A_pause_request_stops_after_the_files_in_hand()
    {
        int asked = 0;
        var r = Run("paused", Source(60), Small, out var store, pause: () => Interlocked.Increment(ref asked) > 8);
        using (store)
        {
            Assert.Equal(PauseKind.Owner, r.Pause?.Kind);
            Assert.True(r.Copied < 60);
            Assert.Equal(60 - r.Copied - r.Skipped - r.Failed, store.Entries(status: EntryStatus.Planned).Count);
        }
    }

    [Fact]
    public async Task A_pause_while_the_readers_wait_on_a_full_queue_still_ends_the_pass()
    {
        var source = new MemorySource();
        for (int i = 0; i < 400; i++) source[$@"C:\old\q{i:D3}.txt"] = MemorySource.Bytes(100, i);
        var writer = new FailingWriter { FailCreate = (n, _) => { if (n == 1) Thread.Sleep(300); return n == 2 ? 112 : null; } };   // readers fill the queue meanwhile
        var task = Task.Run(() => { var r = Run("queue", source, Small with { ChannelItems = 4 }, out var s, writer); s.Dispose(); return r; });
        var result = await task.WaitAsync(TimeSpan.FromSeconds(20));       // TimeoutException: the pass did not end
        Assert.Equal(PauseKind.DiskFull, result.Pause?.Kind);
    }

    [Fact]
    public void Cancelling_stops_every_thread_without_partial_files()
    {
        using var cts = new CancellationTokenSource();
        var writer = new FailingWriter { FailCreate = (n, _) => { if (n == 5) cts.Cancel(); return null; } };
        var r = Run("cancel", Source(60), Small, out var store, writer, ct: cts.Token);
        store.Dispose();
        Assert.True(r.Cancelled);
        Assert.Null(r.Pause);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir.FullName, "cancel"), "*.partial"));
    }

    [Fact]
    public void The_queue_never_holds_more_than_its_byte_budget()
    {
        Assert.Equal(32, CopyTuning.Default.QueueLength);                                     // 256 MB / 8 MB
        Assert.Equal(64, (CopyTuning.Default with { LargeFileBytes = 1 << 20 }).QueueLength);  // the item limit
        Assert.Equal(2, CopyTuning.ForSource(rotational: true).Readers);
    }
}
