using System.Management;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>System Protection and restore points of the new PC (plan 8). Tests fake it; the real one is never used by tests.</summary>
public interface IRestorePoints
{
    /// <summary>System Protection is on for the Windows drive.</summary>
    bool ProtectionOn();
    /// <summary>Turns System Protection on for C: (after the owner said yes).</summary>
    void TurnOnProtection();
    /// <summary>The highest SequenceNumber in root\default:SystemRestore; null when there is no restore point.</summary>
    long? LatestSequence();
    /// <summary>Asks Windows for a restore point. Success proves nothing (Windows skips silently): confirm with <see cref="LatestSequence"/>.</summary>
    void Create(string description);
}

/// <param name="Sequence">The new restore point's sequence number; null when none was made.</param>
public sealed record RestorePointResult(long? Sequence, string Message)
{
    public bool Made => Sequence is not null;
}

/// <summary>
/// The run's first step (plan 8 "Restore point", spike 0.8): System Protection off -> ask to turn it on (no: undo comes
/// from the journal only). Windows makes at most one point per 24 hours by default, so the allowlisted HKLM value
/// SystemRestorePointCreationFrequency is set to 0 for the call (journalled; absent by default) and put back as it was
/// (deleted when it was absent), and the new point is confirmed by a higher SequenceNumber.
/// </summary>
public static class RestorePointStep
{
    public const string Key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
    public const string Value = "SystemRestorePointCreationFrequency";
    public const string Description = "PCPorter: before moving in from the old PC";
    const string JournalOnly = "Undo comes from PCPorter's journal only.";

    /// <param name="target">The run's journalled target (the frequency value is journalled like every change).</param>
    /// <param name="askTurnOn">Asks the owner "Turn on System Protection for C: (uses up to 5% of the drive)?".</param>
    public static RestorePointResult Run(IRestorePoints points, JournalledTarget target, Func<bool> askTurnOn, string description = Description)
    {
        try
        {
            if (!points.ProtectionOn())
            {
                if (!askTurnOn()) return new(null, $"System Protection is off, so no restore point was made. {JournalOnly}");
                points.TurnOnProtection();
                if (!points.ProtectionOn()) return new(null, $"System Protection could not be turned on, so no restore point was made. {JournalOnly}");
            }
            var original = target.Original(RegistryRoot.Machine, Key, Value);
            var before = points.LatestSequence();
            target.SetValue(RegistryRoot.Machine, Key, Value, TargetValue.DWord(0));
            try { points.Create(description); }
            finally
            {
                if (original is null) target.DeleteValue(RegistryRoot.Machine, Key, Value);
                else target.SetValue(RegistryRoot.Machine, Key, Value, original);
            }
            var after = points.LatestSequence();
            return after is { } seq && (before is null || seq > before)
                ? new(seq, $"Restore point {seq} was made before anything changed.")
                : new(null, $"Windows did not make a new restore point. {JournalOnly}");
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(null, $"No restore point was made ({e.Message}). {JournalOnly}");
        }
    }
}

/// <summary>
/// The real restore points: WMI root\default SystemRestore (Enable, CreateRestorePoint, the SequenceNumber list) and
/// the System Protection switch read from HKLM (RPSessionInterval). Needs admin. Refused inside a test run.
/// </summary>
public sealed class WindowsRestorePoints : IRestorePoints
{
    public WindowsRestorePoints()
    {
        if (TestHost.Active) throw new InvalidOperationException("Restore points are never made inside a test run; tests use a fake.");
    }

    public bool ProtectionOn()
    {
        using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RestorePointStep.Key);
        return key?.GetValue("RPSessionInterval") is int interval && interval != 0;
    }

    public void TurnOnProtection() => Invoke("Enable", Path.GetPathRoot(Environment.SystemDirectory)!);

    public long? LatestSequence()
    {
        using var searcher = new ManagementObjectSearcher(@"root\default", "SELECT SequenceNumber FROM SystemRestore");
        long? max = null;
        foreach (var o in searcher.Get())
            using (o)
                if (o["SequenceNumber"] is { } n) max = Math.Max(max ?? 0, Convert.ToInt64(n, System.Globalization.CultureInfo.InvariantCulture));
        return max;
    }

    /// <summary>APPLICATION_INSTALL (0), BEGIN_SYSTEM_CHANGE (100), as Checkpoint-Computer does.</summary>
    public void Create(string description) => Invoke("CreateRestorePoint", description, 0u, 100u);

    static void Invoke(string method, params object[] args)
    {
        using var cls = new ManagementClass(@"root\default", "SystemRestore", null);
        var rc = cls.InvokeMethod(method, args);
        if (rc is not null && Convert.ToUInt32(rc, System.Globalization.CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException($"SystemRestore.{method} returned {rc}.");
    }
}
