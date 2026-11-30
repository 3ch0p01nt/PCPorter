using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>
/// Backup speed F3: small-file writers default to 4 (the owner's USB hard drive: 2 / 4 / 8 writers gave 118 / 142 / 125
/// files/s), and a run with many small files first copies a few hundred with 2, 4 and 8 writers and keeps the fastest.
/// </summary>
public sealed class WriterTrialTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-writertrial");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    void Plant(int files)
    {
        for (int i = 0; i < files; i++)
        {
            var p = Path.Combine(Old, "Documents", $"d{i % 5}", $"doc{i:D3}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, $"document number {i}");
        }
    }

    BackupRunOptions Options(CopyTuning tuning) => new()
    {
        BackupFolder = Backup,
        Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
        Source = new NoRecallSource(),
        Metadata = null,
        Flusher = _ => null,
        Tuning = tuning,
        RetryWait = (_, _) => { },
    };

    [Fact]
    public void Four_small_file_writers_by_default() => Assert.Equal(4, CopyTuning.Default.SmallWriters);

    [Theory]
    [InlineData(new[] { 2, 4, 8 }, new[] { 118.0, 142.0, 125.0 }, 4)]       // the owner's drive
    [InlineData(new[] { 2, 4, 8 }, new[] { 90.0, 60.0, 40.0 }, 2)]
    [InlineData(new[] { 2, 4, 8 }, new[] { 10.0, 20.0, 300.0 }, 8)]
    [InlineData(new[] { 2, 4, 8 }, new[] { 50.0, 50.0, 50.0 }, 2)]          // a tie: fewer writers
    public void The_fastest_writer_count_is_kept(int[] writers, double[] filesPerSecond, int expected) =>
        Assert.Equal(expected, WriterTrial.Pick(writers.Zip(filesPerSecond).ToList(), fallback: 4));

    [Fact]
    public void Without_measurements_the_default_is_kept() => Assert.Equal(4, WriterTrial.Pick([], fallback: 4));

    [Fact]
    public void A_run_with_many_small_files_tries_2_4_and_8_writers_then_copies_the_rest_with_the_fastest()
    {
        Plant(60);
        var r = new BackupRun(Options(CopyTuning.Default with { TrialFiles = 5, TrialMinFiles = 30 })).Run();

        Assert.Null(r.Pause);
        Assert.Equal(60, r.Copied);
        Assert.Contains(r.Writers, WriterTrial.Candidates);
        for (int i = 0; i < 60; i++)
            Assert.Equal($"document number {i}", File.ReadAllText(Path.Combine(Backup, MigrationIds.Files, "users", "bob", "Documents", $"d{i % 5}", $"doc{i:D3}.txt")));
    }

    [Fact]
    public void A_run_with_few_small_files_skips_the_trial()
    {
        Plant(20);
        var r = new BackupRun(Options(CopyTuning.Default with { TrialFiles = 5, TrialMinFiles = 30 })).Run();
        Assert.Equal(20, r.Copied);
        Assert.Equal(CopyTuning.Default.SmallWriters, r.Writers);
    }

    [Fact]
    public void A_pause_during_the_trial_leaves_the_rest_planned_and_the_next_run_finishes()
    {
        Plant(60);
        var tuning = CopyTuning.Default with { TrialFiles = 5, TrialMinFiles = 30 };
        var full = new FailingWriter { FailCreate = (n, _) => n == 7 ? 112 : null };      // ERROR_DISK_FULL in the second step
        var r = new BackupRun(Options(tuning) with { Writer = full }).Run();
        Assert.Equal(PauseKind.DiskFull, r.Pause?.Kind);

        var again = new BackupRun(Options(tuning)).Run();
        Assert.Null(again.Pause);
        Assert.Equal(60, r.Copied + again.Copied);
    }
}
