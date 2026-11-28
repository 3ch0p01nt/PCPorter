using PCPorter.Core.IO;

namespace PCPorter.Migration.Backup;

/// <summary>Reads copies back from the backup drive and compares them with their rows.</summary>
public static class BackupVerifier
{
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
