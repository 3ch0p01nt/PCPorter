using System.Globalization;
using System.Security.Cryptography;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Settings;

/// <summary>
/// One registry value as the old PC had it. Strings and numbers are kept as <see cref="Text"/>, lists as
/// <see cref="Items"/>, anything else as base64 <see cref="Data"/>.
/// </summary>
/// <param name="Key">With its hive: HKCU\Control Panel\Desktop, HKLM\SYSTEM\CurrentControlSet\..., HKLM\SOFTWARE\...</param>
public sealed record SettingValue(string Key, string Name, RegType Type, string? Text = null, IReadOnlyList<string>? Items = null, string? Data = null);

/// <summary>A file a setting needs (wallpaper, font, sound), copied into the backup.</summary>
/// <param name="StoredAt">Relative to the backup folder (settings\appearance\bob\wallpaper.jpg).</param>
public sealed record SettingFile(string Role, string OriginalPath, string StoredAt, long Size, string Sha256);

/// <summary>One user's part of a settings group.</summary>
public sealed record SettingsUser(string User, string? Sid, IReadOnlyList<SettingValue> Values)
{
    public IReadOnlyList<SettingFile>? Files { get; init; }
    /// <summary>What the values mean in plain words (theme name, resolution), sorted by key.</summary>
    public IReadOnlyDictionary<string, string>? Facts { get; init; }
}

/// <summary>A registry-based settings group (item "settings", key = the group id): per user, and machine-wide values.</summary>
public sealed record SettingsPayload(string Group, IReadOnlyList<SettingsUser> Users, IReadOnlyList<SettingValue> Machine, IReadOnlyList<string> Notes)
{
    public IReadOnlyDictionary<string, string>? Facts { get; init; }
}

/// <summary>Helpers a group may use that act on this PC (never in tests: fakes there).</summary>
/// <param name="Signatures">Signature checks of startup programs (offline: the old PC's catalogs).</param>
/// <param name="StartLayout">Live old PC only: exports the Start pins of the account PCPorter runs as (<see cref="PowerShellStartLayoutExporter"/>).</param>
public sealed record SettingsTools(ISignatureChecker? Signatures = null, IStartLayoutExporter? StartLayout = null);

/// <summary>What a settings group reads and where it writes its files.</summary>
/// <param name="Users">The users whose settings are kept (those whose profile is backed up).</param>
/// <param name="BackupFolder">The backup; files go under settings\&lt;group&gt;\ in it.</param>
/// <param name="WorkFolder">The case's private work folder on this PC (exports land here first).</param>
public sealed record SettingsContext(ISystemSource OldPc, IReadOnlyList<UserProfile> Users, string BackupFolder, string WorkFolder, SettingsTools Tools)
{
    public ISignatureChecker Signatures => Tools.Signatures ?? new NoSignatureChecker();

    public IRegKey? UserHive(UserProfile user) => OldPc.OpenHive(Hive.NtUser, user);

    /// <summary>The old PC's current control set (ControlSet001...) in its SYSTEM hive.</summary>
    public IRegKey? ControlSet() => OldPc.OpenHive(Hive.System)?.Open(OldPc.CurrentControlSet() ?? "ControlSet001");
}

/// <summary>One group of Windows settings (plan 7.4; the same groups as the restore tasks 4.4a-h).</summary>
public interface ISettingsGroup
{
    /// <summary>Lowercase letters and dashes; the payload key in backup.db and the folder under settings\.</summary>
    string Id { get; }
    string Label { get; }
    /// <returns>The group's payload as JSON (<see cref="ItemJson"/>).</returns>
    string Read(SettingsContext context, IList<string> notes, CancellationToken ct);
}

/// <summary>
/// The Windows settings item (plan 7.4, 7.5): every group's settings of each backed-up user, read-only from the old
/// PC's registry and files (live: the running PC's hives; old drive: its hive files), into one payload per group.
/// </summary>
/// <param name="restoreTools">What the restore of some groups needs on this PC (scheduled tasks, the power plan); fakes in tests.</param>
public sealed class SettingsItem(IReadOnlyList<ISettingsGroup>? groups = null, SettingsTools? tools = null, SettingsRestoreTools? restoreTools = null)
    : IBackupItem, IRestoreItem
{
    public const string ItemId = "settings";

    readonly IReadOnlyList<ISettingsGroup> _groups = groups ?? WindowsSettings.Groups;
    readonly SettingsTools _tools = tools ?? new SettingsTools();
    readonly SettingsRestoreTools _restoreTools = restoreTools ?? new SettingsRestoreTools();

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Settings;

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) =>
        context.OldPc is null ? [] : _groups.Select(g => new PlanEntry(Id, g.Id, g.Label)).ToList();

    /// <summary>
    /// Windows settings per group (plan 7.4): applied now for the old user paired with the signed-in account, by Finish my
    /// move for other accounts (no other user's hive is loaded); machine-wide values (fonts, environment) once for this PC.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        var list = new List<RestoreAction>();
        foreach (var group in _groups)
        {
            ct.ThrowIfCancellationRequested();
            if (context.Backup.Payload(Id, group.Id) is not { } json) continue;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool any = false;
            if (root.TryGetProperty("users", out var users) && users.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var u in users.EnumerateArray())
                {
                    var name = u.TryGetProperty("user", out var n) ? n.GetString() : null;
                    var sid = u.TryGetProperty("sid", out var s) ? s.GetString() : null;
                    var (now, why) = Migration.Restore.RestorePreviews.SettingsFor(context, sid, name);
                    list.Add(new RestoreAction(Id, $"{group.Id}:{name}", $"{group.Label} ({name})", ItemJson.Write(new { group = group.Id, user = name }), now)
                    {
                        Group = group.Id, GroupLabel = group.Label, Locked = !now, Reason = why,
                    });
                    any = true;
                }
            if (root.TryGetProperty("machine", out var machine) && machine.ValueKind == System.Text.Json.JsonValueKind.Array && machine.GetArrayLength() > 0)
            {
                list.Add(new RestoreAction(Id, $"{group.Id}:machine", $"{group.Label} (this PC)", ItemJson.Write(new { group = group.Id, machine = true }), !context.Finishing)
                {
                    Group = group.Id, GroupLabel = group.Label, Locked = context.Finishing, Reason = context.Finishing ? ForThePc : null,
                });
                any = true;
            }
            if (any) continue;
            // A group of the PC with per-user parts (mapped drives, printers, startup apps): Finish my move does the signed-in user's part.
            if (context.Finishing && context.Pairs.FirstOrDefault(p => p.Mode == Migration.Restore.PairMode.Pair)?.Old.Name is { } me)
                list.Add(new RestoreAction(Id, $"{group.Id}:{me}", $"{group.Label} ({me})", ItemJson.Write(new { group = group.Id, user = me }), true) { Group = group.Id, GroupLabel = group.Label });
            else
                list.Add(new RestoreAction(Id, group.Id, group.Label, ItemJson.Write(new { group = group.Id }), !context.Finishing)
                {
                    Group = group.Id, GroupLabel = group.Label, Locked = context.Finishing, Reason = context.Finishing ? ForThePc : null,
                });
        }
        return list;
    }

    /// <summary>Why a PC-wide step is locked in Finish my move.</summary>
    public const string ForThePc = "For the whole PC: the main restore does this, not Finish my move.";

    // ---- restore (tasks 4.4a-h, 4.5) ----

    public RestorePhase Phase => RestorePhase.Settings;

    /// <summary>
    /// One group's part for one user (always the old user paired with the signed-in account: the review locks the rest
    /// for Finish my move) or for the PC, through the group's restore (<see cref="SettingsRestores"/>). Registry values go
    /// to HKEY_USERS\&lt;signed-in SID&gt; (right whichever account runs PCPorter); what acts as the caller is done only
    /// when that is the signed-in user, else it waits for their next sign-in or Finish my move.
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var step = ItemJson.Read<StepJson>(action.Json);
        if (!SettingsRestores.All.TryGetValue(step.Group, out var restore))
            return ActionResult.Failed("PCPorter does not restore this group yet; it is on the checklist.");
        if (context.Backup.Payload(Id, step.Group) is not { } json) return ActionResult.Failed("The backup does not hold these settings any more.");
        string? sid = null;
        NewPcAccount? account = null;
        if (step.User is { } user)
        {
            sid = SidOf(json, user);
            var (now, why) = Migration.Restore.RestorePreviews.SettingsFor(context, sid, user);
            if (!now) return ActionResult.Failed(why ?? "This old user is not paired with the account signed in now.");
            account = Migration.Restore.RestorePreviews.PairOf(context, sid, user)?.Account;
        }
        var settings = new SettingsRestoreContext(context, json, step.User, sid, account, _restoreTools);
        var undo = restore.Restore(settings, ct);
        return new ActionResult(true, null, undo is null ? null : undo with { ItemId = Id, Key = step.Group + ":" + undo.Key }) { Notes = settings.Notes };
    }

    /// <summary>What only a group can take back (a scheduled task, a power plan); its registry and file changes are undone by the journal.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct)
    {
        var group = undo.Key.Split(':', 2)[0];
        if (!SettingsRestores.All.TryGetValue(group, out var restore)) throw new InvalidOperationException($"No restore for the settings group \"{group}\".");
        restore.Undo(context, _restoreTools, undo with { Key = undo.Key[(group.Length + 1)..] }, ct);
    }

    static string? SidOf(string json, string user)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        foreach (var u in users.EnumerateArray())
            if (u.TryGetProperty("user", out var n) && n.GetString() == user)
                return u.TryGetProperty("sid", out var s) ? s.GetString() : null;
        return null;
    }

    sealed record StepJson(string Group, string? User, bool? Machine);

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var settings = For(context, _tools);
        var wanted = selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var notes = new List<string>();
        foreach (var group in _groups.Where(g => wanted.Contains(g.Id)))
        {
            ct.ThrowIfCancellationRequested();
            store.SavePayload(Id, group.Id, group.Read(settings, notes, ct));
        }
        return new ItemResult(notes);
    }

    /// <summary>The settings view of a backup run: the users whose profile is backed up.</summary>
    public static SettingsContext For(BackupContext context, SettingsTools tools)
    {
        var oldPc = context.RequireOldPc();
        var profiles = context.Source.Roots.Where(r => r.Kind == RootKind.Profile).Select(r => r.OriginalPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var users = oldPc.Users.Where(u => u.OriginalPath is { } p && profiles.Contains(p)).ToList();
        return new SettingsContext(oldPc, users, context.BackupFolder, context.WorkFolder, tools);
    }
}

/// <summary>Reading registry values and copying setting files, shared by the groups. Read-only on the old PC.</summary>
public static class SettingsRead
{
    public const string UserLabel = "HKCU", SoftwareLabel = @"HKLM\SOFTWARE", SystemLabel = @"HKLM\SYSTEM\CurrentControlSet";
    const int MaxValues = 4000, MaxValueBytes = 64 * 1024;

    /// <summary>The values of <paramref name="path"/> under <paramref name="root"/> (all, or only <paramref name="names"/>), and its subkeys' down to <paramref name="depth"/>.</summary>
    public static void Values(List<SettingValue> into, IRegKey? root, string label, string path, IReadOnlyCollection<string>? names = null, int depth = 0)
    {
        if (root?.Open(path) is { } key) Walk(into, key, label + "\\" + path, names, depth);
    }

    static void Walk(List<SettingValue> into, IRegKey key, string keyPath, IReadOnlyCollection<string>? names, int depth)
    {
        var valueNames = names ?? key.ValueNames.ToList();
        foreach (var name in valueNames.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (into.Count >= MaxValues) return;
            if (key.GetRaw(name) is { } v && v.Raw.Length <= MaxValueBytes) into.Add(Of(keyPath, name, v));
        }
        if (depth <= 0) return;
        foreach (var sub in key.SubKeys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
            Walk(into, sub, keyPath + "\\" + sub.Name, null, depth - 1);
    }

    public static SettingValue Of(string key, string name, (RegType Type, byte[] Raw) v) => v.Type switch
    {
        RegType.String or RegType.ExpandString => new(key, name, v.Type, Text: RegValueDecoder.AsString(v)),
        RegType.DWord or RegType.QWord or RegType.DWordBigEndian when RegValueDecoder.AsNumber(v) is { } n =>
            new(key, name, v.Type, Text: n.ToString(CultureInfo.InvariantCulture)),
        RegType.MultiString => new(key, name, v.Type, Items: RegValueDecoder.AsMulti(v)),
        _ => new(key, name, v.Type, Data: Convert.ToBase64String(v.Raw)),
    };

    /// <summary>
    /// Copies one file a setting needs into settings\&lt;group&gt;\&lt;user&gt;\&lt;name&gt; when it exists, is at most
    /// <paramref name="maxBytes"/> and passes <paramref name="looksRight"/> (its header); else a note and null.
    /// </summary>
    /// <param name="readPath">Where it is read here (mapped onto the old PC).</param>
    /// <param name="originalPath">Where the old PC had it.</param>
    public static SettingFile? Keep(SettingsContext context, string group, string user, string role, string? readPath, string originalPath,
        string storedName, long maxBytes, Func<ReadOnlySpan<byte>, bool> looksRight, IList<string> notes)
    {
        if (readPath is null || !SourcePresence.IsFile(readPath)) return null;
        byte[] bytes;
        try { bytes = SourceFiles.ReadAllBytes(readPath, maxBytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notes.Add($"The {role} of {user} ({originalPath}) could not be read: {e.Message}");
            return null;
        }
        if (!looksRight(bytes))
        {
            notes.Add($"The {role} of {user} ({originalPath}) is not the kind of file it should be; it was not kept.");
            return null;
        }
        var stored = Path.Combine(SettingsItem.ItemId, group, NameMap.Safe(user).Name, NameMap.Safe(storedName).Name);
        var target = Path.Combine(context.BackupFolder, stored);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = target + Copier.PartialSuffix;
        File.WriteAllBytes(partial, bytes);
        File.Move(partial, target, overwrite: true);
        return new SettingFile(role, originalPath, stored, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    /// <summary>JPEG, PNG, BMP, GIF or WebP by its first bytes.</summary>
    public static bool IsImage(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) || b.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G'])
        || b.StartsWith("BM"u8) || b.StartsWith("GIF8"u8) || (b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8));

    /// <summary>Text without NUL bytes in its first 4 KB (a .theme file), UTF-8 or UTF-16 with a byte order mark.</summary>
    public static bool IsText(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || b[..Math.Min(b.Length, 4096)].IndexOf((byte)0) < 0;
}
