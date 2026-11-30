using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>
/// Writes one backed-up file to the new PC (plan 7.1, 8 "File ownership", tasks 3.9 and 4.1), on the run's dedicated
/// writer thread (<see cref="RestorePrivilege"/>): only to the destination the review planned (worked out again here),
/// and what is there decides: the same file -> nothing to do; a different one -> both are kept, the old PC's copy as
/// "name (old PC).ext". The new file takes its folder's permissions (it is created there), its owner is the paired
/// account, its Mark of the Web (Zone.Identifier, zone 3 or higher, from the sidecar) is put back on NTFS, and it gets
/// the old PC's creation and last-write times from backup.db. The old ACL in the sidecar is only noted for the report.
/// An opted-in quarantined program (<see cref="WriteOptedIn"/>) goes the same way, only with an allowed verdict.
/// </summary>
public static partial class RestoreFileWriter
{
    public const string OwnerNotSet = "The file was restored, but its owner could not be set to the new account";
    public const string TimesNotSet = "The file was restored, but its dates could not be set to the old PC's";

    /// <summary>An opted-in program is read into memory once (its SHA-256 checked on exactly the bytes written): at most this size.</summary>
    public const long MaxProgramBytes = 512L << 20;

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
        return Place(context, to, entry.RelPath, entry.Times, () => context.Backup.OpenEntry(entry), dest => RestorePreviews.Conflict(context, dest, entry),
            entry.HasSidecar ? () => Sidecar(context, entry) : null, ct);
    }

    /// <summary>
    /// An opted-in quarantined program (plan 6, hard rule 5): only when the backup still lists it as opted in, its
    /// verdict (<see cref="RestoreContext.OptIns"/>) allows it, it belongs to a backed-up folder with a place on this PC,
    /// and the bytes read now have the SHA-256 that was checked. Otherwise nothing is written.
    /// </summary>
    public static ActionResult WriteOptedIn(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var asked = ItemJson.Read<QuarantineRow>(action.Json);
        var row = context.Backup.Quarantine().FirstOrDefault(q => q.OptedIn && Same(q, asked));
        if (row is null) return ActionResult.Failed("The backup does not list this program as opted back in.");
        var verdict = context.OptIns.FirstOrDefault(v => Same(v.Row, row));
        if (verdict is null) return ActionResult.Failed("Its online signature check and Defender result are missing; it is not restored.");
        if (!verdict.Allowed) return ActionResult.Failed(verdict.Why);
        var entry = context.Backup.Entries().FirstOrDefault(e => e.Kind == EntryKind.File && e.ItemId == MigrationIds.Files
                                                                 && string.Equals(e.SourcePath, row.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return ActionResult.Failed("It is not part of a backed-up folder, so it has no place on this PC.");
        var (to, why) = RestorePreviews.TargetOf(context, entry.RelPath);
        if (to is null) return ActionResult.Failed(why ?? "It has no place on this PC.");
        if (row.Size > MaxProgramBytes) return ActionResult.Failed($"It is larger than {MaxProgramBytes >> 20} MB; copy it by hand after checking it.");

        byte[] bytes;
        using (var s = context.Backup.OpenQuarantined(row))
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int n;
            while ((n = s.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (ms.Length + n > MaxProgramBytes) return ActionResult.Failed("It is larger than the backup says; it is not restored.");
                ms.Write(buffer, 0, n);
            }
            bytes = ms.ToArray();
        }
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.Sha256)
            return ActionResult.Failed("It changed since it was checked; it is not restored.");
        return Place(context, to, entry.RelPath, entry.Times, () => new MemoryStream(bytes, writable: false), dest => Conflict(context, dest, bytes), null, ct);
    }

    static bool Same(QuarantineRow a, QuarantineRow b) =>
        string.Equals(a.SourcePath, b.SourcePath, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase);

    static FileConflict Conflict(RestoreContext context, string path, byte[] mine)
    {
        if (!context.Target.FileExists(path)) return FileConflict.None;
        using var s = context.Target.OpenRead(path);
        if (s.CanSeek && s.Length != mine.Length) return FileConflict.Different;
        return SHA256.HashData(s).AsSpan().SequenceEqual(SHA256.HashData(mine)) ? FileConflict.Identical : FileConflict.Different;
    }

    /// <summary>Conflicts (same: nothing; different: keep both), then the write, the owner, the Mark of the Web and the times.</summary>
    static ActionResult Place(RestoreContext context, string to, string relPath, FileTimes times, Func<Stream> open, Func<string, FileConflict> conflictAt,
        Func<FileMetadata?>? sidecar, CancellationToken ct)
    {
        var notes = new List<string>();
        var dest = to;
        for (int n = 1; ; n++)
        {
            ct.ThrowIfCancellationRequested();
            var conflict = conflictAt(dest);
            if (conflict == FileConflict.Identical) return new ActionResult(true, null, null) { Notes = [$"Already on this PC ({dest})."] };
            if (conflict == FileConflict.None) break;
            dest = Path.Combine(Path.GetDirectoryName(to)!, RestorePreviews.KeepBoth(to, n));
        }
        if (dest != to) notes.Add($"A different file was there; both are kept, this one as \"{Path.GetFileName(dest)}\".");
        using (var s = open()) context.Target.WriteFile(dest, s);

        try { context.Target.SetOwner(dest, OwnerFor(context, relPath)); }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or IOException) { notes.Add($"{OwnerNotSet}: {e.Message}"); }

        if (sidecar?.Invoke() is { } meta)
        {
            if (meta.Streams.FirstOrDefault(x => x.Name.Equals("Zone.Identifier", StringComparison.OrdinalIgnoreCase)) is { Data: { } zone } && Zone(zone) >= 3)
            {
                try { context.Target.SetZoneIdentifier(dest, zone); }
                catch (NotSupportedException) { notes.Add("This drive cannot keep the mark that it was downloaded from the internet."); }
            }
            if (meta.Sddl is not null) notes.Add("It had its own permissions on the old PC (listed in the report); here it takes its folder's permissions.");
        }

        // Last: writing the stream above changes the last-write time.
        if (times.ModifiedUtc.Year >= 1601)
        {
            try { context.Target.SetFileTimes(dest, times.CreatedUtc.Year >= 1601 ? times.CreatedUtc : times.ModifiedUtc, times.ModifiedUtc); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { notes.Add($"{TimesNotSet}: {e.Message}"); }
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
            if (context.Backup.Sidecar(e) is { } json) return Sidecars.Read(json);        // format 3 on: in backup.db
            using var s = context.Backup.OpenStored(Path.Combine(BackupLayout.MetaFolder, e.ItemId, e.StoredRelPath + Sidecars.Extension));
            return Sidecars.Read(s);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    /// <summary>The zone in a Zone.Identifier stream ("[ZoneTransfer] ZoneId=3"); 0 when it has none.</summary>
    internal static int Zone(byte[] stream)
    {
        var text = Encoding.UTF8.GetString(stream);
        return ZoneId().Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var z) ? z : 0;
    }
}
