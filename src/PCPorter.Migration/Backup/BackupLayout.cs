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

    /// <summary>
    /// Removes the name.partial files an interrupted run left (crash, power loss, unplug). Links are never walked.
    /// </summary>
    /// <returns>How many were removed.</returns>
    public static int RemovePartials(string backupFolder)
    {
        int removed = 0;
        foreach (var area in new[] { MigrationIds.Files, MigrationIds.Secrets, MetaFolder })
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
