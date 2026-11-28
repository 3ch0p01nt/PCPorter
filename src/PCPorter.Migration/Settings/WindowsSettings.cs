using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <summary>Registry values a group keeps: a key (relative to its hive), all its values or only some, and subkeys down to a depth.</summary>
/// <param name="Path">For <see cref="Hive.System"/>, relative to the current control set.</param>
public sealed record RegPick(Hive Hive, string Path, string[]? Names = null, int Depth = 0);

/// <summary>
/// A settings group made of registry values (per user from NTUSER.DAT, machine-wide from SOFTWARE/SYSTEM) plus what
/// <paramref name="extra"/> adds per user (files, facts). Read-only.
/// </summary>
public sealed class RegistryGroup(string id, string label, IReadOnlyList<RegPick> picks, RegistryGroup.Extra? extra = null) : ISettingsGroup
{
    /// <summary>Adds files and facts for one user, given the values already read for them.</summary>
    public delegate void Extra(SettingsContext context, UserProfile user, IReadOnlyList<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IList<string> notes);

    public string Id => id;
    public string Label => label;
    public IReadOnlyList<RegPick> Picks => picks;

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public SettingsPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var users = new List<SettingsUser>();
        foreach (var user in context.Users)
        {
            ct.ThrowIfCancellationRequested();
            var hive = context.UserHive(user);
            if (hive is null) { own.Add($"The registry of {user.UserName} could not be read; their {label.ToLowerInvariant()} settings were not kept."); continue; }
            var values = new List<SettingValue>();
            foreach (var p in picks.Where(p => p.Hive == Hive.NtUser)) SettingsRead.Values(values, hive, SettingsRead.UserLabel, p.Path, p.Names, p.Depth);
            var files = new List<SettingFile>();
            var facts = new SortedDictionary<string, string>(StringComparer.Ordinal);
            extra?.Invoke(context, user, values, files, facts, own);
            users.Add(new SettingsUser(user.UserName, user.Sid, values)
            {
                Files = files.Count > 0 ? files : null,
                Facts = facts.Count > 0 ? facts : null,
            });
        }
        var machine = new List<SettingValue>();
        var software = picks.Any(p => p.Hive == Hive.Software) ? context.OldPc.OpenHive(Hive.Software) : null;
        var controlSet = picks.Any(p => p.Hive == Hive.System) ? context.ControlSet() : null;
        foreach (var p in picks)
        {
            if (p.Hive == Hive.Software) SettingsRead.Values(machine, software, SettingsRead.SoftwareLabel, p.Path, p.Names, p.Depth);
            else if (p.Hive == Hive.System) SettingsRead.Values(machine, controlSet, SettingsRead.SystemLabel, p.Path, p.Names, p.Depth);
        }
        foreach (var n in own) notes.Add(n);
        return new SettingsPayload(id, users, machine, own);
    }
}

/// <summary>The settings groups of plan 7.4 and 7.5, in the order the restore applies them (tasks 4.4a-h).</summary>
public static class WindowsSettings
{
    const string CV = @"Software\Microsoft\Windows\CurrentVersion";
    const long MaxImageBytes = 64L << 20;

    public static readonly RegistryGroup Appearance = new("appearance", "Appearance",
    [
        new(Hive.NtUser, @"Control Panel\Desktop", ["WallPaper", "WallpaperStyle", "TileWallpaper", "LogPixels", "Win8DpiScaling"]),
        new(Hive.NtUser, @"Control Panel\Colors", ["Background"]),
        new(Hive.NtUser, CV + @"\Themes", ["CurrentTheme"]),
        new(Hive.NtUser, CV + @"\Themes\Personalize"),
        new(Hive.NtUser, CV + @"\Explorer\Accent"),
        new(Hive.NtUser, @"Software\Microsoft\Windows\DWM", ["AccentColor", "ColorizationColor", "ColorizationAfterglow", "ColorPrevalence", "EnableWindowColorization"]),
        new(Hive.NtUser, CV + @"\Lock Screen", Depth: 1),
    ], AppearanceFiles);

    public static IReadOnlyList<ISettingsGroup> Groups { get; } = [Appearance];

    /// <summary>The wallpaper, the theme file and the lock screen picture; the scaling is kept as a fact (the restore only warns).</summary>
    static void AppearanceFiles(SettingsContext context, UserProfile user, IReadOnlyList<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IList<string> notes)
    {
        const string Group = "appearance";
        string? Text(string name) => values.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Text;

        var wallpaper = Text("WallPaper");
        var transcoded = user.OriginalPath + @"\AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper";
        var kept = wallpaper is { Length: > 0 }
            ? SettingsRead.Keep(context, Group, user.UserName, "wallpaper", context.OldPc.MapForUser(wallpaper, user), wallpaper,
                "wallpaper" + Ext(wallpaper, ".jpg"), MaxImageBytes, SettingsRead.IsImage, notes)
            : null;
        kept ??= SettingsRead.Keep(context, Group, user.UserName, "wallpaper", context.OldPc.MapForUser(transcoded, user), transcoded,
            "wallpaper.jpg", MaxImageBytes, SettingsRead.IsImage, notes);
        if (kept is not null) files.Add(kept);

        if (Text("CurrentTheme") is { Length: > 0 } theme)
        {
            facts["theme"] = Path.GetFileNameWithoutExtension(theme);
            if (theme.EndsWith(".theme", StringComparison.OrdinalIgnoreCase) && user.OriginalPath is { } home && theme.StartsWith(home + "\\", StringComparison.OrdinalIgnoreCase)
                && SettingsRead.Keep(context, Group, user.UserName, "theme", context.OldPc.MapForUser(theme, user), theme, Path.GetFileName(theme), 1 << 20, SettingsRead.IsText, notes) is { } t)
                files.Add(t);
        }

        // The lock screen picture Windows shows for this user (its own copy, readable on an old drive).
        if (context.OldPc.MapPath($@"%ProgramData%\Microsoft\Windows\SystemData\{user.Sid}\ReadOnly") is { } readOnly)
        {
            var picture = SourceFiles.Folders(readOnly).Where(d => Path.GetFileName(d).StartsWith("LockScreen_", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase).SelectMany(d => SourceFiles.Files(d, "LockScreen*.jpg").Order(StringComparer.OrdinalIgnoreCase)).FirstOrDefault();
            if (picture is not null)
            {
                var original = context.OldPc.OriginalSystemDrive + "\\" + picture[context.OldPc.ReadRoot.Length..];
                if (SettingsRead.Keep(context, Group, user.UserName, "lock screen picture", picture, original, "lockscreen.jpg", MaxImageBytes, SettingsRead.IsImage, notes) is { } l)
                    files.Add(l);
            }
        }

        if (Text("LogPixels") is { } dpi && int.TryParse(dpi, out var px) && px > 0) facts["scaling"] = $"{px * 100 / 96}%";
    }

    static string Ext(string path, string fallback)
    {
        var e = Path.GetExtension(path);
        return e is { Length: > 1 and <= 6 } ? e.ToLowerInvariant() : fallback;
    }
}
