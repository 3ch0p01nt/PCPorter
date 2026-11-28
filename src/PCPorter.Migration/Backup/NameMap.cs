using System.Collections.Frozen;
using System.Text;

namespace PCPorter.Migration.Backup;

/// <summary>
/// Names the backup drive cannot hold (plan 2026-11-28 section 5.2): characters Win32 and exFAT refuse, a trailing dot or
/// space, and device names (CON, aux.txt). Such a name is stored under a safe one; the original stays in backup.db
/// (entries.rel_path) and comes back on restore, so the mapping only has to be unique, not reversible by itself.
/// </summary>
public static class NameMap
{
    public const string BadCharacterNote = "The name has a character the backup drive cannot hold.";
    public const string TrailingNote = "The name ends with a dot or a space, which Windows drops.";
    public const string ReservedNote = "Windows reserves this name for a device.";
    public const string CaseNote = "Another name in this folder differs only in upper and lower case.";

    static readonly FrozenSet<string> Reserved = FrozenSet.ToFrozenSet(
        new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }
            .Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" }))
            .Concat(["COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"]),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The name to store and why it differs (null: the name is used as it is).</summary>
    public static (string Name, string? Note) Safe(string name)
    {
        if (name.Length == 0) return ("_", BadCharacterNote);
        string? note = null;
        var sb = new StringBuilder(name.Length + 1);
        foreach (var c in name)
        {
            if (c < ' ' || c is '"' or '*' or '/' or ':' or '<' or '>' or '?' or '\\' or '|') { sb.Append('_'); note = BadCharacterNote; }
            else sb.Append(c);
        }
        for (int i = sb.Length - 1; i >= 0 && sb[i] is '.' or ' '; i--) { sb[i] = '_'; note ??= TrailingNote; }
        var s = sb.ToString();
        int dot = s.IndexOf('.');
        if (Reserved.Contains((dot < 0 ? s : s[..dot]).TrimEnd(' '))) { s = "_" + s; note ??= ReservedNote; }
        return (s, note);
    }
}

/// <summary>
/// The stored names of one backup folder. Names the drive can hold are claimed first, so they never change because of an
/// odd sibling; a name already taken (the drive ignores case) gets " (2)", " (3)" before its extension.
/// </summary>
public sealed class FolderNames
{
    readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stored names for <paramref name="originals"/> (same order) with the reason each one differs, or null.</summary>
    public static (string Name, string? Note)[] Assign(IReadOnlyList<string> originals)
    {
        var names = new FolderNames();
        var result = new (string Name, string? Note)[originals.Count];
        var order = Enumerable.Range(0, originals.Count)
            .OrderBy(i => NameMap.Safe(originals[i]).Note is null ? 0 : 1)
            .ThenBy(i => originals[i], StringComparer.Ordinal);
        foreach (var i in order) result[i] = names.Claim(originals[i]);
        return result;
    }

    public (string Name, string? Note) Claim(string original)
    {
        var (name, note) = NameMap.Safe(original);
        if (_used.Add(name)) return (name, note);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (_used.Add(candidate)) return (candidate, note ?? NameMap.CaseNote);
        }
    }
}
