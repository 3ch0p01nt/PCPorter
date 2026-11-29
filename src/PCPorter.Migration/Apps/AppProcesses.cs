using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PCPorter.Migration.Apps;

/// <summary>
/// Closes an app's programs before its data is put back (plan 7.3: installers often start the app, which writes its
/// defaults over restored data). Tests fake it; nothing is closed for real in a test run.
/// </summary>
public interface IAppProcesses
{
    /// <summary>Asks the running programs with these file names (notepad++.exe) to close, waits, then ends what is left.</summary>
    /// <returns>The names still running afterwards (their data is not written).</returns>
    IReadOnlyList<string> Close(IReadOnlyList<string> processNames, TimeSpan wait);
}

/// <summary>
/// The real closer: the programs of the signed-in user's session only, by file name (a plain name ending in .exe; a
/// rule's process list is data), first asked to close their windows (so they save), then ended after the wait.
/// Refused inside a test run.
/// </summary>
public sealed partial class WindowsAppProcesses : IAppProcesses
{
    readonly int _session;

    [GeneratedRegex(@"^[A-Za-z0-9 ._+\-()]{1,100}\.exe$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)] private static partial Regex ExeName();

    /// <param name="session">The signed-in user's session (the console session when PCPorter runs elevated as another account).</param>
    /// <exception cref="InvalidOperationException">Inside a test run.</exception>
    public WindowsAppProcesses(int session)
    {
        if (TestHost.Active) throw new InvalidOperationException("Programs are never closed inside a test run; tests use a fake.");
        _session = session;
    }

    public static bool IsProcessName(string name) => ExeName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    public IReadOnlyList<string> Close(IReadOnlyList<string> processNames, TimeSpan wait)
    {
        var left = new List<string>();
        foreach (var name in processNames.Where(IsProcessName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)).Where(p => SessionOf(p) == _session).ToList();
            foreach (var p in running)
                try { p.CloseMainWindow(); }
                catch (InvalidOperationException) { }
            foreach (var p in running)
            {
                try
                {
                    if (!p.WaitForExit(wait)) { p.Kill(entireProcessTree: true); p.WaitForExit(TimeSpan.FromSeconds(10)); }
                    if (!p.HasExited) left.Add(name);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { if (!Exited(p)) left.Add(name); }
                finally { p.Dispose(); }
            }
        }
        return left.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static int SessionOf(Process p)
    {
        try { return p.SessionId; }
        catch (InvalidOperationException) { return -1; }
    }

    static bool Exited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }
}
