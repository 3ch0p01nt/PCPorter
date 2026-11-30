using System.Collections.Concurrent;

namespace PCPorter.Migration.Backup;

/// <summary>
/// Copy speed settings (spike 0.10, docs/spikes/exfat-throughput.md): readers fill memory buffers for small files, small-file
/// writers write them (as <see cref="Copier"/> does), and files of <see cref="LargeFileBytes"/> or more go through one
/// dedicated large-file writer that streams them in <see cref="LargeBufferBytes"/> pieces. The queue between readers
/// and writers holds at most <see cref="ChannelItems"/> files and <see cref="ChannelBytes"/>, so readers cannot fill memory.
/// Task 7.3 tunes the values on real USB drives. Backup speed F3: 4 small-file writers (the owner's USB hard drive was
/// fastest with 4: the writers mostly wait on file closes, which Defender holds while it scans), and a run with at least
/// <see cref="TrialMinFiles"/> small files first copies <see cref="TrialFiles"/> with each of 2, 4 and 8 writers and
/// keeps the fastest (<see cref="WriterTrial"/>); 0 turns the trial off.
/// </summary>
public sealed record CopyTuning(int Readers = 4, int SmallWriters = 4, long LargeFileBytes = 8L << 20, int LargeBufferBytes = 4 << 20,
    int ChannelItems = 64, long ChannelBytes = 256L << 20, int TrialFiles = 300, int TrialMinFiles = 3000)
{
    public static readonly CopyTuning Default = new();

    /// <summary>One reader and one writer, every file streamed: the reference the parallel copy must match.</summary>
    public static readonly CopyTuning Serial = new(Readers: 1, SmallWriters: 1, LargeFileBytes: 0);

    /// <summary>A spinning source disk: fewer readers, so its head does not jump between files (spike 0.10).</summary>
    public static CopyTuning ForSource(bool rotational) => rotational ? Default with { Readers = 2 } : Default;

    /// <summary>Queue length: the item limit, and never more than <see cref="ChannelBytes"/> of the largest small files.</summary>
    public int QueueLength => (int)Math.Max(1, Math.Min(ChannelItems, LargeFileBytes <= 0 ? ChannelItems : ChannelBytes / LargeFileBytes));
}

/// <summary>A file to copy and where it goes in the backup.</summary>
public sealed record CopyJob(BackupEntry Entry, string FinalPath);

public enum PauseKind { TargetGone, DiskFull, Owner }

/// <summary>Why the run stopped for now (it continues on the same drive once the cause is gone).</summary>
public sealed record BackupPause(PauseKind Kind, string Message);

/// <summary>What one copy pass did. <see cref="Pause"/> set: the run paused (the rest stays planned); <see cref="Cancelled"/>: the owner cancelled.</summary>
public sealed record CopyPassResult(int Copied, int Skipped, int Failed, long Bytes, BackupPause? Pause, bool Cancelled)
{
    public static readonly CopyPassResult None = new(0, 0, 0, 0, null, false);

    /// <summary>This pass followed by <paramref name="next"/> (the next one's pause and cancel win).</summary>
    public CopyPassResult Then(CopyPassResult next) =>
        new(Copied + next.Copied, Skipped + next.Skipped, Failed + next.Failed, Bytes + next.Bytes, next.Pause, next.Cancelled);
}

/// <summary>Backup speed F3: picks the small-file writer count from a short measurement at the start of a run.</summary>
public static class WriterTrial
{
    /// <summary>The writer counts tried, in order.</summary>
    public static readonly int[] Candidates = [2, 4, 8];

    /// <summary>The count with the most files per second (a tie: the fewer writers); <paramref name="fallback"/> without measurements.</summary>
    public static int Pick(IReadOnlyList<(int Writers, double FilesPerSecond)> measured, int fallback) =>
        measured.Count == 0 ? fallback : measured.OrderByDescending(m => m.FilesPerSecond).ThenBy(m => m.Writers).First().Writers;
}

/// <summary>
/// Copies many files at once per <see cref="CopyTuning"/>, with the same per-file rules as <see cref="Copier"/> (each
/// writer runs one): the result in the backup and in backup.db is the same as a serial copy. Readers and writers are
/// dedicated threads (a later per-thread privilege must never land on a pool thread). A full or unplugged drive, a
/// pause request or <paramref name="afterEach"/> returning a pause stops the pass: files not finished stay planned.
/// </summary>
/// <param name="afterEach">Runs on the writer thread after each file is recorded (sidecars, free-space check, progress); a pause stops the pass.</param>
public sealed class ParallelCopier(ISourceReader source, IFileWriter writer, CopyTuning tuning, Action<TimeSpan, CancellationToken>? wait = null,
    Func<CopyJob, CopyResult, BackupPause?>? afterEach = null, bool quarantine = false)
{
    sealed record Prefetched(CopyJob Job, byte[]? Bytes, Exception? Error);

    public CopyPassResult Run(BackupStore store, IReadOnlyList<CopyJob> jobs, CancellationToken ct, Func<bool>? pauseRequested = null)
    {
        var small = jobs.Where(j => j.Entry.Size < tuning.LargeFileBytes).ToArray();
        var large = jobs.Where(j => j.Entry.Size >= tuning.LargeFileBytes).ToArray();
        var state = new PassState(pauseRequested);
        using var queue = new BlockingCollection<Prefetched>(tuning.QueueLength);
        int next = -1, readersLeft = Math.Max(1, tuning.Readers);

        void Reader()
        {
            try
            {
                int i;
                while (!state.Stopped(ct) && (i = Interlocked.Increment(ref next)) < small.Length)
                    queue.Add(Prefetch(small[i], ct), ct);
            }
            finally { if (Interlocked.Decrement(ref readersLeft) == 0) queue.CompleteAdding(); }
        }

        void SmallWriter()
        {
            foreach (var item in queue.GetConsumingEnumerable(ct))
            {
                if (state.Stopped(ct)) continue;      // keep draining, so no reader waits on a full queue
                var copier = new Copier(new PrefetchedSource(item, source), writer, FileHasher.BufferSize, wait, quarantine);
                Record(copier, item.Job);
            }
        }

        void LargeWriter()
        {
            var copier = new Copier(source, writer, tuning.LargeBufferBytes, wait, quarantine);
            foreach (var job in large)
            {
                if (state.Stopped(ct)) break;
                Record(copier, job);
            }
        }

        void Record(Copier copier, CopyJob job)
        {
            try
            {
                var r = copier.CopyAndRecord(store, job.Entry, job.FinalPath, ct);
                state.Count(r);
                if (r.PausesRun) state.PauseWith(new BackupPause(r.Failure == CopyFailure.DiskFull ? PauseKind.DiskFull : PauseKind.TargetGone, r.Reason!));
                else if (afterEach?.Invoke(job, r) is { } pause) state.PauseWith(pause);
            }
            catch (Exception e) when (IsJournalFailure(e))
            {
                state.PauseWith(JournalLost(e));       // backup.db sits on the backup drive: it was unplugged
            }
        }

        var threads = new List<Thread>();
        for (int i = 0; i < Math.Max(1, tuning.Readers); i++) threads.Add(Start(Reader, "PCPorter copy reader", state));
        for (int i = 0; i < Math.Max(1, tuning.SmallWriters); i++) threads.Add(Start(SmallWriter, "PCPorter copy writer", state));
        threads.Add(Start(LargeWriter, "PCPorter large-file writer", state));
        foreach (var t in threads) t.Join();
        if (state.Failure is { } bug) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(bug);
        try { store.Flush(); }
        catch (Exception e) when (IsJournalFailure(e)) { state.PauseWith(JournalLost(e)); }
        return state.Result(ct.IsCancellationRequested);
    }

    /// <summary>backup.db could not be written (the copier itself turns file errors into results, so this is the journal).</summary>
    internal static bool IsJournalFailure(Exception e) => e is IOException or Microsoft.Data.Sqlite.SqliteException;

    internal static BackupPause JournalLost(Exception e) =>
        new(PauseKind.TargetGone, $"The backup drive cannot be written to (unplugged?): {e.Message}");

    /// <summary>Reads a small file whole (the copier opens it again only to retry). Placeholders are never opened.</summary>
    Prefetched Prefetch(CopyJob job, CancellationToken ct)
    {
        if (!Copier.Opens(job.Entry, quarantine)) return new(job, null, null);
        try
        {
            using var s = source.OpenRead(job.Entry.SourcePath);
            using var ms = new MemoryStream((int)Math.Max(0, job.Entry.Size));
            var buffer = new byte[81920];
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                ms.Write(buffer, 0, n);
                if (ms.Length > 2 * Math.Max(tuning.LargeFileBytes, 1 << 20)) return new(job, null, null);   // it grew since it was listed: the writer streams it
            }
            return new(job, ms.ToArray(), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(job, null, e); }
    }

    static Thread Start(Action work, string name, PassState state)
    {
        var t = new Thread(() =>
        {
            try { work(); }
            catch (OperationCanceledException) { }
            catch (Exception e) { state.Fail(e); }
        }) { IsBackground = true, Name = name };
        t.Start();
        return t;
    }

    /// <summary>The first open gives the prefetched bytes (or the error the read hit); retries read the file again.</summary>
    sealed class PrefetchedSource(Prefetched item, ISourceReader real) : ISourceReader
    {
        int _opens;
        public Stream OpenRead(string path)
        {
            if (Interlocked.Increment(ref _opens) > 1 || (item.Bytes is null && item.Error is null)) return real.OpenRead(path);
            if (item.Error is { } e) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
            return new MemoryStream(item.Bytes!, writable: false);
        }
    }

    sealed class PassState(Func<bool>? pauseRequested)
    {
        readonly Lock _gate = new();
        int _copied, _skipped, _failed;
        long _bytes;
        BackupPause? _pause;
        public Exception? Failure { get; private set; }

        public bool Stopped(CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return true;
            lock (_gate)
            {
                if (_pause is null && Failure is null && pauseRequested?.Invoke() == true)
                    _pause = new BackupPause(PauseKind.Owner, "Paused. Press Continue to go on.");
                return _pause is not null || Failure is not null;
            }
        }

        public void Count(CopyResult r)
        {
            lock (_gate)
            {
                switch (r.Outcome)
                {
                    case CopyOutcome.Copied: _copied++; _bytes += r.Size; break;
                    case CopyOutcome.Skipped or CopyOutcome.Quarantined: _skipped++; break;
                    case CopyOutcome.Failed when !r.PausesRun: _failed++; break;
                }
            }
        }

        public void PauseWith(BackupPause pause) { lock (_gate) _pause ??= pause; }
        public void Fail(Exception e) { lock (_gate) Failure ??= e; }
        public CopyPassResult Result(bool cancelled) { lock (_gate) return new(_copied, _skipped, _failed, _bytes, cancelled ? null : _pause, cancelled); }
    }
}
