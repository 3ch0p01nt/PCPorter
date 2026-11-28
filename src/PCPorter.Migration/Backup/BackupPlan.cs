namespace PCPorter.Migration.Backup;

/// <summary>Writes the walk of each root into backup.db as plan rows, in chunks (one transaction each).</summary>
public static class BackupPlan
{
    public const int Chunk = 2000;

    /// <returns>The keys (item id, rel_path) of every row written, so a top-up can tell which old rows are gone.</returns>
    public static HashSet<(string ItemId, string RelPath)> Write(BackupStore store, FileEnumerator enumerator, IEnumerable<BackupRoot> roots, CancellationToken ct = default)
    {
        var seen = new HashSet<(string, string)>();
        var chunk = new List<BackupEntry>(Chunk);
        foreach (var root in roots)
            foreach (var entry in enumerator.Enumerate(root, ct))
            {
                seen.Add((entry.ItemId, entry.RelPath));
                chunk.Add(entry);
                if (chunk.Count == Chunk) { store.UpsertPlanned(chunk); chunk.Clear(); }
            }
        if (chunk.Count > 0) store.UpsertPlanned(chunk);
        return seen;
    }
}
