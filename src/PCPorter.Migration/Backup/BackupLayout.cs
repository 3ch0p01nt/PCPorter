using PCPorter.Core.IO;

namespace PCPorter.Migration.Backup;

/// <summary>
/// Where things sit in a backup folder: backup.db, each item's files under a folder named after the item (files\,
/// secrets\) at the row's stored path, and sidecars (ACL, alternate streams) under meta\ at the same path.
/// </summary>
public static class BackupLayout
{
    public const string DbName = "backup.db";
    public const string MetaFolder = "meta";

    public static string Db(string backupFolder) => Path.Combine(backupFolder, DbName);

    public static string PathOf(string backupFolder, BackupEntry e) => Path.Combine(backupFolder, e.ItemId, e.StoredRelPath);

    public static string MetaOf(string backupFolder, BackupEntry e) => Path.Combine(backupFolder, MetaFolder, e.ItemId, e.StoredRelPath);

    /// <summary>Quarantined programs the owner opted back in (plan 7.1), each under its SHA-256: never among the files.</summary>
    public const string OptedInFolder = "opted-in";

    /// <summary>
    /// Where an opted-in quarantined file is kept: opted-in\&lt;sha256&gt;\&lt;its name&gt;; null when the row has no
    /// usable hash (it could not be read on the old PC).
    /// </summary>
    public static string? OptedInPath(string backupFolder, QuarantineRow row) =>
        row.Sha256.Length == 64 && row.Sha256.All(char.IsAsciiHexDigitLower)
            ? Path.Combine(backupFolder, OptedInFolder, row.Sha256, NameMap.Safe(Path.GetFileName(row.SourcePath)).Name)
            : null;

    /// <summary>
    /// Makes secrets\ before anything is written into it (plan 7.8): on NTFS/ReFS with the owner-only ACL of a case
    /// folder (SYSTEM, Administrators, the signed-in and the running account; not inherited from the backup folder), so
    /// every secret file inside inherits it; on exFAT/FAT a plain folder (the drive warning says so).
    /// </summary>
    public static void CreateSecretsFolder(string backupFolder) =>
        Core.Case.CaseFolder.CreatePrivate(Path.Combine(backupFolder, MigrationIds.Secrets));

    /// <summary>
    /// Removes the name.partial files an interrupted run left (crash, power loss, unplug). Links are never walked.
    /// </summary>
    /// <returns>How many were removed.</returns>
    public static int RemovePartials(string backupFolder)
    {
        int removed = 0;
        foreach (var area in new[] { MigrationIds.Files, MigrationIds.Secrets, MetaFolder, OptedInFolder })
        {
            var root = LongPath.Prefix(Path.GetFullPath(Path.Combine(backupFolder, area)));
            if (!Directory.Exists(root)) continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (var partial in Directory.EnumerateFiles(root, "*" + Copier.PartialSuffix, options).ToList())
            {
                try
                {
                    File.SetAttributes(partial, FileAttributes.Normal);
                    File.Delete(partial);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return removed;
    }
}
