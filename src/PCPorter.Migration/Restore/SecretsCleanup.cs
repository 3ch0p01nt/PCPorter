namespace PCPorter.Migration.Restore;

/// <summary>What "Delete the secrets" removes (shown to the owner before, plan 7.8).</summary>
/// <param name="BackupFiles">Everything in the backup's secrets\ folder (Wi-Fi profiles, password exports, keys, PFX files and their passwords, VPN phone books).</param>
/// <param name="UndoCopies">The undo store's copies of secrets the restore replaced (marked ".secret").</param>
/// <param name="TempFiles">Password exports a crashed import left in PCPorter's temporary folder.</param>
/// <param name="UndoLost">How many changes undo can then no longer take back (the secrets they replaced are gone).</param>
public sealed record SecretsCleanupPlan(IReadOnlyList<string> BackupFiles, IReadOnlyList<string> UndoCopies, IReadOnlyList<string> TempFiles, long Bytes, int UndoLost)
{
    public int Count => BackupFiles.Count + UndoCopies.Count + TempFiles.Count;
}

/// <param name="Failures">What could not be deleted (in use, refused), in plain words; the rest is gone.</param>
public sealed record SecretsCleanupResult(int Deleted, IReadOnlyList<string> Failures);

/// <summary>
/// The secrets folder deletion step (plan 7.8, task 4.9), after the restore: the backup's secrets\ folder (on the USB
/// drive, often exFAT, which has no permissions), the marked undo copies of the secrets the restore replaced, and any
/// password export left in the temporary import folder. Each file is overwritten with zeros and deleted (never to the
/// Recycle Bin); links are removed without following them. The journal rows whose undo copy is deleted are settled:
/// undo leaves those files as the restore wrote them, and says so beforehand (<see cref="SecretsCleanupPlan.UndoLost"/>).
/// The journal itself holds no secret (only paths and copy names), and neither do the reports. backup.db marks the
/// secrets' rows deleted, so verify and the reports say "deleted after restore" instead of "missing".
/// </summary>
public static class SecretsCleanup
{
    /// <param name="backupFolder">The backup (its secrets\ folder is deleted); null for a direct restore from an old drive (nothing of it is touched).</param>
    /// <param name="backupId">The runs of this backup whose secret undo copies go.</param>
    public static SecretsCleanupPlan Plan(string? backupFolder, RestorePaths paths, string backupId, PasswordImports? imports)
    {
        List<string> backup = backupFolder is null ? [] : Files(Path.Combine(backupFolder, MigrationIds.Secrets));
        var copies = new List<string>();
        int lost = 0;
        foreach (var run in Runs(paths, backupId))
        {
            var undo = paths.UndoFolder(run);
            using var journal = RestoreJournal.Open(paths.RunFolder(run));
            foreach (var row in journal.Rows().Where(r => r.State is RowState.Pending or RowState.Done && IsSecretCopy(r.Step.Copy)))
            {
                lost++;
                var file = Path.Combine(undo, row.Step.Copy!);
                if (File.Exists(file)) copies.Add(file);
            }
            if (Directory.Exists(undo))
                copies.AddRange(Directory.EnumerateFiles(undo, "*" + UndoStore.SecretSuffix).Where(f => !copies.Contains(f, StringComparer.OrdinalIgnoreCase)));
        }
        List<string> temp = imports is null ? [] : Files(imports.Root);
        long bytes = backup.Concat(copies).Concat(temp).Sum(f => new FileInfo(f).Length);
        return new SecretsCleanupPlan(backup, copies, temp, bytes, lost);
    }

    public static SecretsCleanupResult Delete(string? backupFolder, RestorePaths paths, string backupId, PasswordImports? imports)
    {
        var plan = Plan(backupFolder, paths, backupId, imports);
        var failures = new List<string>();
        int deleted = 0;
        void Wipe(string file)
        {
            try { PasswordImports.WipeFile(file); deleted++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures.Add($"{file}: {e.Message}"); }
        }
        foreach (var f in plan.BackupFiles) Wipe(f);
        if (backupFolder is not null)
        {
            RemoveTree(Path.Combine(backupFolder, MigrationIds.Secrets), failures);
            MarkDeleted(backupFolder, failures);
        }

        foreach (var run in Runs(paths, backupId))
        {
            var undo = paths.UndoFolder(run);
            using var journal = RestoreJournal.Open(paths.RunFolder(run));
            foreach (var row in journal.Rows().Where(r => r.State is RowState.Pending or RowState.Done && IsSecretCopy(r.Step.Copy)))
            {
                var file = Path.Combine(undo, row.Step.Copy!);
                if (File.Exists(file)) Wipe(file);
                if (!File.Exists(file)) journal.Mark(row.Seq, RowState.Settled);               // undo leaves this change as it is
            }
            if (Directory.Exists(undo))
                foreach (var f in Directory.EnumerateFiles(undo, "*" + UndoStore.SecretSuffix)) Wipe(f);
        }
        if (imports is not null)
            try { deleted += imports.Sweep(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures.Add($"{imports.Root}: {e.Message}"); }
        return new SecretsCleanupResult(deleted, failures);
    }

    /// <summary>The note on a secret's backup.db row once it is gone, for verify and the reports.</summary>
    public const string DeletedNote = "Deleted after the restore (Delete the secrets).";
    /// <summary>backup.db meta: when the secrets were deleted (UTC, round-trip format).</summary>
    public const string DeletedMeta = "secrets_deleted_utc";

    /// <summary>
    /// Records in backup.db that the secrets are gone (rows marked deleted), so a later verify and the reports say
    /// "deleted after restore" instead of "missing". A backup.db that cannot be written (another run has it, the drive
    /// is read-only) is a failure in plain words; the files are gone either way.
    /// </summary>
    static void MarkDeleted(string backupFolder, List<string> failures)
    {
        var db = Backup.BackupLayout.Db(backupFolder);
        if (!File.Exists(db)) return;
        try
        {
            using var store = Backup.BackupStore.Open(db);
            store.MarkDeleted(MigrationIds.Secrets, DeletedNote);
            store.SetMeta(DeletedMeta, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            failures.Add($"{db}: the backup could not record that the secrets are deleted ({e.Message}); a later check of the backup will list them as missing.");
        }
    }

    static bool IsSecretCopy(string? copy) => copy is not null && copy.EndsWith(UndoStore.SecretSuffix, StringComparison.Ordinal);

    static IEnumerable<string> Runs(RestorePaths paths, string backupId) =>
        RestoreRuns.All(paths).Where(r => r.BackupId == backupId).Select(r => r.RunId);

    /// <summary>The files under a folder, without going through links.</summary>
    static List<string> Files(string root)
    {
        var list = new List<string>();
        if (!Directory.Exists(root)) return list;
        var stack = new Stack<string>([root]);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var f in Directory.EnumerateFiles(dir)) list.Add(f);
            foreach (var d in Directory.EnumerateDirectories(dir))
                if (!new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push(d);
        }
        return list.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void RemoveTree(string root, List<string> failures)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
            {
                var info = new DirectoryInfo(d);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) info.Delete();          // the link only
                else RemoveTree(d, failures);
            }
            foreach (var f in Directory.EnumerateFiles(root)) PasswordImports.WipeFile(f);
            Directory.Delete(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures.Add($"{root}: {e.Message}"); }
    }
}
