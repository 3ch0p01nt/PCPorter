using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class EtaModelTests
{
    sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    }

    const long MB = 1 << 20;

    [Fact]
    public void A_steady_speed_gives_the_exact_time_left()
    {
        var time = new ManualTime();
        var eta = new EtaModel(time, totalBytes: 100 * MB, totalFiles: 100);
        eta.Restart();
        for (int i = 0; i < 10; i++) { time.Advance(1); eta.FileDone(MB); }        // 1 MB + 128 KB of work per second
        Assert.Equal(MB, eta.BytesPerSecond!.Value, 3);
        // 90 files left = 90 seconds at this speed.
        Assert.Equal(90, eta.Remaining!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Nothing_is_promised_before_two_seconds_of_data()
    {
        var time = new ManualTime();
        var eta = new EtaModel(time, 10 * MB, 10);
        Assert.Null(eta.Remaining);
        eta.Restart();
        time.Advance(1);
        eta.FileDone(MB);
        Assert.Null(eta.Remaining);
        Assert.Null(eta.BytesPerSecond);
        time.Advance(1.5);
        eta.FileDone(MB);
        Assert.NotNull(eta.Remaining);
    }

    [Fact]
    public void The_average_follows_a_change_of_speed_within_the_window()
    {
        var time = new ManualTime();
        var eta = new EtaModel(time, 10_000 * MB, 10_000);
        eta.Restart();
        for (int i = 0; i < 30; i++) { time.Advance(1); eta.FileDone(10 * MB); }    // fast at first (large files)
        for (int i = 0; i < 30; i++) { time.Advance(1); eta.FileDone(MB); }         // then 1 MB/s
        Assert.InRange(eta.BytesPerSecond!.Value, 0.9 * MB, 1.1 * MB);              // the fast part left the 20 s window
    }

    [Fact]
    public void Time_spent_paused_does_not_count()
    {
        var time = new ManualTime();
        var eta = new EtaModel(time, 100 * MB, 100);
        eta.Restart();
        for (int i = 0; i < 5; i++) { time.Advance(1); eta.FileDone(MB); }
        time.Advance(600);                                                           // the drive was unplugged for 10 minutes
        eta.Restart();
        for (int i = 0; i < 5; i++) { time.Advance(1); eta.FileDone(MB); }
        Assert.Equal(MB, eta.BytesPerSecond!.Value, 3);
        Assert.Equal(90, eta.Remaining!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Many_small_files_count_their_per_file_cost()
    {
        var time = new ManualTime();
        // 1,000 one-byte files and one 100 MB file. Bytes alone (20 B/s so far) would promise weeks; files alone would
        // ignore the big one. Work = bytes + 128 KB per file: (900 + 100 MiB + 901 x 128 KiB) / (20 x (1 + 128 KiB)) = 85 s.
        var eta = new EtaModel(time, totalBytes: 1000 + 100 * MB, totalFiles: 1001);
        eta.Restart();
        for (int i = 0; i < 100; i++) { time.Advance(0.05); eta.FileDone(1); }      // 20 small files per second
        Assert.InRange(eta.Remaining!.Value.TotalSeconds, 84, 86);
    }

    [Fact]
    public void Small_and_big_files_are_timed_apart_and_the_slower_side_sets_the_time_left()
    {
        // Backup speed F7. Small files and big files are copied side by side by their own writers, at their own pace:
        // the owner's USB drive did 13 small files/s but 75 MB/s for big ones. 1,000 small files at 2 per second and
        // 100 big files of 10 MB at 10 MB/s: after 10 s, 980 small files need 490 s, 900 MB need 90 s: 490 s left.
        // (One work rate for both said 100 s.)
        var time = new ManualTime();
        var eta = new EtaModel(time, totalBytes: 1000 + 1000 * MB, totalFiles: 1100, new EtaSplit(SmallFiles: 1000, LargeBytes: 1000 * MB));
        eta.Restart();
        for (int i = 0; i < 10; i++)
        {
            time.Advance(0.5); eta.FileDone(1);
            time.Advance(0.5); eta.FileDone(1);
            eta.FileDone(10 * MB, large: true);
        }
        Assert.Equal(490, eta.Remaining!.Value.TotalSeconds, 0);
    }

    [Fact]
    public void Until_both_sides_have_a_speed_the_single_work_rate_is_used()
    {
        var time = new ManualTime();
        var eta = new EtaModel(time, totalBytes: 1000 + 1000 * MB, totalFiles: 1100, new EtaSplit(SmallFiles: 1000, LargeBytes: 1000 * MB));
        eta.Restart();
        for (int i = 0; i < 20; i++) { time.Advance(0.5); eta.FileDone(1); }          // no big file finished yet
        Assert.NotNull(eta.Remaining);
    }

    [Fact]
    public void The_sleep_block_asks_windows_to_stay_awake_and_lets_go()
    {
        var calls = new List<uint>();
        using (var block = new SleepBlock(f => { calls.Add(f); return 1; })) Assert.True(block.Active);
        Assert.Equal([SleepBlock.EsContinuous | SleepBlock.EsSystemRequired, SleepBlock.EsContinuous], calls);
    }
}

public sealed class BackupRunProgressTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-progress");
    public void Dispose() => TempTree.Remove(_dir.FullName);

    sealed class Collect : IProgress<BackupProgress>
    {
        public List<BackupProgress> Seen { get; } = [];
        public void Report(BackupProgress value) { lock (Seen) Seen.Add(value); }
    }

    [Fact]
    public void A_run_reports_its_phases_and_counts_and_keeps_the_pc_awake_while_it_runs()
    {
        var old = Path.Combine(_dir.FullName, "old");
        Directory.CreateDirectory(old);
        for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(old, $"f{i}.txt"), new string('x', 100 + i));
        var progress = new Collect();
        var sleep = new List<uint>();

        new BackupRun(new BackupRunOptions
        {
            BackupFolder = Path.Combine(_dir.FullName, "backup"),
            Roots = [new BackupRoot(old, @"users\bob", RootKind.Profile)],
            Source = new NoRecallSource(),
            Progress = progress,
            ExecutionState = f => { sleep.Add(f); return 1; },
        }).Run();

        var phases = progress.Seen.Select(p => p.Phase).Distinct().ToList();
        Assert.Equal([BackupPhase.Planning, BackupPhase.Copying, BackupPhase.Finishing, BackupPhase.Verifying, BackupPhase.Done], phases);
        var done = progress.Seen[^1];
        Assert.Equal((12, 12, Enumerable.Range(0, 12).Sum(i => 100L + i)), (done.FilesDone, done.FilesTotal, done.BytesTotal));
        Assert.Equal(done.BytesTotal, done.BytesDone);
        Assert.Equal([SleepBlock.EsContinuous | SleepBlock.EsSystemRequired, SleepBlock.EsContinuous], sleep);
    }
}
