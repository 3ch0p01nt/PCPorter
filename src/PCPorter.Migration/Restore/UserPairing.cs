using System.Text.RegularExpressions;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>An account of the new PC that has signed in at least once (it has a ProfileList entry and a profile folder).</summary>
public sealed record NewPcAccount(string Sid, string Name, string ProfilePath);

/// <summary>
/// Pair: restored now into the signed-in user's real folders. FinishMyMove: another account of this PC; restored when
/// that user signs in and opens PCPorter. Folder: restored into the signed-in user's "From old PC\&lt;name&gt;" folder.
/// Skip: not restored.
/// </summary>
public enum PairMode { Pair, FinishMyMove, Folder, Skip }

/// <summary>Upload: keep the folder in OneDrive (it fits). LocalFolder: restore beside it, outside OneDrive.</summary>
public enum OneDriveChoice { Upload, LocalFolder }

/// <summary>A known folder of the paired user and where the old user's matching folder goes.</summary>
/// <param name="OldName">The folder in the old profile ("Documents").</param>
/// <param name="Path">Where it is on the new PC (User Shell Folders, expanded for that user).</param>
/// <param name="Bytes">What the backup holds for it.</param>
/// <param name="CloudFree">Free OneDrive space; null when unknown.</param>
/// <param name="LocalPath">With <see cref="OneDriveChoice.LocalFolder"/>: the local folder used instead.</param>
public sealed record FolderTarget(string OldName, string Path, bool InOneDrive, long Bytes, long? CloudFree = null, OneDriveChoice? Choice = null,
    string? LocalPath = null, string? Note = null)
{
    /// <summary>Where files really go: the local folder when chosen, else the known folder.</summary>
    public string Effective => Choice == OneDriveChoice.LocalFolder && LocalPath is not null ? LocalPath : Path;

    public string? Warning => InOneDrive
        ? $"{OldName} on this PC is in OneDrive: {Bytes / 1e9:0.##} GB would be uploaded, " +
          (CloudFree is { } f ? $"and OneDrive has {f / 1e9:0.##} GB free." : "and the free OneDrive space is unknown.") +
          " Restore to a local folder, or pause OneDrive first."
        : null;
}

/// <summary>One old user and where their files and settings go.</summary>
/// <param name="Prefix">The user's folder in the backup ("users\bob").</param>
public sealed record UserPair(BackupUser Old, string Prefix, PairMode Mode, NewPcAccount? Account, IReadOnlyList<FolderTarget> Folders, string? FolderRoot, string Why)
{
    /// <summary>
    /// Where a file of this user's profile goes (<paramref name="relPath"/> is the backup row's path, "users\bob\Documents\a.txt");
    /// null when it is not restored now (another account's move, skipped) or not this user's.
    /// </summary>
    public string? TargetFor(string relPath)
    {
        if (!relPath.StartsWith(Prefix + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = relPath[(Prefix.Length + 1)..];
        switch (Mode)
        {
            case PairMode.Folder: return System.IO.Path.Combine(FolderRoot!, rest);
            case PairMode.Pair:
                int slash = rest.IndexOf('\\');
                var top = slash < 0 ? rest : rest[..slash];
                if (slash > 0 && Folders.FirstOrDefault(f => f.OldName.Equals(top, StringComparison.OrdinalIgnoreCase)) is { } known)
                    return System.IO.Path.Combine(known.Effective, rest[(slash + 1)..]);
                return System.IO.Path.Combine(Account!.ProfilePath, rest);
            default: return null;
        }
    }
}

/// <summary>Free space in the paired user's OneDrive; null when unknown (no API, not signed in).</summary>
public interface ICloudSpace
{
    long? FreeBytes(NewPcAccount account);
}

public sealed class UnknownCloudSpace : ICloudSpace
{
    public static readonly UnknownCloudSpace Instance = new();
    public long? FreeBytes(NewPcAccount account) => null;
}

/// <summary>
/// User pairing (plan 7.1 pairing rules, task 3.4). Only accounts that signed in once are candidates (ProfileList), because
/// PCPorter never creates a profile folder. The old PC's main user (the largest profile) goes to the signed-in account;
/// another old user whose name matches another account goes to that account's "Finish my move"; the rest are restored
/// into a folder (or skipped, the owner's choice). The paired user's real folders come from their own User Shell Folders
/// (expanded with their profile and environment, not PCPorter's), and folders inside OneDrive get the size against the
/// free cloud space, with a local folder as the default whenever the upload does not clearly fit.
/// </summary>
public static partial class UserPairing
{
    public const string FromOldPc = "From old PC";
    public const string ShellFolders = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";

    /// <summary>The known folders restored by name: old profile folder, User Shell Folders value, default folder.</summary>
    public static readonly IReadOnlyList<(string OldName, string Value, string Default)> KnownFolders =
    [
        ("Desktop", "Desktop", "Desktop"),
        ("Documents", "Personal", "Documents"),
        ("Pictures", "My Pictures", "Pictures"),
        ("Music", "My Music", "Music"),
        ("Videos", "My Video", "Videos"),
        ("Downloads", "{374DE290-123F-4565-9164-39C4925E467B}", "Downloads"),
        ("Favorites", "Favorites", "Favorites"),
    ];

    [GeneratedRegex(@"^S-1-(5-21|12-1)(-\d+)+$", RegexOptions.CultureInvariant)] private static partial Regex UserSid();

    /// <summary>The ProfileList accounts (HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList) that are people: local, domain and Entra ID users.</summary>
    /// <param name="software">The new PC's SOFTWARE hive (live: <c>LiveRegKey.Open(RegistryHive.LocalMachine, "SOFTWARE")</c>).</param>
    /// <param name="systemDrive">%SystemDrive% for ProfileImagePath (live: Environment's).</param>
    public static IReadOnlyList<NewPcAccount> Accounts(IRegKey? software, string systemDrive = "C:")
    {
        var list = new List<NewPcAccount>();
        if (software?.Open(@"Microsoft\Windows NT\CurrentVersion\ProfileList") is not { } profiles) return list;
        foreach (var k in profiles.SubKeys)
        {
            if (!UserSid().IsMatch(k.Name)) continue;                              // system accounts, ".bak" copies
            if (k.GetString("ProfileImagePath") is not { Length: > 0 } image) continue;
            var path = image.Replace("%SystemDrive%", systemDrive, StringComparison.OrdinalIgnoreCase).TrimEnd('\\');
            try { TargetRules.CheckFile(path); }
            catch (TargetRefusedException) { continue; }
            list.Add(new NewPcAccount(k.Name, System.IO.Path.GetFileName(path), path));
        }
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The default pairs.</summary>
    /// <param name="target">The new PC (read only: the signed-in user's User Shell Folders and Environment).</param>
    public static IReadOnlyList<UserPair> Default(IBackupReader backup, IReadOnlyList<NewPcAccount> accounts, ITargetSystem target, ICloudSpace? cloud = null)
    {
        cloud ??= UnknownCloudSpace.Instance;
        var signedIn = accounts.FirstOrDefault(a => a.Sid.Equals(target.UserSid, StringComparison.OrdinalIgnoreCase));
        var users = backup.Users().Where(u => u.Selected).ToList();
        var prefixes = Prefixes(backup);
        var sizes = users.ToDictionary(u => u.OldSid, u => Bytes(backup, Prefix(u, prefixes), null));
        var main = users.OrderByDescending(u => sizes[u.OldSid]).ThenBy(u => u.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        var pairs = new List<UserPair>();
        foreach (var u in users)
        {
            var prefix = Prefix(u, prefixes);
            var sameName = accounts.FirstOrDefault(a => a.Name.Equals(u.Name, StringComparison.OrdinalIgnoreCase) && a != signedIn);
            if (u == main && signedIn is not null)
                pairs.Add(Make(backup, target, cloud, u, prefix, PairMode.Pair, signedIn, signedIn, "The old PC's main user goes to the account signed in now."));
            else if (sameName is not null)
                pairs.Add(Make(backup, target, cloud, u, prefix, PairMode.FinishMyMove, sameName, signedIn,
                    $"Restored when {sameName.Name} signs in on this PC and opens PCPorter (Finish my move)."));
            else if (signedIn is not null)
                pairs.Add(Make(backup, target, cloud, u, prefix, PairMode.Folder, null, signedIn,
                    $"No account here matches {u.Name}: restored into a folder. To give them their own account, add it in Settings, sign in with it once, then pair it."));
            else
                pairs.Add(Make(backup, target, cloud, u, prefix, PairMode.Skip, null, null, "The account signed in now has no profile folder."));
        }
        return pairs;
    }

    /// <summary>The owner's choice for one old user.</summary>
    /// <param name="accountSid">Pair: the signed-in account; FinishMyMove: another account that signed in once; else null.</param>
    /// <exception cref="ArgumentException">The choice breaks a pairing rule.</exception>
    public static IReadOnlyList<UserPair> Change(IReadOnlyList<UserPair> pairs, string oldSid, PairMode mode, string? accountSid,
        IBackupReader backup, IReadOnlyList<NewPcAccount> accounts, ITargetSystem target, ICloudSpace? cloud = null)
    {
        var current = pairs.FirstOrDefault(p => p.Old.OldSid == oldSid) ?? throw new ArgumentException($"{oldSid} is not a user of this backup.", nameof(oldSid));
        var signedIn = accounts.FirstOrDefault(a => a.Sid.Equals(target.UserSid, StringComparison.OrdinalIgnoreCase));
        NewPcAccount? account = null;
        if (mode is PairMode.Pair or PairMode.FinishMyMove)
        {
            account = accounts.FirstOrDefault(a => a.Sid.Equals(accountSid, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Only an account that has signed in on this PC once can be paired (sign in with it once, then try again).", nameof(accountSid));
            if (mode == PairMode.Pair && account != signedIn)
                throw new ArgumentException($"Files go straight into the account signed in now; {account.Name} gets them through Finish my move.", nameof(mode));
            if (mode == PairMode.FinishMyMove && account == signedIn)
                throw new ArgumentException("The account signed in now is restored now, not through Finish my move.", nameof(mode));
        }
        else if (accountSid is not null) throw new ArgumentException($"{mode} takes no account.", nameof(accountSid));
        if (mode == PairMode.Folder && signedIn is null) throw new ArgumentException("The account signed in now has no profile folder.", nameof(mode));
        var why = mode switch
        {
            PairMode.Pair => "Chosen: restored into the account signed in now.",
            PairMode.FinishMyMove => $"Chosen: restored when {account!.Name} signs in and opens PCPorter (Finish my move).",
            PairMode.Folder => "Chosen: restored into a folder.",
            _ => "Chosen: not restored.",
        };
        var changed = Make(backup, target, cloud ?? UnknownCloudSpace.Instance, current.Old, current.Prefix, mode, account, signedIn, why);
        return pairs.Select(p => p == current ? changed : p).ToList();
    }

    /// <summary>Restore one OneDrive folder to a local folder, or upload it after all.</summary>
    public static IReadOnlyList<UserPair> Choose(IReadOnlyList<UserPair> pairs, string oldSid, string oldFolder, OneDriveChoice choice) =>
        pairs.Select(p => p.Old.OldSid != oldSid ? p : p with
        {
            Folders = p.Folders.Select(f => f.OldName.Equals(oldFolder, StringComparison.OrdinalIgnoreCase) && f.InOneDrive ? f with { Choice = choice } : f).ToList(),
        }).ToList();

    static UserPair Make(IBackupReader backup, ITargetSystem target, ICloudSpace cloud, BackupUser u, string prefix, PairMode mode, NewPcAccount? account,
        NewPcAccount? signedIn, string why) => mode switch
    {
        PairMode.Pair => new UserPair(u, prefix, mode, account, Folders(backup, target, cloud, account!, prefix), null, why),
        PairMode.Folder => new UserPair(u, prefix, mode, null, [], System.IO.Path.Combine(signedIn!.ProfilePath, FromOldPc, NameMap.Safe(u.Name).Name), why),
        _ => new UserPair(u, prefix, mode, account, [], null, why),
    };

    /// <summary>The paired (signed-in) user's known folders, read from their own hive through the target.</summary>
    public static IReadOnlyList<FolderTarget> Folders(IBackupReader backup, ITargetSystem target, ICloudSpace cloud, NewPcAccount account, string prefix)
    {
        string? Env(string name) => name.ToUpperInvariant() switch
        {
            "USERPROFILE" => account.ProfilePath,
            "HOMEDRIVE" or "SYSTEMDRIVE" => account.ProfilePath[..2],
            "HOMEPATH" => account.ProfilePath[2..],
            "USERNAME" => account.Name,
            _ => target.GetValue(RegistryRoot.User, "Environment", name) is { } v ? RegValueDecoder.AsString((v.Type, v.Data)) : null,
        };
        var oneDrives = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(n => Env(n)).OfType<string>()
            .Select(p => Expand(p, Env)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        long? free = null;
        bool freeRead = false;
        var list = new List<FolderTarget>();
        foreach (var (oldName, value, fallback) in KnownFolders)
        {
            var local = System.IO.Path.Combine(account.ProfilePath, fallback);
            string path = local;
            string? note = null;
            if (target.GetValue(RegistryRoot.User, ShellFolders, value) is { } raw && RegValueDecoder.AsString((raw.Type, raw.Data)) is { Length: > 0 } text)
            {
                var expanded = Expand(text, Env);
                if (expanded is null) note = $"{oldName} on this PC uses a setting PCPorter cannot resolve ({text}); restored into {local}.";
                else if (!IsLocal(expanded)) note = $"{oldName} on this PC is redirected to {expanded}, which is not a folder on this PC; restored into {local}.";
                else path = expanded.TrimEnd('\\');
            }
            bool inOneDrive = oneDrives.Any(o => Under(path, o)) ||
                              (Under(path, account.ProfilePath) && path[account.ProfilePath.Length..].TrimStart('\\').StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase));
            long bytes = Bytes(backup, prefix, oldName);
            if (!inOneDrive) { list.Add(new FolderTarget(oldName, path, false, bytes, Note: note)); continue; }
            if (!freeRead) { free = cloud.FreeBytes(account); freeRead = true; }
            bool fits = free is { } f && bytes <= f * 0.9;
            list.Add(new FolderTarget(oldName, path, true, bytes, free, fits ? OneDriveChoice.Upload : OneDriveChoice.LocalFolder,
                System.IO.Path.Combine(account.ProfilePath, FromOldPc, fallback), note));
        }
        return list;
    }

    /// <summary>Expands %NAME% with <paramref name="env"/>; null when a name is unknown.</summary>
    static string? Expand(string text, Func<string, string?> env)
    {
        var result = text;
        for (int guard = 0; guard < 8 && result.Contains('%'); guard++)
        {
            int a = result.IndexOf('%'), b = result.IndexOf('%', a + 1);
            if (b < 0) return null;
            var value = env(result[(a + 1)..b]);
            if (value is null) return null;
            result = result[..a] + value + result[(b + 1)..];
        }
        return result.Contains('%') ? null : result;
    }

    static bool IsLocal(string path)
    {
        try { TargetRules.CheckFile(path.TrimEnd('\\')); return true; }
        catch (TargetRefusedException) { return false; }
    }

    static bool Under(string path, string root) =>
        path.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Each user's folder in the backup, from the files item's roots (profile path -> "users\bob").</summary>
    static Dictionary<string, string> Prefixes(IBackupReader backup)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (backup.Payload(MigrationIds.Files, FilesItem.PayloadKey) is not { } json) return map;
        foreach (var r in ItemJson.Read<FilesPayload>(json).Roots.Where(r => r.Kind == RootKind.Profile))
            if (r.Stored.StartsWith(MigrationIds.Files + "\\", StringComparison.OrdinalIgnoreCase)) map[r.Path] = r.Stored[(MigrationIds.Files.Length + 1)..];
        return map;
    }

    static string Prefix(BackupUser u, Dictionary<string, string> prefixes) =>
        u.ProfilePath is { } p && prefixes.TryGetValue(p, out var prefix) ? prefix : @"users\" + NameMap.Safe(u.Name).Name;

    static long Bytes(IBackupReader backup, string prefix, string? folder)
    {
        var start = folder is null ? prefix + "\\" : prefix + "\\" + folder + "\\";
        return backup.Entries(MigrationIds.Files, EntryStatus.Copied).Where(e => e.Kind == EntryKind.File && e.RelPath.StartsWith(start, StringComparison.OrdinalIgnoreCase)).Sum(e => e.Size);
    }
}
