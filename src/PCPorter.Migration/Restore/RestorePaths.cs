using System.Text.RegularExpressions;

namespace PCPorter.Migration.Restore;

/// <summary>
/// Where a restore keeps its own files on the new PC: a folder per run (journal.db, later Migration.html), the undo
/// copies per run (plan 8: %ProgramData%\PCPorter\undo\&lt;run&gt;\) and the EXE copy the sign-in task starts (\bin).
/// </summary>
public sealed partial record RestorePaths(string RunsRoot, string UndoRoot, string BinFolder)
{
    /// <summary>
    /// %ProgramData%\PCPorter\restore, \undo and \bin, admin-only (<see cref="Core.Security.AppFolders"/>). Refused inside a
    /// test run: tests keep everything under a temp root (<see cref="Under"/>).
    /// </summary>
    public static RestorePaths ForThisPc()
    {
        if (TestHost.Active) throw new InvalidOperationException("A test run never uses PCPorter's real folders on this PC; tests use RestorePaths.Under.");
        return new(Core.Security.AppFolders.For("restore"), Core.Security.AppFolders.For("undo"), Core.Security.AppFolders.For("bin"));
    }

    /// <summary>The same layout under one folder (test mode: the redirected root).</summary>
    public static RestorePaths Under(string root) => new(Path.Combine(root, "restore"), Path.Combine(root, "undo"), Path.Combine(root, "bin"));

    [GeneratedRegex("^[0-9]{8}T[0-9]{6}Z_[0-9a-f]{6}$", RegexOptions.CultureInvariant)] private static partial Regex RunIdPattern();

    public static bool IsRunId(string id) => RunIdPattern().IsMatch(id);

    /// <summary>"20261128T101500Z_3fa2c1": sorts by start time.</summary>
    public static string NewRunId(TimeProvider time) =>
        time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..6];

    public string RunFolder(string runId) => Path.Combine(RunsRoot, Check(runId));
    public string UndoFolder(string runId) => Path.Combine(UndoRoot, Check(runId));

    static string Check(string runId) => IsRunId(runId) ? runId : throw new ArgumentException($"\"{runId}\" is not a restore run id.", nameof(runId));
}
