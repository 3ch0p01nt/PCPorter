using System.Text.RegularExpressions;
using PCPorter.Collectors.Sources;

namespace PCPorter.Migration.Settings;

/// <summary>The PC's active power plan (machine-wide; powercfg). Tests fake it.</summary>
public interface IPowerPlans
{
    /// <summary>The active plan's id (a GUID, lowercase); null when it cannot be read.</summary>
    string? Active();
    /// <exception cref="InvalidOperationException">Windows did not switch to it.</exception>
    void SetActive(string planId);
}

/// <summary>
/// powercfg.exe from System32 (<c>/getactivescheme</c>, <c>/setactive &lt;guid&gt;</c>), only with a plan id that is a
/// GUID. Refused inside a test run.
/// </summary>
public sealed partial class WindowsPowerPlans : IPowerPlans
{
    readonly IProcessRunner _processes;

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant)] private static partial Regex Guid();

    /// <exception cref="InvalidOperationException">Inside a test run.</exception>
    public WindowsPowerPlans(IProcessRunner? processes = null)
    {
        if (TestHost.Active) throw new InvalidOperationException("The power plan is never changed inside a test run; tests use a fake.");
        _processes = processes ?? new ProcessRunner();
    }

    /// <summary>A plan id as powercfg takes it: a bare GUID.</summary>
    public static string? PlanId(string? text)
    {
        var t = text?.Trim().Trim('{', '}');
        return t is { Length: 36 } && Guid().Match(t) is { Success: true, Index: 0, Length: 36 } ? t.ToLowerInvariant() : null;
    }

    public string? Active()
    {
        var r = _processes.Run("powercfg.exe", ["/getactivescheme"], TimeSpan.FromSeconds(30));
        return r.TimedOut || r.ExitCode != 0 ? null : Guid().Match(r.StdOut) is { Success: true } m ? m.Value.ToLowerInvariant() : null;
    }

    public void SetActive(string planId)
    {
        var id = PlanId(planId) ?? throw new ArgumentException($"\"{planId}\" is not a power plan id.", nameof(planId));
        var r = _processes.Run("powercfg.exe", ["/setactive", id], TimeSpan.FromSeconds(30));
        if (r.TimedOut || r.ExitCode != 0) throw new InvalidOperationException($"Windows did not switch the power plan (powercfg {(r.TimedOut ? "timed out" : "exit code " + r.ExitCode)}).");
    }
}
