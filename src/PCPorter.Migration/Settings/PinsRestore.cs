using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Settings;

/// <summary>What the new PC's Windows allows for pins (read from HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion).</summary>
/// <param name="ProOrBetter">Pro, Enterprise or Education: the Start and taskbar layout policies work (not on Home).</param>
/// <param name="ApplyOnce">ConfigureStartPins honours "applyOnce" (Windows 11 24H2 with KB5062660, build 26100.4770, or later).</param>
public sealed record PinsSupport(bool ProOrBetter, bool ApplyOnce, string? Edition, string? Build)
{
    const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static PinsSupport Of(ITargetSystem target)
    {
        string? Text(string name) => target.GetValue(RegistryRoot.Machine, CurrentVersion, name) is { } v ? RegValueDecoder.AsString((v.Type, v.Data)) : null;
        var edition = Text("EditionID");
        var buildText = Text("CurrentBuildNumber") ?? Text("CurrentBuild");
        var ubr = target.GetValue(RegistryRoot.Machine, CurrentVersion, "UBR") is { } u ? RegValueDecoder.AsNumber((u.Type, u.Data)) : null;
        bool pro = edition is { Length: > 0 } && !edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase);
        int build = int.TryParse(buildText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
        bool once = build > 26100 || build == 26100 && ubr >= 4770;
        return new PinsSupport(pro, pro && once, edition, buildText is null ? null : ubr is { } n ? $"{buildText}.{n}" : buildText);
    }
}

/// <summary>
/// Start and taskbar pins (task 4.6, plan 7.5, spike 0.9), best effort, for the old user paired with the signed-in
/// account. Start pins exported on the running old PC go into the user's ConfigureStartPins policy with "applyOnce"
/// (Pro or better, Windows 11 24H2 with KB5062660 or later); the taskbar pins whose shortcut is in the new PC's Start
/// menu go into a TaskbarLayoutModification.xml in the paired profile, named by the user's StartLayoutFile policy (Pro
/// or better). Both are lasting policies that would replace the owner's own pins later, so they are journalled and
/// taken back right after the first sign-in applied them (<see cref="SignOutFirst"/>), and by undo. Everything else
/// (Home, older builds, a backup from an old drive, pins whose app is not here) is a checklist note with the list.
/// start2.bin is never copied back (undocumented and build-bound). Registry values only, under HKEY_USERS\&lt;SID&gt;.
/// </summary>
public sealed class PinsRestore : ISettingsRestore
{
    public const string StartLayoutRole = "Start pins (Export-StartLayout)";
    const int MaxPins = 200;
    static readonly string[] PinKinds = ["desktopAppLink", "packagedAppId", "desktopAppId"];

    public string GroupId => PinsGroup.GroupId;

    public UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        var payload = ItemJson.Read<PinsPayload>(context.Json);
        if (context.User is null || context.Account is not { } account) return null;
        var user = payload.Users.FirstOrDefault(u => u.User == context.User) ?? throw new InvalidDataException("The backup does not hold this user's pins.");
        var support = PinsSupport.Of(context.Target);
        StartPins(context, user, support);
        Taskbar(context, user, account, support, ct);
        return null;
    }

    public void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct) { }

    static void StartPins(SettingsRestoreContext context, PinsUser user, PinsSupport support)
    {
        var list = user.StartPins is { Count: > 0 } pins ? string.Join(", ", pins.Take(20).Select(Short)) + (pins.Count > 20 ? ", ..." : "") : null;
        if (user.Files?.FirstOrDefault(f => f.Role == StartLayoutRole) is not { } file || list is null)
        {
            context.Notes.Add("Start pins could not be carried over (they come only from the running old PC): pin your apps to Start again.");
            return;
        }
        if (!support.ApplyOnce)
        {
            context.Notes.Add($"Pin these to Start again (Windows {(support.ProOrBetter ? "on this build" : "Home")} does not let PCPorter set them once): {list}.");
            return;
        }
        byte[] bytes;
        try
        {
            using var s = context.Restore.Backup.OpenStored(file.StoredAt);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { context.Notes.Add($"The Start pins could not be read from the backup: {e.Message}"); return; }
        if (bytes.Length > 1 << 20 || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != file.Sha256 || Policy(bytes) is not { } json)
        {
            context.Notes.Add($"The Start pins in the backup are not the file that was saved; pin these again: {list}.");
            return;
        }
        context.Target.SetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.ConfigureStartPins, TargetValue.String(json));
        context.Notes.Add("Start pins: Windows puts the old PC's pins on Start the next time you sign in; PCPorter then removes the setting, so you can change them freely.");
    }

    /// <summary>
    /// The ConfigureStartPins value: the export's pins (only the documented kinds, plain strings) and "applyOnce", so
    /// Windows applies the list once and the owner can change it afterwards. Null when it is not a Start layout.
    /// </summary>
    public static string? Policy(byte[] export)
    {
        try
        {
            using var doc = JsonDocument.Parse(export, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("pinnedList", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var pins = new List<Dictionary<string, string>>();
            foreach (var pin in list.EnumerateArray().Take(MaxPins))
            {
                if (pin.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in pin.EnumerateObject())
                    if (PinKinds.Contains(p.Name, StringComparer.Ordinal) && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 and <= 1024 } v && !v.Any(char.IsControl))
                    {
                        pins.Add(new Dictionary<string, string> { [p.Name] = v });
                        break;
                    }
            }
            return pins.Count == 0 ? null : JsonSerializer.Serialize(new { pinnedList = pins, applyOnce = true });
        }
        catch (JsonException) { return null; }
    }

    static void Taskbar(SettingsRestoreContext context, PinsUser user, NewPcAccount account, PinsSupport support, CancellationToken ct)
    {
        if (user.Taskbar.Count == 0) return;
        var found = new List<(string Pin, string Link)>();
        var missing = new List<string>();
        foreach (var pin in user.Taskbar.Take(MaxPins))
        {
            ct.ThrowIfCancellationRequested();
            if (Link(context, account, pin.Name) is { } link) found.Add((pin.Name, link));
            else missing.Add(pin.Name);
        }
        if (!support.ProOrBetter || found.Count == 0)
        {
            context.Notes.Add($"Pin these to the taskbar again: {string.Join(", ", user.Taskbar.Select(p => p.Name))}.");
            return;
        }
        var path = TargetRules.CheckFile(account.ProfilePath.TrimEnd('\\') + "\\" + SignOutFirst.TaskbarXml);
        context.Target.WriteFile(path, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(TaskbarXml(found.Select(f => f.Link)))));
        context.Target.SetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.StartLayoutFile, new TargetValue(RegType.ExpandString, RegValueDecoder.EncodeString(path)));
        context.Target.SetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.LockedStartLayout, TargetValue.DWord(1));
        context.Notes.Add($"Taskbar: {found.Count} pin(s) come back the next time you sign in; PCPorter then removes the layout setting, so you can change them freely.");
        if (missing.Count > 0) context.Notes.Add($"Pin these to the taskbar again once their apps are installed: {string.Join(", ", missing)}.");
    }

    /// <summary>The pin's shortcut in the new PC's Start menu (the user's, then all users'), as the layout names it; null when it is not here.</summary>
    static string? Link(SettingsRestoreContext context, NewPcAccount account, string name)
    {
        if (name.Length is 0 or > 200 || name is "." or ".." || name.Any(c => char.IsControl(c) || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '%')) return null;
        var user = account.ProfilePath.TrimEnd('\\') + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\";
        const string allUsers = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\";
        foreach (var (folder, shown) in new[]
                 {
                     (user, @"%APPDATA%\Microsoft\Windows\Start Menu\Programs\"), (user + @"System Tools\", @"%APPDATA%\Microsoft\Windows\Start Menu\Programs\System Tools\"),
                     (allUsers, @"%ALLUSERSPROFILE%\Microsoft\Windows\Start Menu\Programs\"),
                 })
        {
            try { if (context.Target.FileExists(folder + name + ".lnk")) return shown + name + ".lnk"; }
            catch (TargetRefusedException) { return null; }
        }
        return null;
    }

    /// <summary>A Windows 11 taskbar layout (TaskbarLayoutModification.xml) that replaces the pins with these shortcuts.</summary>
    public static string TaskbarXml(IEnumerable<string> links)
    {
        XNamespace ns = "http://schemas.microsoft.com/Start/2014/LayoutModification";
        XNamespace layout = "http://schemas.microsoft.com/Start/2014/FullDefaultLayout";
        XNamespace taskbar = "http://schemas.microsoft.com/Start/2014/TaskbarLayout";
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "LayoutModificationTemplate", new XAttribute("Version", "1"),
                new XAttribute(XNamespace.Xmlns + "defaultlayout", layout), new XAttribute(XNamespace.Xmlns + "taskbar", taskbar),
                new XElement(ns + "CustomTaskbarLayoutCollection", new XAttribute("PinListPlacement", "Replace"),
                    new XElement(layout + "TaskbarLayout",
                        new XElement(taskbar + "TaskbarPinList", links.Select(l => new XElement(taskbar + "DesktopApp", new XAttribute("DesktopApplicationLinkPath", l))))))));
        using var sw = new Utf8Writer();
        doc.Save(sw);
        return sw.ToString();
    }

    static string Short(string pin) => pin.Contains('\\') ? Path.GetFileNameWithoutExtension(pin) : pin.Split('!')[0].Split('_')[0];

    sealed class Utf8Writer() : StringWriter(CultureInfo.InvariantCulture)
    {
        public override System.Text.Encoding Encoding => new System.Text.UTF8Encoding(false);
    }
}
