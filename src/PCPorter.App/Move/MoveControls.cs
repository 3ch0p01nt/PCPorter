using PCPorter.Migration.Restore;

namespace PCPorter.App.Move;

/// <summary>
/// The owner's Pause for a running restore: <see cref="RequestPause"/>; the run stops before its next action and
/// raises <see cref="Paused"/>, then waits for <see cref="Continue"/> or <see cref="Stop"/> (the run stays pending:
/// Continue or Undo later). Cancel wakes it too.
/// </summary>
public sealed class RestorePause : IRestoreControl
{
    readonly object _gate = new();       // Monitor.Wait/Pulse: a plain object
    bool _pause;
    bool? _answer;

    /// <summary>Raised on the run's thread when it has stopped between two actions.</summary>
    public event Action? Paused;

    public bool PauseRequested { get { lock (_gate) return _pause; } }

    public void RequestPause() { lock (_gate) _pause = true; }

    public void Continue() { lock (_gate) { _pause = false; _answer = true; Monitor.PulseAll(_gate); } }

    public void Stop() { lock (_gate) { _pause = false; _answer = false; Monitor.PulseAll(_gate); } }

    public bool WaitToContinue(CancellationToken ct)
    {
        lock (_gate) _answer = null;
        Paused?.Invoke();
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

/// <summary>
/// The owner at the screen during a guided step (plan 7 legend "G", task 4.7): the run's thread raises <see cref="Asked"/>
/// (the page shows the step with Done and Skip) and waits until <see cref="Answer"/>; Cancel ends the wait with
/// <see cref="OperationCanceledException"/>, as <see cref="IGuidedSteps"/> asks.
/// </summary>
public sealed class GuidedStepGate : IGuidedSteps
{
    readonly object _gate = new();
    bool? _answer;

    /// <summary>Raised on the run's thread; the page answers with <see cref="Answer"/>.</summary>
    public event Action<GuidedStep>? Asked;

    public void Answer(bool done) { lock (_gate) { _answer = done; Monitor.PulseAll(_gate); } }

    public bool WaitUntilDone(GuidedStep step, CancellationToken ct)
    {
        lock (_gate) _answer = null;
        Asked?.Invoke(step);
        using var wake = ct.Register(() => { lock (_gate) Monitor.PulseAll(_gate); });
        lock (_gate)
        {
            while (_answer is null && !ct.IsCancellationRequested) Monitor.Wait(_gate);
            ct.ThrowIfCancellationRequested();
            var done = _answer == true;
            _answer = null;
            return done;
        }
    }
}
