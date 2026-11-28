using System.IO.Enumeration;

namespace PCPorter.Migration.Rules;

/// <summary>
/// A profile-relative path pattern from a rule file, e.g. AppData\Roaming\Code\User or AppData\Local\Packages\*\LocalCache.
/// "*" matches within one folder or file name, "**" any number of folders. A pattern also covers everything under
/// what it names (a folder rule takes the whole folder). Paths are compared case-insensitively, "\" or "/" separated.
/// </summary>
public sealed class PathPattern
{
    readonly string[] _segments;

    PathPattern(string text, string[] segments) { Text = text; _segments = segments; }

    /// <summary>The pattern as written, profile-relative with "\" separators.</summary>
    public string Text { get; }

    /// <summary>For patterns already checked (rule-file paths after <see cref="RuleFile"/> validation, built-in lists).</summary>
    public static PathPattern Parse(string profileRelative) => new(profileRelative, Split(profileRelative));

    internal static string[] Split(string path) => path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>True when <paramref name="path"/> is what the pattern names or lies under it.</summary>
    public bool Matches(string path) => MatchPrefix(Split(path), 0, 0);

    /// <summary>True when something inside <paramref name="folder"/> (or the folder itself) could match.</summary>
    public bool CouldMatchInside(string folder) => Reaches(Split(folder), 0, 0);

    bool MatchPrefix(string[] path, int p, int s)
    {
        if (p == _segments.Length) return true;
        if (_segments[p] == "**") return MatchPrefix(path, p + 1, s) || (s < path.Length && MatchPrefix(path, p, s + 1));
        return s < path.Length && Segment(_segments[p], path[s]) && MatchPrefix(path, p + 1, s + 1);
    }

    bool Reaches(string[] folder, int p, int f)
    {
        if (f == folder.Length || p == _segments.Length || _segments[p] == "**") return true;
        return Segment(_segments[p], folder[f]) && Reaches(folder, p + 1, f + 1);
    }

    static bool Segment(string pattern, string name) =>
        pattern.Contains('*') ? FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)
                              : string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Text;
}
