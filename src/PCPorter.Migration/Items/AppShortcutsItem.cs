using System.Runtime.CompilerServices;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Quarantine;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Items;

/// <summary>
/// Shortcuts that start a program (design 2026-11-27 section 4, plan 8 "Order": shortcuts after the apps). The backup
/// copies .lnk files like any file; on restore the files item leaves out the ones that start a program, and this item
/// puts each back after the apps are installed, only when the program it starts is on the new PC (an app the run
/// reinstalled, or one the PC already had). A shortcut to an app that is not installed is not restored. It goes where
/// the files item would have put it, through the same writer (conflicts, owner, times).
/// </summary>
public sealed class AppShortcutsItem : IRestoreItem
{
    public const string ItemId = "shortcuts";
    const long MaxShortcutBytes = 1 << 20;

    static readonly ConditionalWeakTable<IBackupReader, Dictionary<string, string?>> Targets = [];

    public string Id => ItemId;
    public RestorePhase Phase => RestorePhase.Shortcuts;

    /// <summary>Where a backed-up shortcut points when it starts a program (.exe, .bat ...); null for any other file or shortcut.</summary>
    public static string? ProgramOf(IBackupReader backup, BackupEntry e)
    {
        if (e.Kind != EntryKind.File || !e.RelPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || e.Size > MaxShortcutBytes) return null;
        var cache = Targets.GetValue(backup, _ => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        var key = e.ItemId + "|" + e.RelPath;
        lock (cache)
        {
            if (cache.TryGetValue(key, out var known)) return known;
            string? target = null;
            try
            {
                using var s = backup.OpenEntry(e);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var lnk = new Lnk.LnkFile(ms.ToArray(), e.SourcePath, 1252);
                var t = string.IsNullOrWhiteSpace(lnk.LocalPath) ? lnk.CommonPath : lnk.LocalPath;
                if (!string.IsNullOrWhiteSpace(t) && QuarantineRules.Executable.Contains(Path.GetExtension(t.Trim().TrimEnd('.', ' ')))) target = t.Trim();
            }
            catch (Exception x) when (x is not OutOfMemoryException) { target = null; }       // not a readable shortcut: an ordinary file
            cache[key] = target;
            return target;
        }
    }

    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        var list = new List<RestoreAction>();
        foreach (var e in context.Backup.Entries(MigrationIds.Files, EntryStatus.Copied))
        {
            ct.ThrowIfCancellationRequested();
            if (ProgramOf(context.Backup, e) is not { } program) continue;
            var (group, label) = RestorePreviews.GroupOf(e.RelPath);
            var step = RestorePreviews.FileStep(context, Id, e, group, label);
            list.Add(step with
            {
                Json = ItemJson.Write(new ShortcutStep(ItemJson.Read<RestorePreviews.FileStepJson>(step.Json), program)),
                Reason = step.Locked || step.Conflict == FileConflict.Identical ? step.Reason : $"After the apps are installed, when {Path.GetFileName(program)} is on this PC.",
            });
        }
        return list;
    }

    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var step = ItemJson.Read<ShortcutStep>(action.Json);
        bool present;
        try { present = context.Target.FileExists(step.Program); }
        catch (TargetRefusedException) { present = false; }
        if (!present) return new ActionResult(true, null, null) { Notes = [$"Not restored: {step.Program} is not on this PC (the app was not installed)."] };
        return RestoreFileWriter.Write(context, action with { Json = ItemJson.Write(step.File) }, ct);
    }

    /// <summary>Nothing of its own: the run's journal takes the shortcut back.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    internal sealed record ShortcutStep(RestorePreviews.FileStepJson File, string Program);
}
