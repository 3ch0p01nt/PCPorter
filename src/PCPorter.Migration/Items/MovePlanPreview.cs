using PCPorter.Collectors.Health;
using PCPorter.Core.Drives;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Items;

/// <summary>A user whose files move, and how much.</summary>
public sealed record PreviewUser(string Name, string Folder, long Bytes);

/// <param name="Probably">Matched to winget by name only: shown, unticked unless the owner ticks it.</param>
public sealed record PreviewApp(string Name, AppPlan Plan, bool Selected, bool Probably, string? Reason);

/// <summary>What is left out and why, with its size.</summary>
/// <param name="Category">caches, cloud, app-data, rebuildable, windows, secrets, app-rule, quarantine, other.</param>
public sealed record PreviewSkip(string Category, string What, long Bytes, string Reason);

public sealed record PreviewDisk(string? Name, string? MediaType, string? Health, int? WearPercent);

/// <summary>
/// The move plan preview (plan 4.1 step 3, gap #2/#4): who and what moves with sizes, the apps (name matches marked
/// "probably"), what is left out and why with sizes (caches, cloud-only, quarantine...), the old disk's health, an
/// estimated time and whether it fits on the backup drive (sizes rounded up to its cluster size).
/// </summary>
/// <param name="Items">Every item's inventory (the review tree), by item id.</param>
/// <param name="RequiredBytes">On the backup drive, cluster-aware, with 5% to spare and room for PCPorter's own files; null when the drive could not be read.</param>
public sealed record MovePlanPreview(IReadOnlyList<PreviewUser> Users, long Bytes, IReadOnlyList<PreviewApp> Apps, IReadOnlyList<PreviewSkip> Skipped,
    IReadOnlyList<PreviewDisk> OldDisks, TimeSpan EstimatedTime, long? RequiredBytes, long? FreeBytes, bool? Fits,
    IReadOnlyDictionary<string, IReadOnlyList<PlanEntry>> Items, IReadOnlyList<string> Notes)
{
    /// <summary>A USB 3 hard disk's sustained write speed: the estimate when nothing better is known.</summary>
    public const double DefaultBytesPerSecond = 80e6;
    /// <summary>Per file: open, hash, close, database row.</summary>
    static readonly TimeSpan PerFile = TimeSpan.FromMilliseconds(2);

    /// <summary>Every item's Inventory on the source, read-only, confined to the old drive (what the review shows before anything is copied).</summary>
    public static IReadOnlyList<(IBackupItem Item, IReadOnlyList<PlanEntry> Entries)> Inventory(BackupSource source, IReadOnlyList<IBackupItem> items,
        string backupFolder, RuleSet? rules = null, string? workFolder = null, CancellationToken ct = default)
    {
        rules ??= RuleSet.Default();
        var context = new BackupContext(source.OldPc, source, backupFolder, rules, new ExcludeRules(rules), TimeProvider.System);
        if (workFolder is not null) context = context with { WorkFolder = workFolder };
        var list = new List<(IBackupItem, IReadOnlyList<PlanEntry>)>();
        using (source.Confine())
            foreach (var item in new ItemRegistry(items).Items)
                list.Add((item, item.Inventory(context, ct)));
        return list;
    }

    /// <param name="oldDisks">The old PC's disks (running old PC: its own; old drive: the attached disk), from the PC profile.</param>
    /// <param name="target">The backup drive's free space (null: unknown).</param>
    public static MovePlanPreview Build(IReadOnlyList<(IBackupItem Item, IReadOnlyList<PlanEntry> Entries)> inventories, IReadOnlyList<PhysicalDiskInfo>? oldDisks = null,
        VolumeFacts? target = null, double bytesPerSecond = DefaultBytesPerSecond)
    {
        var files = inventories.FirstOrDefault(i => i.Item.Id == MigrationIds.Files).Entries ?? [];
        var users = files.Where(e => e.Key.StartsWith(FilesItem.ProfileKey, StringComparison.Ordinal))
            .Select(e => new PreviewUser(e.Label[(e.Label.LastIndexOf('\\') + 1)..], e.Label, e.Bytes ?? 0)).ToList();
        long bytes = files.Where(e => e.Key.StartsWith(FilesItem.RootKey, StringComparison.Ordinal)).Sum(e => e.Bytes ?? 0);
        int count = files.Where(e => e.Key.StartsWith(FilesItem.RootKey, StringComparison.Ordinal)).Sum(e => e.Count ?? 0);

        var apps = inventories.Select(i => i.Item).OfType<AppsItem>().FirstOrDefault()?.Planned ?? [];
        var previewApps = apps.Where(a => a.Plan != AppPlan.Skip)
            .Select(a => new PreviewApp(a.Name, a.Plan, a.Selected, a.Winget is { Reliable: false }, a.Reason)).ToList();

        var skipped = files.Where(e => e.Key.StartsWith(FilesItem.SkipKey, StringComparison.Ordinal))
            .Select(e => new PreviewSkip(FilesItem.SkipCategory(e), e.Label, e.Bytes ?? 0, e.Note ?? ""))
            .OrderBy(s => s.Category, StringComparer.Ordinal).ThenByDescending(s => s.Bytes).ThenBy(s => s.What, StringComparer.OrdinalIgnoreCase).ToList();

        var notes = new List<string>();
        long? required = files.FirstOrDefault(e => e.Key == FilesItem.SpaceKey)?.Bytes is { } onDisk ? TargetDrive.Required(onDisk) : null;
        bool? fits = required is { } r && target is { } t ? r <= t.FreeBytes : null;
        if (fits == false) notes.Add($"The backup needs about {SaveDrive.Size(required!.Value)} but the backup drive has {SaveDrive.Size(target!.FreeBytes)} free.");
        if (skipped.Any(s => s.Category == "quarantine"))
            notes.Add("Programs, scripts, macro documents and disk images are kept out (quarantine); files that only look like pictures or documents are found during the copy.");
        var disks = (oldDisks ?? []).Select(d => new PreviewDisk(d.Name, d.MediaType, d.Health, d.WearPercent)).ToList();
        if (disks.Any(d => d.Health is { } h && !h.Equals("Healthy", StringComparison.OrdinalIgnoreCase)))
            notes.Add("The old disk reports a problem: copy the important folders first and do not use the old PC for anything else meanwhile.");

        var time = TimeSpan.FromSeconds(bytes / Math.Max(1, bytesPerSecond)) + PerFile * count;
        return new MovePlanPreview(users, bytes, previewApps, skipped, disks, time, required, target?.FreeBytes, fits,
            inventories.ToDictionary(i => i.Item.Id, i => i.Entries, StringComparer.Ordinal), notes);
    }
}
