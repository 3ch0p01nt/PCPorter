using System.Text.Json;
using System.Text.Json.Serialization;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>One line of the review tree (a step the restore would take), ticked or not by the safe defaults.</summary>
/// <param name="Locked">Cannot be ticked (checklist only, blocked by Defender, another account's move...).</param>
public sealed record ReviewEntry(string Key, string Label, bool Selected, bool Locked, long? Bytes, FileConflict Conflict, string? Reason, string Json);

public sealed record ReviewGroup(string Key, string Label, IReadOnlyList<ReviewEntry> Entries)
{
    public long Bytes => Entries.Sum(e => e.Bytes ?? 0);
    public int Ticked => Entries.Count(e => e.Selected);
}

/// <param name="Error">The item's preview failed (its payload could not be read); the rest of the review stands.</param>
public sealed record ReviewItem(string Id, string? Category, IReadOnlyList<ReviewGroup> Groups, string? Error)
{
    public long Bytes => Groups.Sum(g => g.Bytes);
}

/// <summary>
/// The review (plan 4.3 step 5, task 3.5): a dry run of every item's <see cref="IRestorePreview.Preview"/> as a tree,
/// item &gt; group &gt; entry, with the safe defaults ticked, sizes, file conflicts and the reasons. Building it only
/// reads the new PC (hard rule 9); <see cref="ToJson"/> is what <c>pcporter restore --plan-only</c> prints.
/// </summary>
public sealed record RestoreReview(IReadOnlyList<ReviewItem> Items, IReadOnlyList<UserPair> Pairs, PreScanResult? Scan)
{
    public static RestoreReview Build(IEnumerable<IRestorePreview> items, RestoreContext context, PreScanResult? scan = null, CancellationToken ct = default)
    {
        var list = new List<ReviewItem>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var category = (item as IBackupItem)?.Category.ToString().ToLowerInvariant();
            try
            {
                var actions = item.Preview(context, ct);
                var groups = actions.GroupBy(a => a.Group, StringComparer.Ordinal)
                    .Select(g => new ReviewGroup(g.Key, g.First().GroupLabel ?? g.Key,
                        g.Select(a => new ReviewEntry(a.Key, a.Label, a.Selected && !a.Locked, a.Locked, a.Bytes, a.Conflict, a.Reason, a.Json)).ToList()))
                    .ToList();
                list.Add(new ReviewItem(item.Id, category, groups, null));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
            {
                list.Add(new ReviewItem(item.Id, category, [], e.Message));
            }
        }
        return new RestoreReview(list, context.Pairs, scan);
    }

    static readonly JsonSerializerOptions JsonOptions = new(ItemJson.Options) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The review as JSON (<c>--plan-only</c>): pairs, the pre-scan, and per item its groups and entries.</summary>
    public string ToJson() => JsonSerializer.Serialize(new
    {
        format = 1,
        scan = Scan is null ? null : new { state = Scan.State, message = Scan.Message, ownScanConfirmed = Scan.OwnScanConfirmed, findings = Scan.Findings },
        pairs = Pairs.Select(p => new
        {
            oldUser = p.Old.Name, oldSid = p.Old.OldSid, mode = p.Mode, account = p.Account?.Name, accountSid = p.Account?.Sid, folderRoot = p.FolderRoot, why = p.Why,
            folders = p.Folders.Select(f => new { f.OldName, path = f.Effective, f.InOneDrive, f.Bytes, f.CloudFree, f.Choice, f.Warning, f.Note }),
        }),
        items = Items.Select(i => new
        {
            id = i.Id, category = i.Category, bytes = i.Bytes, error = i.Error,
            groups = i.Groups.Select(g => new
            {
                key = g.Key, label = g.Label, bytes = g.Bytes, ticked = g.Ticked,
                entries = g.Entries.Select(e => new
                {
                    key = e.Key, label = e.Label, selected = e.Selected, locked = e.Locked, bytes = e.Bytes,
                    conflict = e.Conflict == FileConflict.None ? (FileConflict?)null : e.Conflict, reason = e.Reason,
                }),
            }),
        }),
    }, JsonOptions).Replace("\r\n", "\n");
}

/// <summary>
/// <c>pcporter restore --from &lt;backup&gt; --plan-only</c> (plan 11): opens nothing for writing, pairs the users by the
/// default rules, builds the review and returns it as JSON. Nothing is written to the new PC.
/// </summary>
public static class RestorePlanOnly
{
    public static RestoreReview Review(IBackupReader backup, ITargetSystem target, IReadOnlyList<NewPcAccount> accounts, IEnumerable<IRestorePreview> items,
        PreScanResult? scan = null, ICloudSpace? cloud = null, CancellationToken ct = default)
    {
        var pairs = UserPairing.Default(backup, accounts, target, cloud);
        var context = new RestoreContext(backup, target)
        {
            Pairs = pairs,
            Blocked = scan?.Blocked(backup) ?? new HashSet<(string, string)>(),
        };
        return RestoreReview.Build(items, context, scan, ct);
    }
}
