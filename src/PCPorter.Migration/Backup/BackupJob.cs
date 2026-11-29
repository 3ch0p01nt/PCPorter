using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Backup;

public sealed record ItemOutcome(string Id, bool Ok, string? Error)
{
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>Null <see cref="Run"/>: the pre-flight refused (see its findings).</summary>
public sealed record BackupJobResult(PreflightResult Preflight, BackupRunResult? Run, IReadOnlyList<ItemOutcome> Items)
{
    /// <summary>Everything ran: pre-flight passed, the run was not paused or cancelled, verify found nothing, every item worked.</summary>
    public bool Complete => Run is { Pause: null, Cancelled: false, Failed: 0 } r && r.Verify?.Ok != false && Items.All(i => i.Ok);

    /// <summary>The pages written into the backup folder (Backup.html and the manual path), and what could not be written.</summary>
    public Reports.BackupPagesResult? Pages { get; init; }
}

/// <summary>
/// One whole backup (plan 5.1): pre-flight, each item's Inventory (read-only), then the file run confined to the source
/// (old drive, image), then each item's Backup with its selection, then the run facts in backup.db's meta table. What
/// the app's wizard (6.2), the CLI (6.4) and Gate 1 call.
/// </summary>
public static class BackupJob
{
    /// <param name="rules">The app rules in force; the excludes and the items use the same set. Default: the built-in rules and game saves.</param>
    /// <param name="select">The owner's choice per item from its inventory (the wizard's selection tree); default: what is ticked by default.</param>
    /// <param name="workFolder">The case's private work folder (<see cref="BackupContext.WorkFolder"/>); default: the case's own.</param>
    public static BackupJobResult Run(BackupSource source, PreflightInput preflight, IReadOnlyList<IBackupItem>? items = null,
        Func<BackupRunOptions, BackupRunOptions>? configure = null, CancellationToken ct = default, RuleSet? rules = null,
        Func<IBackupItem, IReadOnlyList<PlanEntry>, IReadOnlyList<PlanEntry>>? select = null, string? workFolder = null)
    {
        var registry = new ItemRegistry(items ?? []);
        var check = Preflight.Check(preflight);
        if (!check.CanStart) return new BackupJobResult(check, null, []);

        rules ??= RuleSet.Default();
        var options = new BackupRunOptions
        {
            BackupFolder = preflight.BackupFolder,
            Roots = source.Roots,
            Source = source.Reader,
            Probe = preflight.Probe,
            ImportantFirst = check.ImportantFirst,
            Excludes = new ExcludeRules(rules),
        };
        options = configure?.Invoke(options) ?? options;
        var context = new BackupContext(source.OldPc, source, options.BackupFolder, rules, options.Excludes, options.Time);
        if (workFolder is not null) context = context with { WorkFolder = workFolder };

        var outcomes = new Dictionary<string, ItemOutcome>(StringComparer.Ordinal);
        var selections = new Dictionary<string, IReadOnlyList<PlanEntry>>(StringComparer.Ordinal);
        using (source.Confine())
            foreach (var item in registry.Items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var found = item.Inventory(context, ct);
                    selections[item.Id] = select?.Invoke(item, found) ?? found.Where(e => e.Selected).ToList();
                }
                catch (Exception e) when (IsItemFailure(e)) { outcomes[item.Id] = new ItemOutcome(item.Id, false, e.Message); }
            }

        var started = options.Time.GetUtcNow();
        BackupRunResult run;
        using (source.Confine()) run = new BackupRun(options).Run(ct);

        using (var store = BackupStore.Open(BackupLayout.Db(options.BackupFolder), options.Time))
        {
            if (run is { Pause: null, Cancelled: false })
            {
                using var confine = source.Confine();
                foreach (var item in registry.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    if (outcomes.ContainsKey(item.Id)) continue;          // its inventory failed
                    try
                    {
                        var result = item.Backup(context, store, selections[item.Id], ct);
                        outcomes[item.Id] = new ItemOutcome(item.Id, true, null) { Notes = result.Notes };
                    }
                    catch (Exception e) when (IsItemFailure(e)) { outcomes[item.Id] = new ItemOutcome(item.Id, false, e.Message); }
                }
            }
            store.SetMeta("pcporter_version", Core.AppInfo.Version);
            store.SetMeta("source_kind", source.Kind.ToString().ToLowerInvariant());
            store.SetMeta("last_run_started_utc", started.UtcDateTime.ToString("O"));
            store.SetMeta("last_run_finished_utc", options.Time.GetUtcNow().UtcDateTime.ToString("O"));
            store.SetMeta("last_run_state", run.Cancelled ? "cancelled" : run.Pause is not null ? "paused" : "done");
            if (run.Verify is { } v)
            {
                store.SetMeta(Reports.BackupReport.VerifyModeMeta, v.Mode.ToString().ToLowerInvariant());
                store.SetMeta(Reports.BackupReport.VerifyCheckedMeta, v.Checked.ToString(System.Globalization.CultureInfo.InvariantCulture));
                store.SetMeta(Reports.BackupReport.VerifyProblemsMeta, v.Problems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        var job = new BackupJobResult(check, run, registry.Items.Where(i => outcomes.ContainsKey(i.Id)).Select(i => outcomes[i.Id]).ToList());
        return job with { Pages = Reports.BackupPages.Write(options.BackupFolder, job, options.Time.GetUtcNow()) };
    }

    static bool IsItemFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException;
}
