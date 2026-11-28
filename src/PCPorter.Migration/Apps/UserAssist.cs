using System.Buffers.Binary;
using System.Text;
using PCPorter.Collectors.Sources;

namespace PCPorter.Migration.Apps;

/// <summary>One program Explorer saw the user start (UserAssist), with the path as the old PC knew it where it is a file.</summary>
/// <param name="Name">The decoded value name: a path (known folders expanded), or an app id such as Microsoft.Windows.Explorer.</param>
/// <param name="Path">A full path (C:\Program Files\7-Zip\7zFM.exe) when <paramref name="Name"/> is one; else null.</param>
public sealed record UserAssistEntry(string Name, string? Path, int RunCount, DateTimeOffset? LastRun);

/// <summary>
/// Reads Explorer's UserAssist counters from a user's hive (NTUSER.DAT, read-only): value names are ROT13 of the
/// program's path or app id, often starting with a known-folder GUID; the data is the version 5 layout (Windows 7 and
/// later: 72 bytes, run count at offset 4, last run FILETIME at offset 60) or the older version 3 layout (16 bytes,
/// count + 5 at offset 4, FILETIME at offset 8). Anything else is skipped. The hive may be hostile: sizes are checked,
/// the number of keys and values read is capped, and nothing here throws on bad data.
/// </summary>
public static class UserAssist
{
    public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";
    public const int MaxEntries = 20_000;
    const int MaxGuidKeys = 64, MaxNameLength = 2048;
    /// <summary>The last FILETIME DateTime can hold (9999-12-31).</summary>
    const long MaxFileTime = 2_650_467_743_999_999_999;

    /// <summary>Known folders UserAssist names start with, as paths below the old PC's system drive or the user's profile.</summary>
    static readonly Dictionary<Guid, (bool InProfile, string Path)> KnownFolders = new()
    {
        [new("6D809377-6AF0-444B-8957-A3773F02200E")] = (false, @"Program Files"),
        [new("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E")] = (false, @"Program Files (x86)"),
        [new("F7F1ED05-9F6D-47A2-AAAE-29D317C6F066")] = (false, @"Program Files\Common Files"),
        [new("1AC14E77-02E7-4E5D-B744-2EB1AE5198B7")] = (false, @"Windows\System32"),
        [new("D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27")] = (false, @"Windows\SysWOW64"),
        [new("F38BF404-1D43-42F2-9305-67DE0B28FC23")] = (false, @"Windows"),
        [new("0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8")] = (false, @"ProgramData\Microsoft\Windows\Start Menu\Programs"),
        [new("5CD7AEE2-2219-4A67-B85D-6C9CE15660CB")] = (true, @"AppData\Local\Programs"),
        [new("A77F5D77-2E2B-44C3-A6A2-ABA601054A51")] = (true, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs"),
        [new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")] = (true, @"Desktop"),
        [new("374DE290-123F-4565-9164-39C4925E467B")] = (true, @"Downloads"),
        [new("FDD39AD0-238F-46AF-ADB4-6C85480369C7")] = (true, @"Documents"),
    };

    /// <param name="ntUser">The root of the user's hive.</param>
    /// <param name="systemDrive">The old PC's system drive ("C:").</param>
    /// <param name="profile">The user's profile folder as the old PC knew it (C:\Users\bob); null: profile folders stay unexpanded.</param>
    public static IReadOnlyList<UserAssistEntry> Read(IRegKey? ntUser, string systemDrive, string? profile)
    {
        var list = new List<UserAssistEntry>();
        if (ntUser?.Open(KeyPath) is not { } root) return list;
        foreach (var category in root.SubKeys.Take(MaxGuidKeys))
        {
            if (category.Open("Count") is not { } count) continue;
            foreach (var name in count.ValueNames)
            {
                if (list.Count >= MaxEntries) return list;
                if (name.Length is 0 or > MaxNameLength || count.GetRaw(name) is not { } raw) continue;
                if (Parse(name, raw.Raw, systemDrive, profile) is { } entry) list.Add(entry);
            }
        }
        return list;
    }

    /// <summary>One value: its ROT13 name and data. Null for counters that are not programs (UEME_CTL...) or data of an unknown layout.</summary>
    public static UserAssistEntry? Parse(string rot13Name, byte[] data, string systemDrive, string? profile)
    {
        var name = Rot13(rot13Name);
        if (name.StartsWith("UEME_", StringComparison.Ordinal)) return null;
        int count;
        long fileTime;
        if (data.Length >= 68)                                             // version 5
        {
            count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)), int.MaxValue);
            fileTime = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(60));
        }
        else if (data.Length == 16)                                        // version 3 (XP, Vista): counts start at 5
        {
            count = (int)Math.Max(0, Math.Min((long)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) - 5, int.MaxValue));
            fileTime = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8));
        }
        else return null;
        DateTimeOffset? last = fileTime is > 0 and <= MaxFileTime ? new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero) : null;
        var expanded = Expand(name, systemDrive, profile);
        return new UserAssistEntry(expanded, IsFullPath(expanded) ? expanded : null, count, last);
    }

    /// <summary>ROT13 on ASCII letters only; everything else unchanged.</summary>
    public static string Rot13(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c switch
            {
                >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
                >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
                _ => c,
            });
        return sb.ToString();
    }

    static string Expand(string name, string systemDrive, string? profile)
    {
        if (name.Length < 38 || name[0] != '{' || name[37] != '}' || !Guid.TryParse(name.AsSpan(1, 36), out var guid)) return name;
        if (!KnownFolders.TryGetValue(guid, out var folder)) return name;
        var basePath = folder.InProfile ? profile?.TrimEnd('\\') : systemDrive.TrimEnd('\\');
        if (basePath is null) return name;
        return basePath + "\\" + folder.Path + name[38..];
    }

    static bool IsFullPath(string s) => s.Length > 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '\\';
}
