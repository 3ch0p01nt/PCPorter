namespace PCPorter.Core.IO;

/// <summary>
/// The \\?\ form of a full path, for Win32 calls: no 260-character limit, and names Win32 would otherwise change
/// (trailing dots and spaces, "aux.txt") reach the file system as they are. The path is NOT normalised: give a full path.
/// </summary>
public static class LongPath
{
    public static string Prefix(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') return @"\\?\" + path;
        throw new ArgumentException($"Not a full path: {path}", nameof(path));
    }

    /// <summary>The \\?\ form when <paramref name="path"/> is full and clean (see <see cref="IsFullAndClean"/>), else the path unchanged.</summary>
    public static string ForWin32(string path) => IsFullAndClean(path) ? Prefix(path) : path;

    /// <summary>A full path (drive, UNC or \\?\ form) with no "/" and no "." or ".." segment: it needs no normalising.</summary>
    public static bool IsFullAndClean(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('/')) return false;
        var rest = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path[4..] : path.TrimStart('\\');
        foreach (var segment in rest.Split('\\'))
            if (segment is "." or "..") return false;
        return true;
    }
}
