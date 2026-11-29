using PCPorter.Collectors.Sources;

namespace PCPorter.Migration.Target;

/// <summary>
/// What kind of change an operation makes on the new PC (plan 7.4). <see cref="ActsAsCaller"/> operations act on the
/// account that runs PCPorter (Add-Printer, SystemParametersInfo, Start pins, Store installs): when that is not the
/// signed-in user they move to "Finish my move" or the checklist.
/// </summary>
public enum TargetOpKind { Registry, File, ActsAsCaller }

/// <summary>
/// Where a registry path starts (spike 0.8: registry calls take a root plus a relative path, never an absolute
/// HKEY_USERS\... string). <see cref="User"/> is HKEY_USERS\&lt;signed-in SID&gt;, <see cref="UserClasses"/> its
/// &lt;SID&gt;_Classes hive, <see cref="Machine"/> HKEY_LOCAL_MACHINE, writable only at <see cref="TargetRules.MachineKeys"/>.
/// </summary>
public enum RegistryRoot { User, UserClasses, Machine }

/// <summary>A registry value as stored: its type and raw bytes (the encoders are in <see cref="RegValueDecoder"/>).</summary>
public sealed record TargetValue(RegType Type, byte[] Data)
{
    public static TargetValue String(string s) => new(RegType.String, RegValueDecoder.EncodeString(s));
    public static TargetValue DWord(uint v) => new(RegType.DWord, RegValueDecoder.EncodeDWord(v));

    public bool Equals(TargetValue? other) => other is not null && Type == other.Type && Data.AsSpan().SequenceEqual(other.Data);
    public override int GetHashCode() => HashCode.Combine(Type, Data.Length);
}

/// <summary>An operation that acts as the account running PCPorter (plan 7.4), with its arguments.</summary>
public sealed record CallerOperation(string Name, IReadOnlyList<string> Args);

/// <summary>One call on the target, as a fake records it (and the real target logs it).</summary>
/// <param name="Target">Root\key\value, a file path, or the caller operation's name.</param>
public sealed record TargetOperation(TargetOpKind Kind, string Verb, string Target, bool Writes);

/// <summary>
/// The new PC as restore items see it (design 2026-11-27 section 2.1: items never touch the file system or registry of
/// the new PC directly). The real target acts on Windows (task 3.1); <c>FakeTargetSystem</c> (TestKit) records every call
/// and keeps an in-memory state that can be snapshotted, so "undo is byte-identical" (hard rule 12) and "plan-only
/// writes nothing" (hard rule 9) are tested. Every implementation checks its arguments with <see cref="TargetRules"/>.
/// </summary>
public interface ITargetSystem
{
    /// <summary>The signed-in user whose hives <see cref="RegistryRoot.User"/> and <see cref="RegistryRoot.UserClasses"/> are.</summary>
    string UserSid { get; }

    /// <summary>
    /// True when PCPorter runs as the signed-in user (InteractiveUser.Differ is false). When false, an
    /// <see cref="TargetOpKind.ActsAsCaller"/> operation would change the wrong account and is refused.
    /// </summary>
    bool CallerIsUser { get; }

    TargetValue? GetValue(RegistryRoot root, string key, string name);
    bool KeyExists(RegistryRoot root, string key);
    void SetValue(RegistryRoot root, string key, string name, TargetValue value);
    void DeleteValue(RegistryRoot root, string key, string name);
    /// <summary>Deletes a key with everything under it (undo of a key the run created).</summary>
    void DeleteKey(RegistryRoot root, string key);

    /// <param name="path">A full local path on the new PC (C:\Users\bob\...).</param>
    bool FileExists(string path);
    Stream OpenRead(string path);
    /// <summary>Creates or replaces the file (its folder is created when missing).</summary>
    void WriteFile(string path, Stream content);
    void DeleteFile(string path);
    bool FolderExists(string path);
    /// <summary>Removes a folder the run created (undo); a folder that is not empty is left alone.</summary>
    /// <returns>False when the folder still holds something.</returns>
    bool DeleteEmptyFolder(string path);

    /// <summary>
    /// Makes <paramref name="sid"/> the owner of a file (plan 8 "File ownership": the paired account owns what is restored
    /// for it). Another account than the caller needs SeRestorePrivilege on the calling thread (<c>RestorePrivilege</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">Windows refused the owner (error 1307: the privilege is not enabled).</exception>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    void SetOwner(string path, string sid);

    /// <summary>Writes a file's Zone.Identifier stream (its Mark of the Web, plan 6).</summary>
    /// <exception cref="NotSupportedException">The drive cannot hold alternate streams (not NTFS).</exception>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    void SetZoneIdentifier(string path, byte[] content);

    /// <summary>
    /// Sets a file's creation and last-write times (plan 5.2: a restored file keeps the old PC's times, which backup.db
    /// holds to the tick; exFAT's own are coarser). Set last: writing a stream changes the last-write time.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    void SetFileTimes(string path, DateTime createdUtc, DateTime modifiedUtc);

    /// <summary>
    /// Whether the new PC has a fixed drive with this letter (plan 7.1: another drive's data goes back to the same letter
    /// when it exists). C: always does.
    /// </summary>
    bool DriveExists(char letter);

    /// <exception cref="InvalidOperationException">PCPorter does not run as the signed-in user (<see cref="CallerIsUser"/>).</exception>
    void ActAsCaller(CallerOperation operation);
}

/// <summary>Refused by <see cref="TargetRules"/>: an absolute or climbing registry path, a machine key off the allowlist, a non-local file path.</summary>
public sealed class TargetRefusedException(string message) : UnauthorizedAccessException(message);

/// <summary>
/// The argument checks every <see cref="ITargetSystem"/> makes before acting (hard rule 10): registry paths are relative
/// to their root (no hive names, no "..", no empty names), machine writes only under <see cref="MachineKeys"/>, file
/// paths are full local paths (no network, no device paths, no "..").
/// </summary>
public static class TargetRules
{
    /// <summary>
    /// The only HKEY_LOCAL_MACHINE keys a restore may write (hard rule 10): the restore point frequency value, fonts,
    /// machine environment variables and the taskbar layout policy. The sign-in task and machine-wide Wi-Fi profiles are
    /// made through their own APIs (tasks 3.8, 4.5), not by registry writes.
    /// </summary>
    public static readonly IReadOnlyList<string> MachineKeys =
    [
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore",
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts",
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment",
        @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
    ];

    const int MaxKeyLength = 512;

    /// <exception cref="TargetRefusedException"></exception>
    public static void CheckKey(RegistryRoot root, string key, bool write)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength) throw new TargetRefusedException("A registry key path must be 1 to 512 characters.");
        if (key.StartsWith('\\') || key.Contains('/') || key.StartsWith("HKEY", StringComparison.OrdinalIgnoreCase) || key.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) || key.StartsWith("HKU", StringComparison.OrdinalIgnoreCase))
            throw new TargetRefusedException($"\"{key}\" is not a path relative to its registry root.");
        foreach (var s in key.Split('\\'))
            if (s.Length == 0 || s is "." or ".." || s.Any(char.IsControl)) throw new TargetRefusedException($"\"{key}\" has an empty or invalid key name.");
        if (write && root == RegistryRoot.Machine && !MachineKeys.Any(m => Under(key, m)))
            throw new TargetRefusedException($"HKEY_LOCAL_MACHINE\\{key} is not one of the machine keys a restore may change.");
    }

    public static void CheckValueName(string name)
    {
        if (name.Length > 16383 || name.Any(char.IsControl)) throw new TargetRefusedException("A registry value name is too long or has control characters.");
    }

    /// <exception cref="TargetRefusedException"></exception>
    public static string CheckFile(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new TargetRefusedException($"\"{path}\" is not a full local path on the new PC.");
        foreach (var s in path[3..].Split('\\'))
            if (s.Length == 0 || s is "." or ".." || s.Any(c => char.IsControl(c) || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
                throw new TargetRefusedException($"\"{path}\" has an empty or invalid name.");
        return path;
    }

    /// <exception cref="TargetRefusedException">Not a SID.</exception>
    public static System.Security.Principal.SecurityIdentifier CheckSid(string sid)
    {
        try { return new System.Security.Principal.SecurityIdentifier(sid); }
        catch (ArgumentException) { throw new TargetRefusedException($"\"{sid}\" is not a security identifier."); }
    }

    /// <summary>A Zone.Identifier stream is a few lines of text: at most 64 KB.</summary>
    public static void CheckZone(byte[] content)
    {
        if (content.Length > 64 * 1024) throw new TargetRefusedException("A Zone.Identifier stream of more than 64 KB is not written.");
    }

    /// <summary>File times are UTC, between 1601 (the first time NTFS can hold) and 9999.</summary>
    /// <exception cref="TargetRefusedException"></exception>
    public static void CheckTimes(DateTime createdUtc, DateTime modifiedUtc)
    {
        foreach (var t in new[] { createdUtc, modifiedUtc })
            if (t.Kind == DateTimeKind.Local || t.Year < 1601) throw new TargetRefusedException($"{t:O} is not a file time PCPorter sets (UTC, 1601 or later).");
    }

    /// <exception cref="TargetRefusedException">Not a drive letter.</exception>
    public static void CheckDrive(char letter)
    {
        if (!char.IsAsciiLetter(letter)) throw new TargetRefusedException($"\"{letter}\" is not a drive letter.");
    }

    static bool Under(string key, string prefix) =>
        key.Equals(prefix, StringComparison.OrdinalIgnoreCase) || key.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase);
}
