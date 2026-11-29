using System.Diagnostics;
using System.Globalization;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;
using Xunit.Abstractions;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>
/// Task 7.3: the copier at the spike 0.10 sizes (docs/spikes/exfat-throughput.md: 100,000 small files and 10 GB) on a
/// temp NTFS folder of this PC, through the real enumerator, parallel copier, flush and journal. The ETA shown at a
/// quarter of the copy must be within 20% of the time the rest really took. exFAT needs a VHD (admin): smoke-move.ps1.
/// Category=Perf: only <c>regress.ps1 -Level release</c> runs it (about 25 minutes, ~30 GB in %TEMP%, removed after).
/// PCPORTER_PERF_SCALE (for example 0.05) shrinks both sizes for a quick trial.
/// </summary>
[Trait("Category", "Perf")]
public sealed class PerfRecheckTests(ITestOutputHelper output) : IDisposable
{
    const double EtaTolerance = 0.20;
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-perf");

    static double Scale => double.TryParse(Environment.GetEnvironmentVariable("PCPORTER_PERF_SCALE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 1.0;

    public void Dispose() => TempTree.Remove(_dir.FullName);

    [Fact]
    public void One_hundred_thousand_small_files_copy_and_the_eta_holds()
    {
        int files = (int)(100_000 * Scale);
        var src = Path.Combine(_dir.FullName, "src");
        var rng = new Random(10);
        var buf = new byte[256 * 1024];
        rng.NextBytes(buf);
        long bytes = 0;
        for (int i = 0; i < files; i++)
        {
            // The spike's mix: 70% 1-16 KB, 25% 16-128 KB, 5% 128-256 KB, in folders of 500.
            int roll = rng.Next(100);
            int size = roll < 70 ? rng.Next(1024, 16 * 1024) : roll < 95 ? rng.Next(16 * 1024, 128 * 1024) : rng.Next(128 * 1024, 256 * 1024);
            var folder = Path.Combine(src, "Documents", $"f{i / 500:D4}");
            if (i % 500 == 0) Directory.CreateDirectory(folder);
            buf[0] = 0; buf[3] = (byte)i; buf[4] = (byte)(i >> 8); buf[5] = (byte)(i >> 16);      // never an MZ header
            using (var f = new FileStream(Path.Combine(folder, $"n{i:D6}.txt"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
                f.Write(buf, 0, size);
            bytes += size;
        }
        var m = Measure("small", src, files, bytes);
        Report(m);
        Assert.Equal(files, m.Copied);
        AssertEta(m);
    }

    [Fact]
    public void Ten_gigabytes_in_large_files_copy_and_the_eta_holds()
    {
        // 10 GB as ten 1 GB files: the ETA is made from finished files, so a single file has none until it is done
        // (reported separately, below).
        int count = 10;
        long each = (long)((1L << 30) * Scale);
        var src = Path.Combine(_dir.FullName, "src-large");
        var docs = Directory.CreateDirectory(Path.Combine(src, "Documents"));
        var block = new byte[4 << 20];
        new Random(11).NextBytes(block);
        for (int i = 0; i < count; i++)
        {
            block[0] = 0; block[2] = (byte)i;
            using var f = new FileStream(Path.Combine(docs.FullName, $"big{i}.raw"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            for (long done = 0; done < each; done += block.Length) f.Write(block, 0, (int)Math.Min(block.Length, each - done));
        }
        var m = Measure("large", src, count, count * each);
        Report(m);
        Assert.Equal(count, m.Copied);
        AssertEta(m);
    }

    sealed record Measured(string Name, int Copied, long Bytes, TimeSpan Copy, TimeSpan Verify, TimeSpan? EtaAt, TimeSpan? EtaSaid, TimeSpan? EtaReal);

    Measured Measure(string name, string src, int files, long bytes)
    {
        var backup = Path.Combine(_dir.FullName, "backup-" + name);
        var samples = new List<(TimeSpan At, BackupProgress P)>();
        var clock = Stopwatch.StartNew();
        var progress = new Recorder(p => { lock (samples) samples.Add((clock.Elapsed, p)); });
        var r = new BackupRun(new BackupRunOptions
        {
            BackupFolder = backup,
            Roots = [new BackupRoot(src, @"users\perf", RootKind.Profile)],
            Source = new NoRecallSource(),
            Excludes = new PCPorter.Migration.Files.ExcludeRules(RuleSet.BuiltIn()),
            Metadata = null,
            Verify = VerifyMode.Full,
            Progress = progress,
        }).Run();
        Assert.Null(r.Pause);
        Assert.Equal(0, r.Failed);
        Assert.True(r.Verify!.Ok);

        List<(TimeSpan At, BackupProgress P)> s;
        lock (samples) s = [.. samples];
        var copyStart = s.First(x => x.P.Phase == BackupPhase.Copying).At;
        var copyEnd = s.First(x => x.P.Phase == BackupPhase.Finishing).At;
        var verifyEnd = s.Last().At;
        // The ETA the owner sees once a quarter of the work is done.
        var quarter = s.FirstOrDefault(x => x.P.Phase == BackupPhase.Copying && x.P.Remaining is not null
            && (x.P.FilesDone >= files / 4 || x.P.BytesDone >= bytes / 4));
        TimeSpan? etaAt = quarter.P is null ? null : quarter.At - copyStart;
        return new Measured(name, r.Copied, bytes, copyEnd - copyStart, verifyEnd - copyEnd,
            etaAt, quarter.P?.Remaining, quarter.P is null ? null : copyEnd - quarter.At);
    }

    static void AssertEta(Measured m)
    {
        Assert.True(m.EtaSaid is not null, $"{m.Name}: no ETA was shown by a quarter of the copy");
        double off = (m.EtaSaid!.Value - m.EtaReal!.Value).TotalSeconds / m.EtaReal.Value.TotalSeconds;
        Assert.True(Math.Abs(off) <= EtaTolerance, $"{m.Name}: the ETA said {m.EtaSaid:mm\\:ss}, the rest took {m.EtaReal:mm\\:ss} ({off:+0%;-0%})");
    }

    void Report(Measured m)
    {
        double sec = m.Copy.TotalSeconds;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"perf {m.Name}: {m.Copied:N0} files, {m.Bytes / 1e6:N0} MB in {sec:N1} s = {m.Copied / sec:N0} files/s, {m.Bytes / 1e6 / sec:N1} MB/s; " +
            $"verify {m.Verify.TotalSeconds:N1} s; ETA at {m.EtaAt?.TotalSeconds:N0} s said {m.EtaSaid?.TotalSeconds:N0} s, the rest took {m.EtaReal?.TotalSeconds:N0} s (scale {Scale})");
        output.WriteLine(line);
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "pcporter-perf-last.txt"), DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine);
    }

    sealed class Recorder(Action<BackupProgress> on) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => on(value);
    }
}
