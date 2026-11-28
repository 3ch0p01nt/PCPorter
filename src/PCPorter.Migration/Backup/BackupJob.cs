namespace PCPorter.Migration.Backup;

/// <summary>What a backup item (Phase 2: apps, settings, secrets, browsers) gets after the file copy.</summary>
/// <param name="Store">backup.db, open for writing (payloads, extra rows).</param>
public sealed record BackupItemContext(BackupStore Store, string BackupFolder, BackupSource Source);

/// <summary>
/// The seam for Phase 2 items (plan 5.1: "items' Backup" runs after the files). IMigrationItem (task 2.1) implements it.
/// </summary>
public interface IBackupItem
{
    string Id { get; }
    void Backup(BackupItemContext context, CancellationToken ct);
}

public sealed record ItemOutcome(string Id, bool Ok, string? Error);

/// <summary>Null <see cref="Run"/>: the pre-flight refused (see its findings).</summary>
public sealed record BackupJobResult(PreflightResult Preflight, BackupRunResult? Run, IReadOnlyList<ItemOutcome> Items)
{
    /// <summary>Everything ran: pre-flight passed, the run was not paused or cancelled, verify found nothing, every item worked.</summary>
    public bool Complete => Run is { Pause: null, Cancelled: false, Failed: 0 } r && r.Verify?.Ok != false && Items.All(i => i.Ok);
}

/// <summary>
/// One whole backup (plan 5.1): pre-flight, then the file run confined to the source (old drive, image), then each item's
/// Backup, then the run facts in backup.db's meta table. What the app's wizard (6.2), the CLI (6.4) and Gate 1 call.
/// </summary>
public static class BackupJob
{
    public static BackupJobResult Run(BackupSource source, PreflightInput preflight, IReadOnlyList<IBackupItem>? items = null,
        Func<BackupRunOptions, BackupRunOptions>? configure = null, CancellationToken ct = default)
    {
        var check = Preflight.Check(preflight);
        if (!check.CanStart) return new BackupJobResult(check, null, []);

        var options = new BackupRunOptions
        {
            BackupFolder = preflight.BackupFolder,
            Roots = source.Roots,
            Source = source.Reader,
            Probe = preflight.Probe,
            ImportantFirst = check.ImportantFirst,
        };
        options = configure?.Invoke(options) ?? options;

        var started = options.Time.GetUtcNow();
        BackupRunResult run;
        using (source.Confine()) run = new BackupRun(options).Run(ct);

        var outcomes = new List<ItemOutcome>();
        using var store = BackupStore.Open(BackupLayout.Db(options.BackupFolder), options.Time);
        if (run is { Pause: null, Cancelled: false })
        {
            using var confine = source.Confine();
            foreach (var item in items ?? [])
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    item.Backup(new BackupItemContext(store, options.BackupFolder, source), ct);
                    outcomes.Add(new ItemOutcome(item.Id, true, null));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    outcomes.Add(new ItemOutcome(item.Id, false, e.Message));
                }
            }
        }
        store.SetMeta("pcporter_version", Core.AppInfo.Version);
        store.SetMeta("source_kind", source.Kind.ToString().ToLowerInvariant());
        store.SetMeta("last_run_started_utc", started.UtcDateTime.ToString("O"));
        store.SetMeta("last_run_finished_utc", options.Time.GetUtcNow().UtcDateTime.ToString("O"));
        store.SetMeta("last_run_state", run.Cancelled ? "cancelled" : run.Pause is not null ? "paused" : "done");
        return new BackupJobResult(check, run, outcomes);
    }
}
