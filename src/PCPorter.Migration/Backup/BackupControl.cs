namespace PCPorter.Migration.Backup;

/// <summary>The owner's side of a running backup: Pause, and the answer when the run stops for a reason (drive gone, full).</summary>
public interface IBackupControl
{
    /// <summary>The owner pressed Pause; the run stops after the files in hand.</summary>
    bool PauseRequested { get; }

    /// <summary>
    /// Called when the run pauses: shows <paramref name="pause"/> and blocks until the owner presses Continue (true) or
    /// stops the run (false). Called again when the cause is still there (the drive is still gone, still full).
    /// </summary>
    bool WaitToContinue(BackupPause pause, CancellationToken ct);
}

/// <summary>No owner to ask (a test, a CLI run without a console): the run ends at the first pause; the next run resumes.</summary>
public sealed class StopOnPause : IBackupControl
{
    public static readonly StopOnPause Instance = new();
    public bool PauseRequested => false;
    public bool WaitToContinue(BackupPause pause, CancellationToken ct) => false;
}

/// <summary>A control the app drives: <see cref="RequestPause"/>, then <see cref="Continue"/> or <see cref="Stop"/>.</summary>
public sealed class BackupControl : IBackupControl
{
    readonly object _gate = new();       // Monitor.Wait/Pulse: a plain object, not System.Threading.Lock
    bool _pause;
    bool? _answer;

    /// <summary>Raised on the run's thread when it pauses (the app shows the message and the Continue button).</summary>
    public event Action<BackupPause>? Paused;

    public bool PauseRequested { get { lock (_gate) return _pause; } }

    public void RequestPause() { lock (_gate) _pause = true; }

    public void Continue() { lock (_gate) { _pause = false; _answer = true; Monitor.PulseAll(_gate); } }

    public void Stop() { lock (_gate) { _answer = false; Monitor.PulseAll(_gate); } }

    public bool WaitToContinue(BackupPause pause, CancellationToken ct)
    {
        lock (_gate) _answer = null;
        Paused?.Invoke(pause);
        using var wake = ct.Register(() => { lock (_gate) Monitor.PulseAll(_gate); });
        lock (_gate)
        {
            while (_answer is null && !ct.IsCancellationRequested) Monitor.Wait(_gate);
            var go = _answer == true && !ct.IsCancellationRequested;
            _answer = null;
            return go;
        }
    }
}
