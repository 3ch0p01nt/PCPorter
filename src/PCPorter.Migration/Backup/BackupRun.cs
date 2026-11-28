using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Backup;

/// <summary>What a backup run needs. Everything with a default is a seam for tests.</summary>
public sealed class BackupRunOptions
{
    /// <summary>The backup folder (the case folder on the backup drive); backup.db lives in it.</summary>
    public required string BackupFolder { get; init; }
    public required IReadOnlyList<BackupRoot> Roots { get; init; }
    /// <summary>Reads the old PC's files (the real one: <see cref="NoRecallSource"/>).</summary>
    public required ISourceReader Source { get; init; }
    public IFileTree Tree { get; init; } = Win32FileTree.Instance;
    public IFileWriter Writer { get; init; } = new FileSystemWriter();
    public ExcludeRules Excludes { get; init; } = new(RuleSet.BuiltIn());
    public CopyTuning Tuning { get; init; } = CopyTuning.Default;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>The wait between read retries (tests: none).</summary>
    public Action<TimeSpan, CancellationToken>? RetryWait { get; init; }
}

/// <summary>What a run did. <see cref="Pause"/>: it stopped for a reason the owner has to fix; the next run (or Continue) goes on.</summary>
public sealed record BackupRunResult(int Planned, int Copied, int Skipped, int Failed, long Bytes, int PartialsRemoved, int Gone, BackupPause? Pause, bool Cancelled);

/// <summary>
/// One backup run (plan 2026-11-28 section 5.1): remove what an interrupted run left, walk the roots into plan rows,
/// copy every planned file, then create the folders and set their times. Running it again resumes: rows already copied
/// and unchanged are kept, so a top-up copies only what changed; rows the walk no longer finds are marked as gone.
/// </summary>
public sealed class BackupRun(BackupRunOptions options)
{
    public const string GoneReason = "No longer on the old PC (deleted or moved since the last backup).";

    public BackupRunResult Run(CancellationToken ct = default)
    {
        Directory.CreateDirectory(options.BackupFolder);
        using var store = BackupStore.Open(BackupLayout.Db(options.BackupFolder), options.Time);
        int partials = BackupLayout.RemovePartials(options.BackupFolder);

        var seen = BackupPlan.Write(store, new FileEnumerator(options.Tree, options.Excludes), options.Roots, ct);
        int gone = MarkGone(store, seen);

        var planned = store.Entries(status: EntryStatus.Planned);
        var jobs = planned.Where(e => e.Kind == EntryKind.File).Select(e => new CopyJob(e, BackupLayout.PathOf(options.BackupFolder, e))).ToList();
        var copier = new ParallelCopier(options.Source, options.Writer, options.Tuning, options.RetryWait);
        CopyPassResult pass;
        try { pass = copier.Run(store, jobs, ct); }
        finally { store.Flush(); }
        if (pass.Pause is null && !pass.Cancelled) FinishFolders(store);
        return new BackupRunResult(jobs.Count, pass.Copied, pass.Skipped, pass.Failed, pass.Bytes, partials, gone, pass.Pause, pass.Cancelled);
    }

    /// <summary>Rows of an earlier run that this walk did not find (only for the roots walked now).</summary>
    int MarkGone(BackupStore store, HashSet<(string ItemId, string RelPath)> seen)
    {
        var prefixes = options.Roots.Select(r => r.RelPrefix.Trim('\\') + "\\").ToArray();
        int gone = 0;
        foreach (var e in store.Entries())
        {
            if (e.Status == EntryStatus.Skipped && e.Error == GoneReason) continue;
            if (seen.Contains((e.ItemId, e.RelPath)) || !prefixes.Any(p => e.RelPath.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            store.MarkSkipped(e.Id, GoneReason);
            gone++;
        }
        store.Flush();
        return gone;
    }

    /// <summary>Folders last: created (empty ones too) and their times set after their content was written.</summary>
    void FinishFolders(BackupStore store)
    {
        var dirs = store.Entries(status: EntryStatus.Planned).Where(e => e.Kind == EntryKind.Dir).OrderByDescending(e => e.StoredRelPath.Length).ToList();
        foreach (var d in dirs)
        {
            var path = Core.IO.LongPath.Prefix(Path.GetFullPath(BackupLayout.PathOf(options.BackupFolder, d)));
            try
            {
                Directory.CreateDirectory(path);
                Directory.SetCreationTimeUtc(path, d.Times.CreatedUtc);
                Directory.SetLastWriteTimeUtc(path, d.Times.ModifiedUtc);
                Directory.SetLastAccessTimeUtc(path, d.Times.AccessedUtc);
                store.MarkCopied(d.Id, "", 0, d.Times);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { store.MarkFailed(d.Id, $"The folder could not be made on the backup drive: {e.Message}"); }
        }
        store.Flush();
    }
}
