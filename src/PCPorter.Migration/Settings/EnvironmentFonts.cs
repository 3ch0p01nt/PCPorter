using System.Collections.Frozen;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Security;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <summary>One environment variable and whether the restore sets it (PATH entries are appended, never replaced).</summary>
/// <param name="Value">Null when it looked like a password or key (never kept).</param>
/// <param name="PathEntries">For PATH: its folders in order.</param>
public sealed record EnvVariable(string Name, RegType Type, string? Value, IReadOnlyList<string>? PathEntries, bool Restore, string? Reason);

public sealed record EnvUser(string User, string? Sid, IReadOnlyList<EnvVariable> Variables);

/// <summary>Item "settings", key "environment": each user's variables (HKCU\Environment) and the PC's (Session Manager\Environment).</summary>
public sealed record EnvironmentPayload(IReadOnlyList<EnvUser> Users, IReadOnlyList<EnvVariable> Machine, IReadOnlyList<string> Notes);

/// <summary>
/// Environment variables (plan 7.4: merged on restore, PATH appended). Not carried over: what Windows sets itself, a
/// logon script (UserInitMprLogonScript), variables that make programs load other code (profilers, startup hooks),
/// and anything that looks like a password or key (its value is not kept at all).
/// </summary>
public sealed class EnvironmentGroup : ISettingsGroup
{
    public const string GroupId = "environment";

    static readonly FrozenSet<string> WindowsOwned = FrozenSet.ToFrozenSet(
    [
        "ComSpec", "DriverData", "NUMBER_OF_PROCESSORS", "OS", "PATHEXT", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL",
        "PROCESSOR_REVISION", "TEMP", "TMP", "USERNAME", "windir", "OneDrive", "OneDriveConsumer", "OneDriveCommercial",
    ], StringComparer.OrdinalIgnoreCase);

    static readonly string[] LoadsCodePrefixes = ["COMPLUS_", "COR_", "CORECLR_"];
    static readonly FrozenSet<string> LoadsCode = FrozenSet.ToFrozenSet(
        ["DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "PSModulePath", "__PSLockdownPolicy", "PYTHONSTARTUP", "NODE_OPTIONS"], StringComparer.OrdinalIgnoreCase);

    public string Id => GroupId;
    public string Label => "Environment variables";

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public EnvironmentPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var users = new List<EnvUser>();
        foreach (var user in context.Users)
        {
            ct.ThrowIfCancellationRequested();
            if (context.UserHive(user) is not { } hive) { own.Add($"The registry of {user.UserName} could not be read; their environment variables were not kept."); continue; }
            users.Add(new EnvUser(user.UserName, user.Sid, Variables(hive.Open("Environment"))));
        }
        var machine = Variables(context.ControlSet()?.Open(@"Control\Session Manager\Environment"));
        int secrets = users.Sum(u => u.Variables.Count(v => v.Value is null)) + machine.Count(v => v.Value is null);
        if (secrets > 0) own.Add($"{secrets} environment variable(s) looked like a password or key; they were not kept: set them again by hand.");
        foreach (var n in own) notes.Add(n);
        return new EnvironmentPayload(users, machine, own);
    }

    static List<EnvVariable> Variables(IRegKey? key)
    {
        var list = new List<EnvVariable>();
        if (key is null) return list;
        foreach (var name in key.ValueNames.Where(n => n.Length > 0).Order(StringComparer.OrdinalIgnoreCase).Take(1000))
        {
            if (key.GetRaw(name) is not { Type: RegType.String or RegType.ExpandString } raw || RegValueDecoder.AsString(raw) is not { } value) continue;
            list.Add(Decide(name, raw.Type, value));
        }
        return list;
    }

    /// <summary>Whether a variable is carried over, and why not.</summary>
    public static EnvVariable Decide(string name, RegType type, string value)
    {
        if (Redactor.Redact($"{name}={value}") != $"{name}={value}")
            return new(name, type, null, null, false, "It looks like a password or key, so its value was not kept: set it again by hand.");
        if (name.Equals("UserInitMprLogonScript", StringComparison.OrdinalIgnoreCase))
            return new(name, type, value, null, false, "A logon script: never carried over (programs that start at sign-in are reviewed separately).");
        if (LoadsCode.Contains(name) || LoadsCodePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return new(name, type, value, null, false, "It makes programs load other code: never carried over.");
        if (WindowsOwned.Contains(name)) return new(name, type, value, null, false, "Windows sets this itself.");
        if (name.Equals("Path", StringComparison.OrdinalIgnoreCase))
            return new(name, type, value, value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), true, null);
        return new(name, type, value, null, true, null);
    }
}

/// <summary>One font of a user: kept (copied), or skipped and why.</summary>
/// <param name="Name">As registered (Fonts key value name), or the file name for an unregistered file in the fonts folder.</param>
public sealed record FontEntry(string Name, string File, SettingFile? Kept, string? Skipped);

public sealed record FontsUser(string User, string? Sid, IReadOnlyList<FontEntry> Fonts);

/// <summary>Item "settings", key "fonts": the fonts each user installed for themselves.</summary>
public sealed record FontsPayload(IReadOnlyList<FontsUser> Users, IReadOnlyList<string> Notes);

/// <summary>
/// Fonts installed for one user (plan 7.4, section 6): the user's Fonts registry key and the files in
/// %LocalAppData%\Microsoft\Windows\Fonts. Only .ttf/.otf/.ttc files with a valid font header are kept.
/// </summary>
public sealed class FontsGroup : ISettingsGroup
{
    public const string GroupId = "fonts";
    const string FontsFolder = @"AppData\Local\Microsoft\Windows\Fonts";
    const long MaxFontBytes = 64L << 20;
    const int MaxFonts = 2000;

    public string Id => GroupId;
    public string Label => "Fonts";

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public FontsPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var users = new List<FontsUser>();
        foreach (var user in context.Users)
        {
            ct.ThrowIfCancellationRequested();
            if (user.OriginalPath is not { } home) continue;
            var fonts = new List<FontEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var registered = context.UserHive(user)?.Open(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts");
            var candidates = new List<(string Name, string File)>();
            foreach (var name in (registered?.ValueNames ?? []).Where(n => n.Length > 0).Order(StringComparer.OrdinalIgnoreCase))
                if (registered!.GetString(name) is { Length: > 0 } file)
                    candidates.Add((name, Path.IsPathRooted(file) ? file : home + "\\" + FontsFolder + "\\" + file));
            if (context.OldPc.MapForUser(home + "\\" + FontsFolder, user) is { } folder)
                foreach (var file in SourceFiles.Files(folder).Order(StringComparer.OrdinalIgnoreCase))
                    candidates.Add((Path.GetFileName(file), home + "\\" + FontsFolder + "\\" + Path.GetFileName(file)));
            foreach (var (name, original) in candidates)
            {
                if (fonts.Count >= MaxFonts) { own.Add($"{user.UserName} has more than {MaxFonts} fonts; the rest were not kept."); break; }
                if (!seen.Add(original)) continue;
                var ext = Path.GetExtension(original).ToLowerInvariant();
                if (ext is not (".ttf" or ".otf" or ".ttc"))
                {
                    fonts.Add(new FontEntry(name, original, null, "Only TrueType and OpenType fonts (.ttf, .otf, .ttc) are carried over."));
                    continue;
                }
                var notesBefore = own.Count;
                var kept = SettingsRead.Keep(context, GroupId, user.UserName, "font", context.OldPc.MapForUser(original, user), original,
                    Path.GetFileName(original), MaxFontBytes, b => IsFont(ext, b), own);
                fonts.Add(kept is not null ? new FontEntry(name, original, kept, null)
                    : new FontEntry(name, original, null, own.Count > notesBefore ? "Not a valid font file, or it could not be read." : "The file is missing."));
            }
            if (fonts.Count > 0) users.Add(new FontsUser(user.UserName, user.Sid, fonts));
        }
        foreach (var n in own) notes.Add(n);
        return new FontsPayload(users, own);
    }

    /// <summary>The font header for the extension: TrueType 00 01 00 00 or "true", OpenType "OTTO" (or TrueType outlines), collection "ttcf".</summary>
    public static bool IsFont(string extension, ReadOnlySpan<byte> b)
    {
        bool trueType = b.StartsWith((ReadOnlySpan<byte>)[0x00, 0x01, 0x00, 0x00]) || b.StartsWith("true"u8);
        return extension switch
        {
            ".ttf" => trueType,
            ".otf" => b.StartsWith("OTTO"u8) || trueType,
            ".ttc" => b.StartsWith("ttcf"u8),
            _ => false,
        } && b.Length >= 12;
    }
}
