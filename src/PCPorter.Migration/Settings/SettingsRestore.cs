using System.Buffers.Binary;
using System.Globalization;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Settings;

/// <summary>What a group's restore needs besides the target: tools that act on this PC's machine-wide state (fakes in tests).</summary>
/// <param name="Tasks">Scheduled tasks (startup group); null: tasks go on the checklist.</param>
/// <param name="Power">The PC's active power plan (power group); null: the plan goes on the checklist.</param>
public sealed record SettingsRestoreTools(ITaskScheduler? Tasks = null, IPowerPlans? Power = null);

/// <summary>One settings action being restored: the group's payload, and for a user's part their pair (the signed-in account).</summary>
/// <param name="Json">The group's payload (backup.db, item "settings", key = the group id).</param>
/// <param name="User">The old user whose part this is; null for the PC's part.</param>
/// <param name="Account">The account the user is paired with (always the signed-in one: other pairs wait for Finish my move).</param>
public sealed record SettingsRestoreContext(RestoreContext Restore, string Json, string? User, string? UserSid, NewPcAccount? Account, SettingsRestoreTools Tools)
{
    public ITargetSystem Target => Restore.Target;
    public List<string> Notes { get; } = [];
}

/// <summary>The restore half of one settings group (tasks 4.4a-h, 4.5). Its changes go through the target (journalled).</summary>
public interface ISettingsRestore
{
    string GroupId { get; }
    /// <returns>An undo record when the group did something only it can take back (a scheduled task, a power plan); else null.</returns>
    UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct);
    void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct);
}

/// <summary>Turning a backed-up value back into registry data, and the checks every group's restore makes.</summary>
public static class SettingsWrite
{
    /// <summary>The value as the old PC stored it; null for a type that is never written (a link, an unknown type) or damaged data.</summary>
    public static TargetValue? ToTarget(SettingValue v)
    {
        try
        {
            return v.Type switch
            {
                RegType.String or RegType.ExpandString when v.Text is { } t => new TargetValue(v.Type, RegValueDecoder.EncodeString(t)),
                RegType.DWord when Number(v.Text) is { } n => new TargetValue(RegType.DWord, RegValueDecoder.EncodeDWord(unchecked((uint)n))),
                RegType.DWordBigEndian when Number(v.Text) is { } n => new TargetValue(RegType.DWordBigEndian, BigEndian(unchecked((uint)n))),
                RegType.QWord when Number(v.Text) is { } n => new TargetValue(RegType.QWord, RegValueDecoder.EncodeQWord(unchecked((ulong)n))),
                RegType.MultiString when v.Items is { } items => new TargetValue(RegType.MultiString, RegValueDecoder.EncodeMulti(items)),
                RegType.Binary or RegType.None when v.Data is { } d => new TargetValue(v.Type, Convert.FromBase64String(d)),
                _ => null,
            };
        }
        catch (FormatException) { return null; }
    }

    static long? Number(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    static byte[] BigEndian(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    /// <summary>"HKCU\Control Panel\Desktop" -> "Control Panel\Desktop"; null when it is not a user key.</summary>
    public static string? UserKey(string key) => key.StartsWith(SettingsRead.UserLabel + "\\", StringComparison.OrdinalIgnoreCase) ? key[(SettingsRead.UserLabel.Length + 1)..] : null;

    /// <summary>
    /// Writes the user's values the group picks (anything else in a payload, from a tampered backup, is left alone with
    /// a note) to the signed-in user's hive. <paramref name="skip"/> leaves out values the group handles itself.
    /// </summary>
    /// <returns>How many values were written.</returns>
    public static int UserValues(SettingsRestoreContext context, IEnumerable<SettingValue> values, Func<string, string, bool> allowed,
        Func<SettingValue, bool>? skip = null)
    {
        int n = 0, refused = 0;
        foreach (var v in values)
        {
            if (skip?.Invoke(v) == true) continue;
            if (UserKey(v.Key) is not { } key || !allowed(key, v.Name)) { refused++; continue; }
            if (ToTarget(v) is not { } value) { context.Notes.Add($"{v.Key}\\{v.Name} could not be read from the backup; it was left as it is."); continue; }
            context.Target.SetValue(RegistryRoot.User, key, v.Name, value);
            n++;
        }
        if (refused > 0) context.Notes.Add($"{refused} value(s) in the backup are not part of this group; they were left alone.");
        return n;
    }

    /// <summary>A value the group's registry picks name (the key itself with its listed names, or a subkey within the pick's depth).</summary>
    public static bool Picked(RegistryGroup group, string key, string name) => group.Picks.Any(p =>
        p.Hive == Hive.NtUser && (string.Equals(key, p.Path, StringComparison.OrdinalIgnoreCase)
            ? p.Names is null || p.Names.Contains(name, StringComparer.OrdinalIgnoreCase)
            : p.Depth > 0 && key.StartsWith(p.Path + "\\", StringComparison.OrdinalIgnoreCase) && key[(p.Path.Length + 1)..].Split('\\').Length <= p.Depth));

    /// <summary>
    /// A file a setting needs (wallpaper, font, sound), from the backup into the paired account's profile at
    /// <paramref name="profileRelative"/>; its SHA-256 and header are checked again. Overwrites (journalled).
    /// </summary>
    /// <returns>The full path written; null with a note when the backup's copy is not what it should be.</returns>
    public static string? File(SettingsRestoreContext context, SettingFile file, string profileRelative, Func<ReadOnlySpan<byte>, bool> looksRight)
    {
        if (context.Account is not { } account) return null;
        byte[] bytes;
        try
        {
            using var s = context.Restore.Backup.OpenStored(file.StoredAt);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Notes.Add($"The {file.Role} could not be read from the backup: {e.Message}");
            return null;
        }
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != file.Sha256 || !looksRight(bytes))
        {
            context.Notes.Add($"The {file.Role} in the backup is not the file that was saved; it was not restored.");
            return null;
        }
        var dest = TargetRules.CheckFile(account.ProfilePath.TrimEnd('\\') + "\\" + profileRelative);
        context.Target.WriteFile(dest, new MemoryStream(bytes, writable: false));
        return dest;
    }

    /// <summary>Where PCPorter keeps the files settings point at, in the paired profile.</summary>
    public const string SettingsFiles = @"AppData\Roaming\PCPorter\From old PC";
}

/// <summary>
/// A registry settings group's restore: the user's picked values into the signed-in user's hive, plus what the group
/// adds (<see cref="Extra"/>, files, caller operations) and leaves out (<see cref="Skip"/>). Machine-wide values are not
/// written (none of these keys is on the machine allowlist): <see cref="Machine"/> says what the owner does instead.
/// </summary>
public class RegistryGroupRestore(RegistryGroup group) : ISettingsRestore
{
    public RegistryGroup Group => group;
    public string GroupId => group.Id;

    protected virtual bool Skip(SettingValue v, SettingsRestoreContext context) => false;
    protected virtual bool Allowed(string key, string name) => SettingsWrite.Picked(group, key, name);
    protected virtual void Extra(SettingsRestoreContext context, SettingsUser user, CancellationToken ct) { }
    protected virtual void Machine(SettingsRestoreContext context, SettingsPayload payload, CancellationToken ct) { }

    public virtual UndoRecord? Restore(SettingsRestoreContext context, CancellationToken ct)
    {
        var payload = ItemJson.Read<SettingsPayload>(context.Json);
        if (context.User is null) { Machine(context, payload, ct); return null; }
        var user = payload.Users.FirstOrDefault(u => u.User == context.User) ?? throw new InvalidDataException("The backup does not hold this user's settings for the group.");
        var n = SettingsWrite.UserValues(context, user.Values, Allowed, v => Skip(v, context));
        Extra(context, user, ct);
        context.Notes.Insert(0, $"{n} setting(s) restored.");
        return null;
    }

    public virtual void Undo(RestoreContext context, SettingsRestoreTools tools, UndoRecord undo, CancellationToken ct) { }

    /// <summary>When PCPorter runs as the signed-in user: refreshes what Windows only reads at sign-in; else a note.</summary>
    protected static void Refresh(SettingsRestoreContext context, CallerOperation op, string what)
    {
        if (context.Target.CallerIsUser) context.Target.ActAsCaller(op);
        else context.Notes.Add($"{what} takes effect the next time you sign in (PCPorter runs as another account, so it does not refresh yours).");
    }
}
