using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Settings;

/// <summary>
/// Appearance (task 4.4a): wallpaper, theme, accent, lock screen. The wallpaper, theme file and lock screen picture go
/// into the paired profile (PCPorter's "From old PC" folder) and the values point there; a value that pointed at a
/// file the backup does not hold is kept only when that file is on this PC (Windows' own pictures and themes).
/// Scaling is only reported (it depends on the new screen). Refreshing the desktop and setting the lock screen act as
/// the caller: done when PCPorter runs as the signed-in user, otherwise at their next sign-in (the lock screen
/// picture then waits in the folder).
/// </summary>
public sealed class AppearanceRestore() : RegistryGroupRestore(WindowsSettings.Appearance)
{
    const string Desktop = @"Control Panel\Desktop", Themes = @"Software\Microsoft\Windows\CurrentVersion\Themes";

    protected override bool Skip(SettingValue v, SettingsRestoreContext context) =>
        v.Name is "LogPixels" or "Win8DpiScaling" || IsPath(v, Desktop, "WallPaper") || IsPath(v, Themes, "CurrentTheme");

    static bool IsPath(SettingValue v, string key, string name) =>
        v.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && string.Equals(SettingsWrite.UserKey(v.Key), key, StringComparison.OrdinalIgnoreCase);

    protected override void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct)
    {
        var files = user.Files ?? [];
        var wallpaper = PathValue(context, user, Desktop, "WallPaper", files.FirstOrDefault(f => f.Role == "wallpaper"), SettingsRead.IsImage);
        PathValue(context, user, Themes, "CurrentTheme", files.FirstOrDefault(f => f.Role == "theme"), SettingsRead.IsText);
        if (wallpaper is not null) Refresh(context, CallerOps.SetWallpaper(wallpaper), "The wallpaper");
        if (files.FirstOrDefault(f => f.Role == "lock screen picture") is { } lockFile
            && SettingsWrite.File(context, lockFile, SettingsWrite.SettingsFiles + @"\lockscreen" + Extension(lockFile.StoredAt, ".jpg"), SettingsRead.IsImage) is { } lockPath)
        {
            if (context.Target.CallerIsUser) context.Target.ActAsCaller(CallerOps.SetLockScreen(lockPath));
            else context.Notes.Add($"The old lock screen picture is in {lockPath}: choose it in Settings > Personalization > Lock screen.");
        }
        if (user.Facts?.TryGetValue("scaling", out var scaling) == true)
            context.Notes.Add($"Scaling was {scaling} on the old PC; it is not changed here (it depends on this screen): Settings > System > Display.");
    }

    /// <summary>A value that names a file: the backup's copy put in place and the value pointed at it; else the old value only when that file is here.</summary>
    static string? PathValue(SettingsRestoreContext context, SettingsUser user, string key, string name, SettingFile? file, Func<ReadOnlySpan<byte>, bool> looksRight)
    {
        var old = user.Values.FirstOrDefault(v => IsPath(v, key, name));
        string? path = null;
        if (file is not null)
            path = SettingsWrite.File(context, file, SettingsWrite.SettingsFiles + "\\" + name.ToLowerInvariant() + Extension(file.StoredAt, ".jpg"), looksRight);
        else if (old?.Text is { Length: > 0 } text && Exists(context, text)) path = text;
        else if (old?.Text is { Length: > 0 } missing) context.Notes.Add($"{name} pointed at {missing}, which is not on this PC; it was left as it is.");
        if (path is null) return null;
        var value = old?.Type == RegType.ExpandString ? new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(path)) : TargetValue.String(path);
        context.Target.SetValue(RegistryRoot.User, key, name, value);
        return path;
    }

    static bool Exists(SettingsRestoreContext context, string path)
    {
        try { return context.Target.FileExists(path); }
        catch (TargetRefusedException) { return false; }
    }

    static string Extension(string path, string fallback) => Path.GetExtension(path) is { Length: > 1 and <= 6 } e ? e.ToLowerInvariant() : fallback;
}

/// <summary>
/// Explorer and Quick Access (task 4.4b): Explorer's options into the signed-in user's hive and the Quick Access pins
/// (their jump list file) into the paired profile, replacing the new PC's (undo keeps it). The desktop icon layout is
/// left to the sign-in step (Explorer rewrites it at sign-out; plan 7.4, task 4.6). Explorer reads all of it at sign-in.
/// </summary>
public sealed class ExplorerRestore() : RegistryGroupRestore(WindowsSettings.Explorer)
{
    protected override bool Skip(SettingValue v, SettingsRestoreContext context) => v.Name.Equals("IconLayouts", StringComparison.OrdinalIgnoreCase);

    protected override void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct)
    {
        if (user.Files?.FirstOrDefault(f => f.Role == "Quick Access pins") is { } pins
            && SettingsWrite.File(context, pins, WindowsSettings.QuickAccessJumpList, b => b.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) is not null)
            context.Notes.Add("The Quick Access pins are back; Explorer shows them after you sign out and in again.");
        if (user.Values.Any(v => v.Name.Equals("IconLayouts", StringComparison.OrdinalIgnoreCase)))
            context.Notes.Add("The desktop icon positions are put back by the sign-in step (Explorer rewrites them when you sign out).");
        context.Notes.Add("Explorer's options take effect after you sign out and in again.");
    }
}

/// <summary>
/// Mouse and keyboard (task 4.4c): speed, buttons, pointer scheme, keyboard repeat, wheel and touchpad into the
/// signed-in user's hive. Windows reads them at sign-in; nothing acts as the caller.
/// </summary>
public sealed class InputRestore() : RegistryGroupRestore(WindowsSettings.Input)
{
    protected override void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct)
    {
        if (user.Facts?.TryGetValue("pointerScheme", out var scheme) == true)
            context.Notes.Add($"The pointer scheme \"{scheme}\" is set; a scheme with its own pointer files needs them installed again.");
        context.Notes.Add("Mouse and keyboard settings take effect the next time you sign in.");
    }
}

/// <summary>
/// Region, languages and keyboards (task 4.4d): formats, the language list and the keyboards (input methods) into the
/// signed-in user's hive. Language packs are not installed (Windows downloads them when the owner adds the language);
/// the time zone is the PC's and is only reported (Windows usually sets it by itself).
/// </summary>
public sealed class RegionRestore() : RegistryGroupRestore(WindowsSettings.Region)
{
    protected override void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct)
    {
        if (user.Facts?.TryGetValue("languages", out var languages) == true)
            context.Notes.Add($"Languages on the old PC: {languages}. A language this PC does not have yet: add it in Settings > Time & language > Language & region.");
        context.Notes.Add("Formats and keyboards take effect the next time you sign in.");
    }

    protected override void Machine(SettingsRestoreContext context, SettingsPayload payload, CancellationToken ct)
    {
        if (payload.Facts?.TryGetValue("timeZone", out var zone) == true)
            context.Notes.Add($"The old PC's time zone was \"{zone}\": check it in Settings > Time & language > Date & time (it is not changed here).");
    }
}

/// <summary>
/// Accessibility (task 4.4e): Narrator, magnifier, contrast, text size, keyboard and mouse aids and the Windows tools
/// that start at sign-in, into the signed-in user's hive. Windows applies them at sign-in; nothing acts as the caller.
/// </summary>
public sealed class AccessibilityRestore() : RegistryGroupRestore(WindowsSettings.Accessibility)
{
    protected override void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct)
    {
        if (user.Facts?.TryGetValue("textSize", out var size) == true) context.Notes.Add($"Text size {size} is set.");
        context.Notes.Add("Accessibility settings take effect the next time you sign in.");
    }
}

/// <summary>The groups whose restore is built, by id (the rest are restored in later steps or are checklist only).</summary>
public static class SettingsRestores
{
    public static IReadOnlyDictionary<string, ISettingsRestore> All { get; } = new ISettingsRestore[]
    {
        new AppearanceRestore(),
        new ExplorerRestore(),
        new InputRestore(),
        new RegionRestore(),
        new AccessibilityRestore(),
    }.ToDictionary(r => r.GroupId, StringComparer.Ordinal);
}
