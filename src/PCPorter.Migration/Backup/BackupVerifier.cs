using PCPorter.Core.IO;

namespace PCPorter.Migration.Backup;

public enum VerifyMode { None, Quick, Full }

public sealed record VerifyProblem(string RelPath, string Why);

public sealed record VerifyResult(VerifyMode Mode, int Checked, IReadOnlyList<VerifyProblem> Problems)
{
    public bool Ok => Problems.Count == 0;
    /// <summary>Secrets the owner deleted from the backup after the restore: not checked, and not missing.</summary>
    public int DeletedAfterRestore { get; init; }
}

/// <summary>
/// Reads copies back from the backup drive and compares them with their rows (plan 4.1 step 6): quick compares sizes,
/// full re-reads every copy and compares its xxHash3. A copy that does not match becomes a failed row with the reason,
/// so Retry (a top-up) copies it again.
/// </summary>
public static class BackupVerifier
{
    public const string FailedPrefix = "Verify: ";

    public static VerifyResult Verify(BackupStore store, string backupFolder, VerifyMode mode, CancellationToken ct = default, Action<int, int>? progress = null)
    {
        if (mode == VerifyMode.None) return new(mode, 0, []);
        var rows = store.Entries(status: EntryStatus.Copied).Where(e => e.Kind == EntryKind.File).ToList();
        var problems = new List<VerifyProblem>();
        for (int i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[i];
            var why = Check(BackupLayout.PathOf(backupFolder, row), row, mode == VerifyMode.Full, ct);
            if (why is null && row.HasSidecar && store.Sidecar(row.Id) is null       // format 3 keeps it in backup.db, older ones in meta\
                && !File.Exists(LongPath.Prefix(Path.GetFullPath(Sidecars.PathOf(backupFolder, row)))))
                why = "Its permissions and extra data (sidecar) are missing from the backup drive.";
            if (why is not null)
            {
                problems.Add(new VerifyProblem(row.RelPath, why));
                store.MarkFailed(row.Id, FailedPrefix + why);
            }
            progress?.Invoke(i + 1, rows.Count);
        }
        store.Flush();
        return new(mode, rows.Count, problems) { DeletedAfterRestore = store.Entries(status: EntryStatus.Deleted).Count(e => e.Kind == EntryKind.File) };
    }

    /// <summary>Null when the copy at <paramref name="path"/> matches <paramref name="row"/>; otherwise what is wrong.</summary>
    /// <param name="full">Re-hash the content (else: the size only).</param>
    public static string? Check(string path, BackupEntry row, bool full, CancellationToken ct = default)
    {
        try
        {
            var p = LongPath.Prefix(Path.GetFullPath(path));
            var info = new FileInfo(p);
            if (!info.Exists) return "The copy is missing from the backup drive.";
            if (info.Length != row.Size) return $"The copy has {info.Length:N0} bytes instead of {row.Size:N0}.";
            if (!full) return null;
            using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            return FileHasher.Hash(fs, ct) == row.HashXx3 ? null : "The copy's content differs from what was copied (the drive changed it).";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"The copy could not be read back: {e.Message}"; }
    }
}
