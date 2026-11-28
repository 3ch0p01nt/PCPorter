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
