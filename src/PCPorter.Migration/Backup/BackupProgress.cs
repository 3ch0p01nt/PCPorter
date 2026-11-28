using System.Runtime.InteropServices;

namespace PCPorter.Migration.Backup;

public enum BackupPhase { Planning, Copying, Paused, Finishing, Verifying, Done }

/// <summary>A progress report for the page and the CLI (plan 4.1 step 5: MB/s and time left).</summary>
/// <param name="Remaining">Null until the speed is known (the first seconds, and after a pause).</param>
public sealed record BackupProgress(BackupPhase Phase, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, double? BytesPerSecond,
    TimeSpan? Remaining, string? Message = null);

/// <summary>
/// Time left from a moving average (plan 5.4): the work done in the last <see cref="Window"/>, where each file counts its
/// bytes plus <see cref="PerFileBytes"/> (small files cost per file, not per byte: spike 0.10). Time spent paused does
/// not count: <see cref="Restart"/> after a pause starts a new window.
/// </summary>
public sealed class EtaModel(TimeProvider time, long totalBytes, int totalFiles)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan MinimumSpan = TimeSpan.FromSeconds(2);
    public const long PerFileBytes = 128 * 1024;

    readonly Queue<(DateTimeOffset At, long Work, long Bytes)> _samples = new();
    long _work, _bytes;
    int _files;

    public long BytesDone => _bytes;
    public int FilesDone => _files;

    /// <summary>Starts (or after a pause, restarts) the speed window from now.</summary>
    public void Restart()
    {
        _samples.Clear();
        _samples.Enqueue((time.GetUtcNow(), _work, _bytes));
    }

    public void FileDone(long bytes)
    {
        if (_samples.Count == 0) Restart();
        _files++;
        _bytes += bytes;
        _work += bytes + PerFileBytes;
        var now = time.GetUtcNow();
        _samples.Enqueue((now, _work, _bytes));
        // Keep one sample at or before the window's start as the baseline.
        while (_samples.Count > 2 && now - _samples.ElementAt(1).At >= Window) _samples.Dequeue();
    }

    /// <summary>Bytes per second over the window, or null while it is shorter than <see cref="MinimumSpan"/>.</summary>
    public double? BytesPerSecond => Rate(s => s.Bytes);

    public TimeSpan? Remaining
    {
        get
        {
            if (Rate(s => s.Work) is not { } rate || rate <= 0) return null;
            long left = Math.Max(0, totalBytes - _bytes) + Math.Max(0, totalFiles - _files) * PerFileBytes;
            return TimeSpan.FromSeconds(left / rate);
        }
    }

    double? Rate(Func<(DateTimeOffset At, long Work, long Bytes), long> value)
    {
        if (_samples.Count < 2) return null;
        var first = _samples.Peek();
        var span = time.GetUtcNow() - first.At;
        if (span < MinimumSpan) return null;
        return (value(_samples.Last()) - value(first)) / span.TotalSeconds;
    }
}

/// <summary>
/// Keeps the PC awake while a backup runs (SetThreadExecutionState ES_CONTINUOUS | ES_SYSTEM_REQUIRED; the display may
/// still turn off). The state belongs to the calling thread: create and dispose it on the same one.
/// </summary>
public sealed class SleepBlock : IDisposable
{
    public const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;

    readonly Func<uint, uint> _set;
    bool _disposed;

    /// <summary>True when Windows accepted the request.</summary>
    public bool Active { get; }

    /// <param name="setState">Test seam for SetThreadExecutionState (returns the previous state, 0 on failure).</param>
    public SleepBlock(Func<uint, uint>? setState = null)
    {
        _set = setState ?? SetThreadExecutionState;
        Active = _set(EsContinuous | EsSystemRequired) != 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _set(EsContinuous);
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint SetThreadExecutionState(uint flags);
}
