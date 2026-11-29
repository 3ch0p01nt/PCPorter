using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <summary>Registry values a group keeps: a key (relative to its hive), all its values or only some, and subkeys down to a depth.</summary>
/// <param name="Path">For <see cref="Hive.System"/>, relative to the current control set.</param>
public sealed record RegPick(Hive Hive, string Path, string[]? Names = null, int Depth = 0);

/// <summary>
/// A settings group made of registry values (per user from NTUSER.DAT, machine-wide from SOFTWARE/SYSTEM) plus what
/// <paramref name="machineExtra"/> adds for the PC and <paramref name="extra"/> per user (files, facts). Read-only.
/// </summary>
public sealed class RegistryGroup(string id, string label, IReadOnlyList<RegPick> picks, RegistryGroup.Extra? extra = null,
    RegistryGroup.MachineExtra? machineExtra = null) : ISettingsGroup
{
    /// <summary>Adds values, files and facts for one user, given the values already read for them and the PC's facts.</summary>
    public delegate void Extra(SettingsContext context, UserProfile user, List<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IReadOnlyDictionary<string, string> machineFacts, IList<string> notes);

    /// <summary>Adds machine-wide values and facts (the display resolution, a custom power plan).</summary>
    public delegate void MachineExtra(SettingsContext context, List<SettingValue> machine, SortedDictionary<string, string> facts, IList<string> notes);

    public string Id => id;
    public string Label => label;
    public IReadOnlyList<RegPick> Picks => picks;

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public SettingsPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var machine = new List<SettingValue>();
        var software = picks.Any(p => p.Hive == Hive.Software) ? context.OldPc.OpenHive(Hive.Software) : null;
        var controlSet = picks.Any(p => p.Hive == Hive.System) ? context.ControlSet() : null;
        foreach (var p in picks)
        {
            if (p.Hive == Hive.Software) SettingsRead.Values(machine, software, SettingsRead.SoftwareLabel, p.Path, p.Names, p.Depth);
            else if (p.Hive == Hive.System) SettingsRead.Values(machine, controlSet, SettingsRead.SystemLabel, p.Path, p.Names, p.Depth);
        }
        var machineFacts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        machineExtra?.Invoke(context, machine, machineFacts, own);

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
            extra?.Invoke(context, user, values, files, facts, machineFacts, own);
            if (values.Count == 0 && files.Count == 0 && facts.Count == 0) continue;       // nothing of this group for them
            users.Add(new SettingsUser(user.UserName, user.Sid, values)
            {
                Files = files.Count > 0 ? files : null,
                Facts = facts.Count > 0 ? facts : null,
            });
        }
        foreach (var n in own) notes.Add(n);
        return new SettingsPayload(id, users, machine, own) { Facts = machineFacts.Count > 0 ? machineFacts : null };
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

    /// <summary>Explorer options, Quick Access pins (the jump list file) and the desktop icon layout with the resolution it was made at.</summary>
    public static readonly RegistryGroup Explorer = new("explorer", "Explorer and desktop icons",
    [
        new(Hive.NtUser, CV + @"\Explorer\Advanced"),
        new(Hive.NtUser, CV + @"\Explorer", ["ShowFrequent", "ShowRecent", "ShowCloudFilesInQuickAccess"]),
        new(Hive.NtUser, CV + @"\Explorer\CabinetState"),
        new(Hive.NtUser, @"Software\Microsoft\Windows\Shell\Bags\1\Desktop"),
    ], ExplorerFiles, Resolution);

    /// <summary>Mouse (speed, buttons, pointer scheme), keyboard repeat, wheel and touchpad.</summary>
    public static readonly RegistryGroup Input = new("input", "Mouse and keyboard",
    [
        new(Hive.NtUser, @"Control Panel\Mouse"),
        new(Hive.NtUser, @"Control Panel\Cursors"),
        new(Hive.NtUser, @"Control Panel\Keyboard"),
        new(Hive.NtUser, @"Control Panel\Desktop", ["WheelScrollLines", "WheelScrollChars", "CursorBlinkRate"]),
        new(Hive.NtUser, CV + @"\PrecisionTouchPad"),
    ], (_, _, values, _, facts, _, _) =>
    {
        if (values.FirstOrDefault(v => v is { Name: "", Key: SettingsRead.UserLabel + @"\Control Panel\Cursors" })?.Text is { Length: > 0 } scheme)
            facts["pointerScheme"] = scheme;
    });

    /// <summary>Region formats, display languages with their keyboards (input methods), the keyboard list and the PC's time zone.</summary>
    public static readonly RegistryGroup Region = new("region", "Region, languages and keyboards",
    [
        new(Hive.NtUser, @"Control Panel\International", Depth: 2),
        new(Hive.NtUser, @"Keyboard Layout\Preload"),
        new(Hive.NtUser, @"Keyboard Layout\Substitutes"),
        new(Hive.NtUser, @"Keyboard Layout\Toggle"),
        new(Hive.System, @"Control\TimeZoneInformation", ["TimeZoneKeyName", "DynamicDaylightTimeDisabled"]),
    ], (_, _, values, _, facts, _, _) =>
    {
        const string International = SettingsRead.UserLabel + @"\Control Panel\International";
        if (values.FirstOrDefault(v => v is { Key: International, Name: "LocaleName" })?.Text is { Length: > 0 } locale) facts["locale"] = locale;
        if (values.FirstOrDefault(v => v is { Key: International + @"\User Profile", Name: "Languages" })?.Items is { Count: > 0 } languages)
            facts["languages"] = string.Join(", ", languages);
        if (values.Count(v => v.Key == SettingsRead.UserLabel + @"\Keyboard Layout\Preload") is > 0 and var keyboards)
            facts["keyboards"] = keyboards.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }, (context, _, facts, _) =>
    {
        if (context.ControlSet()?.Open(@"Control\TimeZoneInformation")?.GetString("TimeZoneKeyName") is { Length: > 0 } zone) facts["timeZone"] = zone;
    });

    /// <summary>Narrator, magnifier, contrast themes, text size, keyboard and mouse aids, and the tools that start at sign-in.</summary>
    public static readonly RegistryGroup Accessibility = new("accessibility", "Accessibility",
    [
        new(Hive.NtUser, @"Control Panel\Accessibility", Depth: 2),
        new(Hive.NtUser, @"Software\Microsoft\Accessibility", Depth: 1),
        new(Hive.NtUser, @"Software\Microsoft\ScreenMagnifier"),
        new(Hive.NtUser, @"Software\Microsoft\Narrator", Depth: 1),
        new(Hive.NtUser, @"Software\Microsoft\Windows NT\CurrentVersion\Accessibility", ["Configuration"]),
    ], (_, _, values, _, facts, _, _) =>
    {
        const string U = SettingsRead.UserLabel;
        if (values.FirstOrDefault(v => v is { Key: U + @"\Software\Microsoft\Accessibility", Name: "TextScaleFactor" })?.Text is { } scale) facts["textSize"] = scale + "%";
        if (values.FirstOrDefault(v => v is { Key: U + @"\Control Panel\Accessibility\HighContrast", Name: "Flags" })?.Text is { } flags && long.TryParse(flags, out var f))
            facts["highContrast"] = (f & 1) != 0 ? "on" : "off";      // HCF_HIGHCONTRASTON
        if (values.FirstOrDefault(v => v is { Name: "Configuration" } && v.Key.EndsWith(@"\Windows NT\CurrentVersion\Accessibility", StringComparison.Ordinal))?.Text is { Length: > 0 } tools)
            facts["startsAtSignIn"] = tools;
    });

    /// <summary>The active power plan: a built-in plan by its id, a custom plan with all its settings.</summary>
    public static readonly RegistryGroup Power = new("power", "Power plan",
    [
        new(Hive.System, @"Control\Power\User\PowerSchemes", ["ActivePowerScheme"]),
    ], machineExtra: (context, machine, facts, _) =>
    {
        var schemes = context.ControlSet()?.Open(@"Control\Power\User\PowerSchemes");
        if (schemes?.GetString("ActivePowerScheme") is not { Length: > 0 } active) return;
        if (BuiltInPlan(active) is { } builtIn)
        {
            facts["activePlan"] = builtIn;
            facts["activePlanBuiltIn"] = "yes";
            return;
        }
        facts["activePlanBuiltIn"] = "no";
        if (schemes.Open(active) is { } plan && (PlanName(plan.GetString("FriendlyName")) is { } name)) facts["activePlan"] = name;
        SettingsRead.Values(machine, schemes, SettingsRead.SystemLabel + @"\Control\Power\User\PowerSchemes", active, depth: 3);
    });

    /// <summary>Windows' own plans, the same id on every PC.</summary>
    public static string? BuiltInPlan(string id) => id.Trim('{', '}').ToLowerInvariant() switch
    {
        "381b4222-f694-41f0-9685-ff5bb260df2e" => "Balanced",
        "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" => "High performance",
        "a1841308-3541-4fab-bc81-f71556f20b4a" => "Power saver",
        "e9a42b02-d5df-448d-aa00-03f14749eb61" => "Ultimate Performance",
        "961cc777-2547-4f9d-8174-7d86181b8a7a" => "Best performance",
        _ => null,
    };

    /// <summary>A plan's name from its FriendlyName: plain text, or "@dll,-id,Name" (the part after the resource id).</summary>
    public static string? PlanName(string? friendly)
    {
        if (string.IsNullOrWhiteSpace(friendly)) return null;
        if (!friendly.StartsWith('@')) return friendly;
        var parts = friendly.Split(',', 3);
        return parts.Length == 3 && parts[2].Length > 0 ? parts[2] : null;
    }

    /// <summary>The sound scheme in use and each event's sound (.Current); sound files outside Windows' Media folder are copied (WAV header checked).</summary>
    public static readonly RegistryGroup Sound = new("sound", "Sound scheme",
    [
        new(Hive.NtUser, @"AppEvents\Schemes", [""]),
    ], SoundFiles);

    const int MaxSoundEvents = 500;

    static void SoundFiles(SettingsContext context, UserProfile user, List<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IReadOnlyDictionary<string, string> machineFacts, IList<string> notes)
    {
        if (values.FirstOrDefault(v => v.Name == "")?.Text is { Length: > 0 } scheme)
            facts["scheme"] = scheme switch { ".Default" => "Windows Default", ".None" => "No sounds", ".Current" => "Changed by you", _ => scheme };
        var apps = context.UserHive(user)?.Open(@"AppEvents\Schemes\Apps");
        if (apps is null) return;
        var media = context.OldPc.OriginalSystemDrive + @"\Windows\Media\";
        int events = 0;
        foreach (var app in apps.SubKeys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
            foreach (var ev in app.SubKeys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (++events > MaxSoundEvents) return;
                if (ev.Open(".Current") is not { } current || current.GetRaw("") is not { } raw) continue;
                var key = $@"{SettingsRead.UserLabel}\AppEvents\Schemes\Apps\{app.Name}\{ev.Name}\.Current";
                var value = SettingsRead.Of(key, "", raw);
                values.Add(value);
                if (value.Text is not { Length: > 0 } path) continue;
                var expanded = SourcePaths.Expand(path, context.OldPc.OriginalSystemDrive);
                if (expanded.StartsWith(media, StringComparison.OrdinalIgnoreCase) || !expanded.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) continue;
                if (files.Any(f => f.OriginalPath.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                if (SettingsRead.Keep(context, "sound", user.UserName, "sound", context.OldPc.MapForUser(path, user), path,
                        $"{files.Count + 1:D2}-{Path.GetFileName(expanded)}", 16L << 20, IsWave, notes) is { } kept)
                    files.Add(kept);
            }
    }

    static bool IsWave(ReadOnlySpan<byte> b) => b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WAVE"u8);

    public static readonly EnvironmentGroup EnvironmentVariables = new();
    public static readonly FontsGroup UserFonts = new();
    public static readonly StartupGroup Startup = new();
    public static readonly NetworkGroup Network = new();
    public static readonly PinsGroup Pins = new();

    /// <summary>The links and file types whose default app the checklist names (plan 7.5).</summary>
    public static readonly IReadOnlyList<string> DefaultAppLinks = ["http", "https", "mailto"], DefaultAppFiles = [".pdf", ".htm", ".html", ".jpg", ".png", ".mp3", ".mp4", ".txt"];

    public const string UrlChoices = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations", FileChoices = CV + @"\Explorer\FileExts";

    /// <summary>
    /// Default apps (plan 7.5, task 4.6): the old choices (UserChoice ProgId), kept only for the checklist. Windows
    /// protects them with a hash and blocks programs from setting them, so they are never written back.
    /// </summary>
    public static readonly RegistryGroup DefaultApps = new("default-apps", "Default apps",
    [
        .. DefaultAppLinks.Select(l => new RegPick(Hive.NtUser, UrlChoices + "\\" + l + @"\UserChoice", ["ProgId"])),
        .. DefaultAppFiles.Select(e => new RegPick(Hive.NtUser, FileChoices + "\\" + e + @"\UserChoice", ["ProgId"])),
    ]);

    public static IReadOnlyList<ISettingsGroup> Groups { get; } = [Appearance, Explorer, Input, Region, Accessibility, EnvironmentVariables, UserFonts, Power, Sound, Startup, Network, Pins, DefaultApps];

    /// <summary>The jump list file that holds the Quick Access pins (an OLE compound file).</summary>
    public const string QuickAccessJumpList = @"AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms";

    static void ExplorerFiles(SettingsContext context, UserProfile user, List<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IReadOnlyDictionary<string, string> machineFacts, IList<string> notes)
    {
        var original = user.OriginalPath + "\\" + QuickAccessJumpList;
        if (SettingsRead.Keep(context, "explorer", user.UserName, "Quick Access pins", context.OldPc.MapForUser(original, user), original,
                Path.GetFileName(QuickAccessJumpList), 16L << 20, b => b.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]), notes) is { } pins)
            files.Add(pins);
        if (values.Any(v => v.Name == "IconLayouts") && machineFacts.TryGetValue("resolution", out var resolution))
            facts["iconLayoutResolution"] = resolution;       // the restore skips the layout with a warning on another resolution
    }

    /// <summary>
    /// The old PC's display resolution: the newest display configuration Windows recorded (GraphicsDrivers\Configuration,
    /// the highest Timestamp), its primary surface size.
    /// </summary>
    static void Resolution(SettingsContext context, List<SettingValue> machine, SortedDictionary<string, string> facts, IList<string> notes)
    {
        var configs = context.ControlSet()?.Open(@"Control\GraphicsDrivers\Configuration");
        var newest = configs?.SubKeys.Select(k => (Key: k, Stamp: k.GetNumber("Timestamp") ?? 0)).OrderByDescending(x => x.Stamp)
            .ThenBy(x => x.Key.Name, StringComparer.Ordinal)
            .Select(x => x.Key.Open(@"00\00")).FirstOrDefault(k => k?.GetNumber("PrimSurfSize.cx") is > 0);
        if (newest?.GetNumber("PrimSurfSize.cx") is { } w && newest.GetNumber("PrimSurfSize.cy") is { } h && h > 0)
            facts["resolution"] = $"{w}x{h}";
    }

    /// <summary>The wallpaper, the theme file and the lock screen picture; the scaling is kept as a fact (the restore only warns).</summary>
    static void AppearanceFiles(SettingsContext context, UserProfile user, List<SettingValue> values, List<SettingFile> files,
        SortedDictionary<string, string> facts, IReadOnlyDictionary<string, string> machineFacts, IList<string> notes)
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
