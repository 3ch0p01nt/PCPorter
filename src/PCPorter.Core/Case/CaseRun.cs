namespace PCPorter.Core.Case;

/// <summary>
/// One job's use of a case folder, from start to cleanup: a new case (<see cref="Create"/>) or an existing one opened again
/// to add to it or restore from it (<see cref="Reopen"/>), its private work folder on the system drive, and the cleanup
/// at the end. Dispose always removes the work folder; it removes a NEW case folder too unless the job called
/// <see cref="Keep"/> (a run that failed or was cancelled before saving anything leaves no empty case behind).
/// A reopened case is never removed.
/// </summary>
public sealed class CaseRun : IDisposable
{
    const int DeleteAttempts = 5;

    CaseRun(string path, IReadOnlyList<string> warnings, bool reopened)
    {
        Path = path;
        Warnings = warnings;
        Reopened = reopened;
        Kept = reopened;
        Work = CaseFolder.WorkFolderFor(path);
    }

    /// <summary>The case folder.</summary>
    public string Path { get; }

    /// <summary>Warnings about the save drive (e.g. exFAT cannot keep the case private).</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>The private work folder for temporary copies (see <see cref="CaseFolder.WorkFolderFor"/>); made by <see cref="OpenWork"/>.</summary>
    public string Work { get; }

    /// <summary>True when an existing case was opened again (top-up, restore).</summary>
    public bool Reopened { get; }

    /// <summary>True when the case folder stays after Dispose: results were saved in it, or it was reopened.</summary>
    public bool Kept { get; private set; }

    /// <summary>
    /// A new, private case folder in <paramref name="outRoot"/> (see <see cref="CaseFolder.Create(string, DateTimeOffset, string?, Func{string, string?}?)"/>).
    /// With <paramref name="scannedRoot"/> (another PC's drive) a save folder on that drive is refused first.
    /// </summary>
    public static CaseRun Create(string outRoot, DateTimeOffset now, string? computerName = null, string? scannedRoot = null,
        Func<string, string?>? getEnv = null)
    {
        if (scannedRoot is not null && CaseLocation.Check(outRoot, scannedRoot, getEnv) is { IsAllowed: false } refused)
            throw new CaseLocationRejectedException(refused.Reason!);
        var folder = CaseFolder.Create(outRoot, now, computerName, getEnv);
        return new CaseRun(folder.Path, folder.Warnings, reopened: false);
    }

    /// <summary>
    /// An existing case folder, opened again to add to it or restore from it. The same location rules as a new case apply
    /// (no cloud or network folder, no link on the way, not on <paramref name="scannedRoot"/>).
    /// </summary>
    public static CaseRun Reopen(string casePath, string? scannedRoot = null, Func<string, string?>? getEnv = null) =>
        Reopen(casePath, scannedRoot, getEnv, CaseFolder.FormatOf);

    internal static CaseRun Reopen(string casePath, string? scannedRoot, Func<string, string?>? getEnv, Func<string, VolumeFormat?> formatOf)
    {
        var check = CaseLocation.Check(casePath, scannedRoot, getEnv);
        if (!check.IsAllowed) throw new CaseLocationRejectedException(check.Reason!);
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(casePath));
        if (!Directory.Exists(full)) throw new CaseLocationRejectedException($"The case folder {full} was not found.");
        CaseFolder.RejectLinks(full);
        return new CaseRun(full, CaseFolder.FormatWarnings(formatOf(full)), reopened: true);
    }

    /// <summary>Creates the private work folder (<see cref="Work"/>) and returns its path.</summary>
    public string OpenWork() => CaseFolder.CreateWork(Path);

    /// <summary>Results are saved in the case: keep the folder when the run ends.</summary>
    public void Keep() => Kept = true;

    /// <summary>Removes the work folder, retrying while a file in it is briefly held (SQLite, ESE, antivirus). True when it is gone.</summary>
    public bool DeleteWork()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return TryDelete(Work);
    }

    /// <summary>Removes a new case folder that holds nothing useful (never a reopened or kept one). True when it is gone.</summary>
    public bool Discard() => !Kept && TryDelete(Path);

    public void Dispose()
    {
        DeleteWork();
        Discard();
    }

    /// <summary>Deletes a folder this run made (never through a link: CaseFolder refused those), with a few retries.</summary>
    static bool TryDelete(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= DeleteAttempts) return !Directory.Exists(path);
                Thread.Sleep(100 * attempt);
            }
        }
    }
}
