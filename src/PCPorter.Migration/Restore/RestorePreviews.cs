using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>Where a backed-up file goes and what is already there: shared by the items' previews (task 3.5). Reads only.</summary>
public static class RestorePreviews
{
    public const string FromOldPc = UserPairing.FromOldPc;

    /// <summary>
    /// The new PC's path for a backup row's relative path (plan 7.1): a user's profile through the pairing, the Public
    /// folder as it is, data folders of the old C: drive at the same place, another drive's data on the same letter when
    /// the new PC has that drive (and the backup is not read from it), else under C:\From old PC\&lt;letter&gt;.
    /// Null with the reason when it is not restored now.
    /// </summary>
    public static (string? Path, string? Why) TargetOf(RestoreContext context, string relPath)
    {
        var parts = relPath.Split('\\', 3);
        if (parts.Length < 3) return (null, "Not part of a user's folder or a drive.");
        string? path = null, why = null;
        if (parts[0].Equals("users", StringComparison.OrdinalIgnoreCase))
        {
            if (parts[1].Equals("Public", StringComparison.OrdinalIgnoreCase)) path = @"C:\Users\Public\" + parts[2];
            else if (context.Pairs.FirstOrDefault(p => relPath.StartsWith(p.Prefix + "\\", StringComparison.OrdinalIgnoreCase)) is not { } pair)
                why = "No account of this PC is paired with this old user.";
            else if ((path = pair.TargetFor(relPath)) is null) why = pair.Why;
        }
        else if (parts[0].Equals("drives", StringComparison.OrdinalIgnoreCase) && parts[1].Length == 1 && char.IsAsciiLetter(parts[1][0]))
        {
            var letter = char.ToUpperInvariant(parts[1][0]);
            path = letter == 'C' ? @"C:\" + parts[2]
                : letter != BackupDrive(context) && context.Target.DriveExists(letter) ? $@"{letter}:\{parts[2]}"
                : $@"C:\{FromOldPc}\{letter}\{parts[2]}";
        }
        else why = "Not part of a user's folder or a drive.";
        if (path is null) return (null, why);
        try { return (TargetRules.CheckFile(path), null); }
        catch (TargetRefusedException e) { return (null, e.Message); }
    }

    /// <summary>The drive the backup is read from (the backup drive, or the old disk plugged in): never a destination.</summary>
    static char? BackupDrive(RestoreContext context) =>
        context.Backup.ScanRoot is { Length: >= 2 } root && root[1] == ':' && char.IsAsciiLetter(root[0]) ? char.ToUpperInvariant(root[0]) : null;

    /// <summary>What is at <paramref name="path"/> on the new PC compared with the backed-up file (plan 1.1 "file conflicts").</summary>
    public static FileConflict Conflict(RestoreContext context, string path, BackupEntry entry)
    {
        if (!context.Target.FileExists(path)) return FileConflict.None;
        string theirs;
        using (var s = context.Target.OpenRead(path))
        {
            if (s.CanSeek && s.Length != entry.Size) return FileConflict.Different;
            theirs = FileHasher.Hash(s);
        }
        string mine;
        if (entry.HashXx3 is { } h) mine = h;
        else using (var s = context.Backup.OpenEntry(entry)) mine = FileHasher.Hash(s);        // read straight from an old drive: no hash yet
        return string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase) ? FileConflict.Identical : FileConflict.Different;
    }

    /// <summary>
    /// "C:\x\report.docx" -> "report (old PC).docx": the name the old PC's copy gets when both are kept; with
    /// <paramref name="n"/> 2 or more (that name is taken too) "report (old PC 2).docx".
    /// </summary>
    public static string KeepBoth(string path, int n = 1) =>
        Path.GetFileNameWithoutExtension(path) + (n <= 1 ? " (old PC)" : $" (old PC {n})") + Path.GetExtension(path);

    /// <summary>A copied file as a review step, with its conflict and the reason.</summary>
    public static RestoreAction FileStep(RestoreContext context, string itemId, BackupEntry e, string group, string groupLabel)
    {
        var a = new RestoreAction(itemId, e.RelPath, e.RelPath, ItemJson.Write(new FileStepJson(e.ItemId, e.RelPath, null)), true)
        {
            Group = group, GroupLabel = groupLabel, Bytes = e.Size,
        };
        if (context.Blocked.Contains((e.ItemId, e.RelPath)))
            return a with { Selected = false, Locked = true, Reason = "Microsoft Defender found a threat in it; it is not restored." };
        if (context.Finishing && !context.Pairs.Any(p => p.Mode == PairMode.Pair && e.RelPath.StartsWith(p.Prefix + "\\", StringComparison.OrdinalIgnoreCase)))
            return a with { Selected = false, Locked = true, Reason = Settings.SettingsItem.ForThePc };      // Public, other drives, other users
        var (to, why) = TargetOf(context, e.RelPath);
        if (to is null) return a with { Selected = false, Locked = true, Reason = why };
        a = a with { Label = to, Json = ItemJson.Write(new FileStepJson(e.ItemId, e.RelPath, to)) };
        return Conflict(context, to, e) switch
        {
            FileConflict.Identical => a with { Selected = false, Conflict = FileConflict.Identical, Reason = "Already on this PC (the same file)." },
            FileConflict.Different => a with { Conflict = FileConflict.Different, Reason = $"A different file is there: both are kept, the old PC's copy as \"{KeepBoth(to)}\"." },
            _ => a,
        };
    }

    /// <summary>The review group of a row: the user's top folder ("users\bob\Documents") or the drive folder.</summary>
    public static (string Key, string Label) GroupOf(string relPath)
    {
        var parts = relPath.Split('\\');
        if (parts.Length >= 4 && parts[0].Equals("users", StringComparison.OrdinalIgnoreCase))
            return (string.Join('\\', parts[..3]), $"{parts[1]}: {parts[2]}");
        if (parts.Length >= 3) return (string.Join('\\', parts[..2]), parts[0].Equals("users", StringComparison.OrdinalIgnoreCase) ? $"{parts[1]}: other files" : $"Drive {parts[1]}:");
        return (parts[0], parts[0]);
    }

    /// <summary>The pair of an old user (by SID, else by name); null when none.</summary>
    public static UserPair? PairOf(RestoreContext context, string? oldSid, string? oldName) =>
        context.Pairs.FirstOrDefault(p => oldSid is not null && p.Old.OldSid.Equals(oldSid, StringComparison.OrdinalIgnoreCase))
        ?? context.Pairs.FirstOrDefault(p => oldName is not null && p.Old.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a user's settings can be applied now: only for the old user paired with the signed-in account. Other
    /// pairs are applied by Finish my move (no loading of another user's hive, plan 7.4).
    /// </summary>
    public static (bool Now, string? Why) SettingsFor(RestoreContext context, string? oldSid, string? oldName) => PairOf(context, oldSid, oldName) switch
    {
        { Mode: PairMode.Pair } => (true, null),
        { Mode: PairMode.FinishMyMove, Account: { } a } => (false, $"Applied when {a.Name} signs in and opens PCPorter (Finish my move)."),
        { Mode: PairMode.Folder } => (false, "This old user is restored into a folder: their settings are not applied to the account signed in now."),
        { Mode: PairMode.Skip } => (false, "This old user is not restored."),
        _ => (false, "No account of this PC is paired with this old user."),
    };

    /// <summary>A file step's JSON: the backup row (item, original relative path) and where the review sends it.</summary>
    internal sealed record FileStepJson(string Item, string From, string? To);
}
