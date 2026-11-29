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

/// <summary>The groups whose restore is built, by id (the rest are restored in later steps or are checklist only).</summary>
public static class SettingsRestores
{
    public static IReadOnlyDictionary<string, ISettingsRestore> All { get; } = new ISettingsRestore[]
    {
        new AppearanceRestore(),
    }.ToDictionary(r => r.GroupId, StringComparer.Ordinal);
}
