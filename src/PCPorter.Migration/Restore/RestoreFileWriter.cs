using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>
/// Writes one backed-up file to the new PC (plan 7.1, 8 "File ownership", task 3.9), on the run's dedicated writer
/// thread (<see cref="RestorePrivilege"/>): only to the destination the review planned (worked out again here), and
/// what is there decides: the same file -> nothing to do; a different one -> both are kept, the old PC's copy as
/// "name (old PC).ext". The new file takes its folder's permissions (it is created there), its owner is the paired
/// account, and its Mark of the Web (Zone.Identifier, zone 3 or higher, from the sidecar) is put back on NTFS. The old
/// ACL in the sidecar is only noted for the report.
/// </summary>
public static partial class RestoreFileWriter
{
    public const string OwnerNotSet = "The file was restored, but its owner could not be set to the new account";

    static readonly ConditionalWeakTable<IBackupReader, Dictionary<(string, string), BackupEntry>> Rows = [];

    [GeneratedRegex(@"^\s*ZoneId\s*=\s*(\d+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)] private static partial Regex ZoneId();

    public static ActionResult Write(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var step = ItemJson.Read<RestorePreviews.FileStepJson>(action.Json);
        var rows = Rows.GetValue(context.Backup, b => b.Entries(status: EntryStatus.Copied).Where(e => e.Kind == EntryKind.File).ToDictionary(e => (e.ItemId, e.RelPath)));
        if (!rows.TryGetValue((step.Item, step.From), out var entry)) return ActionResult.Failed("The backup does not hold this file any more.");
        var (to, why) = RestorePreviews.TargetOf(context, entry.RelPath);
        if (to is null) return ActionResult.Failed(why ?? "It has no place on this PC.");
        if (!string.Equals(to, step.To, StringComparison.OrdinalIgnoreCase)) return ActionResult.Failed("Where it goes changed since the review; review again.");

        var notes = new List<string>();
        var dest = to;
        for (int n = 1; ; n++)
        {
            ct.ThrowIfCancellationRequested();
            var conflict = RestorePreviews.Conflict(context, dest, entry);
            if (conflict == FileConflict.Identical) return new ActionResult(true, null, null) { Notes = [$"Already on this PC ({dest})."] };
            if (conflict == FileConflict.None) break;
            dest = Path.Combine(Path.GetDirectoryName(to)!, RestorePreviews.KeepBoth(to, n));
        }
        if (dest != to) notes.Add($"A different file was there; both are kept, this one as \"{Path.GetFileName(dest)}\".");
        using (var s = context.Backup.OpenEntry(entry)) context.Target.WriteFile(dest, s);

        try { context.Target.SetOwner(dest, OwnerFor(context, entry.RelPath)); }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or IOException) { notes.Add($"{OwnerNotSet}: {e.Message}"); }

        if (entry.HasSidecar && Sidecar(context, entry) is { } meta)
        {
            if (meta.Streams.FirstOrDefault(x => x.Name.Equals("Zone.Identifier", StringComparison.OrdinalIgnoreCase)) is { Data: { } zone } && Zone(zone) >= 3)
            {
                try { context.Target.SetZoneIdentifier(dest, zone); }
                catch (NotSupportedException) { notes.Add("This drive cannot keep the mark that it was downloaded from the internet."); }
            }
            if (meta.Sddl is not null) notes.Add("It had its own permissions on the old PC (listed in the report); here it takes its folder's permissions.");
        }
        return new ActionResult(true, null, null) { Notes = notes };
    }

    /// <summary>The paired account for a user's file; the signed-in user for the rest (Public, other drives, a folder of an unpaired user).</summary>
    static string OwnerFor(RestoreContext context, string relPath) =>
        context.Pairs.FirstOrDefault(p => p.Mode == PairMode.Pair && relPath.StartsWith(p.Prefix + "\\", StringComparison.OrdinalIgnoreCase))?.Account?.Sid
        ?? context.Target.UserSid;

    static FileMetadata? Sidecar(RestoreContext context, BackupEntry e)
    {
        try
        {
            using var s = context.Backup.OpenStored(Path.Combine(BackupLayout.MetaFolder, e.ItemId, e.StoredRelPath + Sidecars.Extension));
            return Sidecars.Read(s);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return null; }
    }

    /// <summary>The zone in a Zone.Identifier stream ("[ZoneTransfer] ZoneId=3"); 0 when it has none.</summary>
    internal static int Zone(byte[] stream)
    {
        var text = Encoding.UTF8.GetString(stream);
        return ZoneId().Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var z) ? z : 0;
    }
}
