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

/// <summary>
/// Environment variables (task 4.4f, plan 7.4): merged, never overwritten. A variable this PC does not have is added;
/// one it has with another value keeps this PC's (noted); PATH gets the old PC's folders it lacks appended at the
/// end, nothing removed or reordered. Every variable is judged again here (<see cref="EnvironmentGroup.Decide"/>), so
/// a tampered backup cannot bring a logon script, a code-loading variable or one of Windows' own. The user's go to
/// their hive, the PC's to Session Manager\Environment (an allowlisted machine key).
/// </summary>
public sealed class EnvironmentRestore : ISettingsRestore
{
    public const string UserKey = "Environment", MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    public string GroupId => EnvironmentGroup.GroupId;

    public UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        var payload = ItemJson.Read<EnvironmentPayload>(context.Json);
        var (root, key, variables) = context.User is { } name
            ? (RegistryRoot.User, UserKey, (payload.Users.FirstOrDefault(u => u.User == name) ?? throw new InvalidDataException("The backup does not hold this user's variables.")).Variables)
            : (RegistryRoot.Machine, MachineKey, payload.Machine);
        int added = 0, kept = 0;
        foreach (var v in variables)
        {
            ct.ThrowIfCancellationRequested();
            if (v.Value is null) { context.Notes.Add($"{v.Name} looked like a password or key and was not kept: set it again by hand."); continue; }
            var judged = EnvironmentGroup.Decide(v.Name, v.Type, v.Value);
            if (!judged.Restore || v.Type is not (RegType.String or RegType.ExpandString)) continue;
            var current = context.Target.GetValue(root, key, v.Name);
            var now = current is null ? null : RegValueDecoder.AsString((current.Type, current.Data));
            if (judged.PathEntries is { } entries)
            {
                var have = (now ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                var missing = entries.Where(e => !have.Any(h => SameFolder(h, e))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (missing.Count == 0) continue;
                var merged = string.Join(';', have.Concat(missing));
                context.Target.SetValue(root, key, v.Name, new TargetValue(current?.Type ?? RegType.ExpandString, RegValueDecoder.EncodeString(merged)));
                context.Notes.Add($"{missing.Count} folder(s) of the old PC added at the end of {v.Name}.");
                added++;
            }
            else if (now is null)
            {
                context.Target.SetValue(root, key, v.Name, new TargetValue(v.Type, RegValueDecoder.EncodeString(v.Value)));
                added++;
            }
            else if (!string.Equals(now, v.Value, StringComparison.Ordinal))
            {
                context.Notes.Add($"{v.Name} is set differently on this PC; this PC's value is kept (the old one was \"{v.Value}\").");
                kept++;
            }
        }
        context.Notes.Insert(0, $"{added} variable(s) added or extended, {kept} kept as they are. Programs started after you sign in again see them.");
        return null;
    }

    public void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct) { }

    static bool SameFolder(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The user's own fonts (task 4.4f): each kept font file (its header checked again) into the paired profile's
/// %LocalAppData%\Microsoft\Windows\Fonts, registered for that user in their Fonts key. Fonts that were not kept are
/// noted. Windows loads them at sign-in.
/// </summary>
public sealed class FontsRestore : ISettingsRestore
{
    public const string FontsKey = @"Software\Microsoft\Windows NT\CurrentVersion\Fonts", FontsFolder = @"AppData\Local\Microsoft\Windows\Fonts";

    public string GroupId => FontsGroup.GroupId;

    public UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        var payload = ItemJson.Read<FontsPayload>(context.Json);
        var user = payload.Users.FirstOrDefault(u => u.User == context.User) ?? throw new InvalidDataException("The backup does not hold this user's fonts.");
        int n = 0;
        foreach (var font in user.Fonts)
        {
            ct.ThrowIfCancellationRequested();
            if (font.Kept is not { } file) { context.Notes.Add($"{font.Name}: {font.Skipped ?? "not kept"}"); continue; }
            var fileName = Path.GetFileName(font.File);
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (fileName.Length == 0 || ext is not (".ttf" or ".otf" or ".ttc") || font.Name.Length == 0 || font.Name.Any(char.IsControl))
            {
                context.Notes.Add($"{font.Name} is not a font PCPorter restores.");
                continue;
            }
            if (SettingsWrite.File(context, file, FontsFolder + "\\" + fileName, b => FontsGroup.IsFont(ext, b)) is not { } path) continue;
            context.Target.SetValue(RegistryRoot.User, FontsKey, font.Name, TargetValue.String(path));
            n++;
        }
        context.Notes.Insert(0, $"{n} font(s) installed for you; they show in apps after you sign in again.");
        return null;
    }

    public void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct) { }
}

/// <summary>
/// The power plan (task 4.4g): one of Windows' own plans is made active again through powercfg (the PC's plan, the
/// same whoever runs PCPorter; undo switches back to the plan this PC had). A custom plan is not recreated: the
/// owner gets its name and makes it by hand.
/// </summary>
public sealed class PowerRestore : ISettingsRestore
{
    public string GroupId => WindowsSettings.Power.Id;

    public UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        var payload = ItemJson.Read<SettingsPayload>(context.Json);
        var facts = payload.Facts ?? new Dictionary<string, string>();
        var name = facts.GetValueOrDefault("activePlan") ?? "a plan";
        var active = payload.Machine.FirstOrDefault(v => v.Name.Equals("ActivePowerScheme", StringComparison.OrdinalIgnoreCase))?.Text;
        if (WindowsPowerPlans.PlanId(active) is not { } id || WindowsSettings.BuiltInPlan(id) is null)
        {
            context.Notes.Add($"The old PC used its own power plan \"{name}\": make it again in Control Panel > Power Options (PCPorter does not recreate custom plans).");
            return null;
        }
        if (context.Tools.Power is not { } power)
        {
            context.Notes.Add($"Set the power plan to \"{name}\" in Control Panel > Power Options.");
            return null;
        }
        var before = power.Active();
        if (string.Equals(before, id, StringComparison.OrdinalIgnoreCase)) { context.Notes.Add($"\"{name}\" is already the power plan."); return null; }
        power.SetActive(id);
        context.Notes.Add($"The power plan is \"{name}\" again.");
        return before is null ? null : new UndoRecord("", "power-plan", before);
    }

    public void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct)
    {
        if (WindowsPowerPlans.PlanId(undo.Json) is not { } previous) throw new InvalidDataException("The undo record does not name a power plan.");
        (tools.Power ?? throw new InvalidOperationException("The power plan cannot be switched back here.")).SetActive(previous);
    }
}

/// <summary>
/// The sound scheme (task 4.4g): the scheme and each event's sound into the signed-in user's hive; sounds the old PC
/// had outside Windows' Media folder go into the paired profile and the events point there. Windows plays them from
/// the next sign-in.
/// </summary>
public sealed class SoundRestore() : RegistryGroupRestore(WindowsSettings.Sound)
{
    const string Apps = @"AppEvents\Schemes\Apps\";

    protected override bool Allowed(string key, string name) =>
        base.Allowed(key, name) || (name.Length == 0 && key.StartsWith(Apps, StringComparison.OrdinalIgnoreCase)
                                    && key[Apps.Length..].Split('\\') is [{ Length: > 0 }, { Length: > 0 }, ".Current"]);

    /// <summary>Events that point at a kept sound file are written with the file's new place (in <see cref="Extra"/>).</summary>
    protected override bool Skip(SettingValue v, SettingsRestoreContext context) => false;

    public override UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        if (context.User is null) return base.Restore(context, ct);
        var payload = ItemJson.Read<SettingsPayload>(context.Json);
        var user = payload.Users.FirstOrDefault(u => u.User == context.User) ?? throw new InvalidDataException("The backup does not hold this user's sounds.");
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in user.Files ?? [])
            if (f.Role == "sound" && SettingsWrite.File(context, f, SettingsWrite.SettingsFiles + @"\Sounds\" + Path.GetFileName(f.StoredAt),
                    b => b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WAVE"u8)) is { } path)
                moved[f.OriginalPath] = path;
        var values = user.Values.Select(v => v.Text is { } t && moved.TryGetValue(t, out var to) ? v with { Text = to, Type = RegType.String } : v).ToList();
        var n = SettingsWrite.UserValues(context, values, Allowed);
        if (user.Facts?.TryGetValue("scheme", out var scheme) == true) context.Notes.Add($"Sound scheme: {scheme}.");
        context.Notes.Insert(0, $"{n} sound setting(s) restored, {moved.Count} sound file(s) put back; they play from your next sign-in.");
        return null;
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
        new EnvironmentRestore(),
        new FontsRestore(),
        new PowerRestore(),
        new SoundRestore(),
    }.ToDictionary(r => r.GroupId, StringComparer.Ordinal);
}
