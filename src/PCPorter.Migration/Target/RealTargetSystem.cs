using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PCPorter.Collectors.Sources;
using PCPorter.Core.IO;

namespace PCPorter.Migration.Target;

/// <summary>
/// The new PC through real Windows calls (task 3.1): files with the Win32 file API, registry values with the raw
/// Reg* API on root handles (spike 0.8: never an absolute HKEY_USERS\... path). Two modes share every line of that code:
/// <list type="bullet">
/// <item><see cref="ForSignedInUser"/>: the restore. User = RegOpenKeyEx(HKEY_USERS, SID), UserClasses =
/// RegOpenKeyEx(HKEY_USERS, SID_Classes), Machine = HKEY_LOCAL_MACHINE (writes only at <see cref="TargetRules.MachineKeys"/>),
/// files at their own paths. Refused inside a test host.</item>
/// <item><see cref="Redirected"/>: the tests. Files under a temp folder (C:\Users\bob\x lands at
/// &lt;root&gt;\files\C\Users\bob\x), registry roots in private app hives loaded with RegLoadAppKey (no admin needed,
/// not reachable by any absolute path, unloaded when closed). Nothing touches this PC's settings.</item>
/// </list>
/// Every call is checked with <see cref="TargetRules"/>, files are never written or read through a junction or
/// symlink, keys are never created as links, and each call is reported to the log as the fake records it.
/// </summary>
public sealed class RealTargetSystem : ITargetSystem, IDisposable
{
    /// <summary>RegCreateKeyEx options: REG_OPTION_NON_VOLATILE only. Never REG_OPTION_CREATE_LINK (0x2), never volatile (0x1).</summary>
    internal const int CreateOptions = 0;

    const int KeyRead = 0x20019, KeyAllAccess = 0xF003F, KeyWow64_64 = 0x0100;
    const int ErrorSuccess = 0, ErrorFileNotFound = 2, ErrorMoreData = 234;

    readonly SafeRegistryHandle[] _roots;
    readonly IDisposable[] _owned;
    readonly string? _fileRoot;
    readonly Action<TargetOperation>? _log;
    readonly Action<CallerOperation> _caller;

    RealTargetSystem(string userSid, bool callerIsUser, SafeRegistryHandle[] roots, IDisposable[] owned, string? fileRoot,
        Action<TargetOperation>? log, Action<CallerOperation> caller)
    {
        UserSid = userSid;
        CallerIsUser = callerIsUser;
        _roots = roots;
        _owned = owned;
        _fileRoot = fileRoot;
        _log = log;
        _caller = caller;
    }

    public string UserSid { get; }
    public bool CallerIsUser { get; }

    /// <summary>True for the test mode: files and registry live in a temp folder.</summary>
    public bool IsRedirected => _fileRoot is not null;

    /// <summary>Caller operations the redirected target took (it never runs them).</summary>
    public List<CallerOperation> CallerOperations { get; } = [];

    /// <summary>
    /// The real new PC for the signed-in user <paramref name="userSid"/>: their loaded hives under HKEY_USERS (both
    /// must be loaded, that is, the user is signed in) and HKEY_LOCAL_MACHINE.
    /// </summary>
    /// <param name="caller">Runs an operation that acts as the account running PCPorter (phase 4 items bring them).</param>
    /// <exception cref="InvalidOperationException">Inside a test host (tests use <see cref="Redirected"/>), or a hive is not loaded.</exception>
    public static RealTargetSystem ForSignedInUser(string userSid, bool callerIsUser, Action<CallerOperation> caller, Action<TargetOperation>? log = null)
    {
        if (TestHost.Active)
            throw new InvalidOperationException("A restore onto this PC's real files and registry is refused inside a test run; tests use RealTargetSystem.Redirected.");
        if (!IsUserSid(userSid))
            throw new ArgumentException($"\"{userSid}\" is not a user SID.", nameof(userSid));
        var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        try
        {
            var user = users.OpenSubKey(userSid, writable: true) ?? throw new InvalidOperationException($"The settings of {userSid} are not loaded (is that user signed in?).");
            var classes = users.OpenSubKey(userSid + "_Classes", writable: true);
            if (classes is null) { user.Dispose(); throw new InvalidOperationException($"The file-type settings of {userSid} are not loaded (is that user signed in?)."); }
            return new RealTargetSystem(userSid, callerIsUser, [user.Handle, classes.Handle, machine.Handle], [user, classes, machine, users], null, log, caller);
        }
        catch { users.Dispose(); machine.Dispose(); throw; }
    }

    /// <summary>
    /// A person's account: local or Microsoft account (S-1-5-21-...) or Entra ID work or school account (S-1-12-1-...),
    /// the same two kinds the profile scan lists. Only digits and dashes follow, as it names a key under HKEY_USERS.
    /// </summary>
    internal static bool IsUserSid(string sid) =>
        (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
        && sid[2..].All(c => char.IsAsciiDigit(c) || c == '-') && !sid.EndsWith('-');

    /// <summary>
    /// The test target: files under &lt;<paramref name="root"/>&gt;\files, the three registry roots in
    /// &lt;root&gt;\registry\user.hiv, classes.hiv and machine.hiv (created empty when missing, kept between opens). The
    /// caller deletes <paramref name="root"/> after disposing (the hives leave .LOG1/.LOG2 files beside them).
    /// </summary>
    public static RealTargetSystem Redirected(string root, string userSid = "S-1-5-21-9999-8888-7777-1001", bool callerIsUser = true,
        Action<TargetOperation>? log = null)
    {
        var full = Path.GetFullPath(root);
        var files = Directory.CreateDirectory(Path.Combine(full, "files")).FullName;
        Directory.CreateDirectory(Path.Combine(files, "C"));                   // C: always exists
        var registry = Directory.CreateDirectory(Path.Combine(full, "registry")).FullName;
        var hives = new List<SafeRegistryHandle>();
        try
        {
            foreach (var name in new[] { "user.hiv", "classes.hiv", "machine.hiv" })
            {
                int rc = RegLoadAppKey(Path.Combine(registry, name), out var h, KeyAllAccess, 1 /* REG_PROCESS_APPKEY */, 0);
                if (rc != ErrorSuccess) { h.Dispose(); throw new IOException($"The test hive {name} could not be loaded (error {rc})."); }
                hives.Add(h);
            }
        }
        catch { foreach (var h in hives) h.Dispose(); throw; }
        RealTargetSystem? target = null;
        target = new RealTargetSystem(userSid, callerIsUser, [.. hives], [.. hives], files, log, op => target!.CallerOperations.Add(op));
        return target;
    }

    public void Dispose()
    {
        foreach (var o in _owned) o.Dispose();
    }

    /// <summary>
    /// Test mode only: the whole state as sorted lines, like the fake's snapshot (every file with its content hash, every
    /// folder, every key and value of the three hives), so undo can be shown byte-identical on real files and hives.
    /// </summary>
    internal IReadOnlyList<string> SnapshotLines()
    {
        if (_fileRoot is null) throw new InvalidOperationException("Only the redirected test target can be snapshotted.");
        var lines = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var top = LongPath.Prefix(_fileRoot);                        // \\?\: names with a trailing space or dot (restored from an NTFS old PC) are listed and read as they are
        foreach (var f in Directory.EnumerateFiles(top, "*", options))
            using (var s = File.OpenRead(f))
                lines.Add($"file {f[(top.Length + 1)..].ToLowerInvariant()} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s))}");
        foreach (var d in Directory.EnumerateDirectories(top, "*", options))
            lines.Add($"folder {d[(top.Length + 1)..].ToLowerInvariant()}");
        for (int i = 0; i < _roots.Length; i++)
        {
            var root = RegistryKey.FromHandle(_roots[i], RegistryView.Registry64);           // not disposed: the handle stays ours
            Dump(root, ((RegistryRoot)i).ToString(), lines);
        }
        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    static void Dump(RegistryKey key, string path, List<string> lines)
    {
        var names = key.GetValueNames();
        if (names.Length == 0 && key.SubKeyCount == 0) lines.Add($"reg {path.ToLowerInvariant()} = (key)");
        foreach (var name in names)
        {
            var kind = key.GetValueKind(name);
            var data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var text = data switch { byte[] b => Convert.ToHexString(b), string[] m => string.Join("|", m), _ => Convert.ToString(data, System.Globalization.CultureInfo.InvariantCulture) };
            lines.Add($@"reg {path.ToLowerInvariant()}\{name.ToLowerInvariant()} = {kind} {text}");
        }
        foreach (var sub in key.GetSubKeyNames())
            using (var k = key.OpenSubKey(sub)!)
                Dump(k, path + "\\" + sub, lines);
    }

    // ---- registry ----

    public TargetValue? GetValue(RegistryRoot root, string key, string name)
    {
        Record(TargetOpKind.Registry, "get-value", $@"{root}\{key}\{name}", false, () => { TargetRules.CheckKey(root, key, false); TargetRules.CheckValueName(name); });
        using var h = Open(root, key, KeyRead);
        if (h is null) return null;
        int size = 0;
        int rc = RegQueryValueEx(h, name, IntPtr.Zero, out int type, null, ref size);
        if (rc == ErrorFileNotFound) return null;
        byte[] data;
        while (true)
        {
            if (rc != ErrorSuccess && rc != ErrorMoreData) throw Fail("read", key, rc);
            data = new byte[size];
            rc = RegQueryValueEx(h, name, IntPtr.Zero, out type, data, ref size);
            if (rc == ErrorSuccess) break;
            if (rc != ErrorMoreData) throw Fail("read", key, rc);
        }
        return new TargetValue(ToRegType(type), size == data.Length ? data : data[..size]);
    }

    public bool KeyExists(RegistryRoot root, string key)
    {
        Record(TargetOpKind.Registry, "key-exists", $@"{root}\{key}", false, () => TargetRules.CheckKey(root, key, false));
        using var h = Open(root, key, KeyRead);
        return h is not null;
    }

    /// <summary>
    /// Test mode only: a machine value as Windows itself has it (edition, build, App Paths), which a restore may read but
    /// never write (it is not on the allowlist), planted into the private machine hive.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not a redirected test target.</exception>
    internal void PlantMachineValue(string key, string name, TargetValue value)
    {
        if (!IsRedirected) throw new InvalidOperationException("Only a redirected test target is planted.");
        TargetRules.CheckKey(RegistryRoot.Machine, key, write: false);
        int rc = RegCreateKeyEx(_roots[(int)RegistryRoot.Machine], key, 0, null, CreateOptions, KeyAllAccess | KeyWow64_64, IntPtr.Zero, out var h, out _);
        using (h)
        {
            if (rc != ErrorSuccess) throw Fail("create", key, rc);
            rc = RegSetValueEx(h, name, 0, FromRegType(value.Type)!.Value, value.Data, value.Data.Length);
            if (rc != ErrorSuccess) throw Fail("write", key, rc);
        }
    }

    public void SetValue(RegistryRoot root, string key, string name, TargetValue value)
    {
        Record(TargetOpKind.Registry, "set-value", $@"{root}\{key}\{name}", true, () =>
        {
            TargetRules.CheckKey(root, key, true);
            TargetRules.CheckValueName(name);
            if (FromRegType(value.Type) is null) throw new TargetRefusedException($"A value of type {value.Type} cannot be written.");
        });
        int rc = RegCreateKeyEx(_roots[(int)root], key, 0, null, CreateOptions, KeyAllAccess | KeyWow64_64, IntPtr.Zero, out var h, out _);
        using (h)
        {
            if (rc != ErrorSuccess) throw Fail("create", key, rc);
            rc = RegSetValueEx(h, name, 0, FromRegType(value.Type)!.Value, value.Data, value.Data.Length);
            if (rc != ErrorSuccess) throw Fail("write", key, rc);
        }
    }

    public void DeleteValue(RegistryRoot root, string key, string name)
    {
        Record(TargetOpKind.Registry, "delete-value", $@"{root}\{key}\{name}", true, () => { TargetRules.CheckKey(root, key, true); TargetRules.CheckValueName(name); });
        using var h = Open(root, key, KeyAllAccess);
        if (h is null) return;
        int rc = RegDeleteValue(h, name);
        if (rc is not (ErrorSuccess or ErrorFileNotFound)) throw Fail("delete a value of", key, rc);
    }

    public void DeleteKey(RegistryRoot root, string key)
    {
        Record(TargetOpKind.Registry, "delete-key", $@"{root}\{key}", true, () => TargetRules.CheckKey(root, key, true));
        int rc = RegDeleteTree(_roots[(int)root], key);
        if (rc is not (ErrorSuccess or ErrorFileNotFound)) throw Fail("delete", key, rc);
    }

    SafeRegistryHandle? Open(RegistryRoot root, string key, int access)
    {
        int rc = RegOpenKeyEx(_roots[(int)root], key, 0, access | KeyWow64_64, out var h);
        if (rc == ErrorSuccess) return h;
        h.Dispose();
        if (rc == ErrorFileNotFound) return null;
        throw Fail("open", key, rc);
    }

    static IOException Fail(string what, string key, int rc) => new($"Could not {what} the registry key {key} (error {rc}).", unchecked((int)0x80070000) | rc);

    static RegType ToRegType(int type) => type switch
    {
        0 => RegType.None, 1 => RegType.String, 2 => RegType.ExpandString, 3 => RegType.Binary, 4 => RegType.DWord,
        5 => RegType.DWordBigEndian, 7 => RegType.MultiString, 11 => RegType.QWord, _ => RegType.Other,     // 6 = REG_LINK
    };

    static int? FromRegType(RegType type) => type switch
    {
        RegType.None => 0, RegType.String => 1, RegType.ExpandString => 2, RegType.Binary => 3, RegType.DWord => 4,
        RegType.DWordBigEndian => 5, RegType.MultiString => 7, RegType.QWord => 11, _ => null,
    };

    // ---- files ----

    public bool FileExists(string path)
    {
        Record(TargetOpKind.File, "exists", path, false, () => TargetRules.CheckFile(path));
        return Attributes(Map(path)) is { } a && !a.HasFlag(FileAttributes.Directory);
    }

    public Stream OpenRead(string path)
    {
        Record(TargetOpKind.File, "read", path, false, () => TargetRules.CheckFile(path));
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        return new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    public void WriteFile(string path, Stream content)
    {
        Record(TargetOpKind.File, "write", path, true, () => TargetRules.CheckFile(path));
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        var folder = Path.GetDirectoryName(real)!;
        Directory.CreateDirectory(folder);
        RefuseLinks(real, path, includeLeaf: true);           // nothing was swapped in while the folders were made
        var partial = real + ".pcporter-partial";
        using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            content.CopyTo(fs);
            fs.Flush(flushToDisk: true);
        }
        File.Move(partial, real, overwrite: true);
    }

    public void DeleteFile(string path)
    {
        Record(TargetOpKind.File, "delete", path, true, () => TargetRules.CheckFile(path));
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        if (Attributes(real) is { } a && !a.HasFlag(FileAttributes.Directory)) File.Delete(real);
    }

    public bool FolderExists(string path)
    {
        Record(TargetOpKind.File, "folder-exists", path, false, () => TargetRules.CheckFile(path));
        return Attributes(Map(path)) is { } a && a.HasFlag(FileAttributes.Directory);
    }

    public bool DeleteEmptyFolder(string path)
    {
        Record(TargetOpKind.File, "delete-folder", path, true, () => TargetRules.CheckFile(path));
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        if (Attributes(real) is not { } a || !a.HasFlag(FileAttributes.Directory)) return true;
        if (Directory.EnumerateFileSystemEntries(real).Any()) return false;
        Directory.Delete(real);
        return true;
    }

    /// <summary>
    /// SetSecurityInfo(OWNER) on a handle opened with backup semantics (the spike's recipe: with SeRestorePrivilege on
    /// the writer thread, the owner may be another account). The path is checked for links before the open, and the open
    /// never follows one at the end (FILE_FLAG_OPEN_REPARSE_POINT): with the privilege, backup semantics ignore the DACL.
    /// </summary>
    public void SetOwner(string path, string sid)
    {
        System.Security.Principal.SecurityIdentifier? owner = null;
        Record(TargetOpKind.File, "set-owner", path, true, () => { TargetRules.CheckFile(path); owner = TargetRules.CheckSid(sid); });
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        const uint WriteOwner = 0x00080000, ReadControl = 0x00020000, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        using var h = CreateFile(real, WriteOwner | ReadControl, 7, IntPtr.Zero, 3 /* OPEN_EXISTING */, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int e = Marshal.GetLastPInvokeError();
            if (e is 2 or 3) throw new FileNotFoundException($"{path} was not found.", path);
            throw new IOException($"{path} could not be opened to set its owner (error {e}).", unchecked((int)0x80070000) | e);
        }
        var bytes = new byte[owner!.BinaryLength];
        owner.GetBinaryForm(bytes, 0);
        int rc = SetSecurityInfo(h, 1 /* SE_FILE_OBJECT */, 1 /* OWNER_SECURITY_INFORMATION */, bytes, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (rc == 1307)
            throw new InvalidOperationException($"Windows did not accept {sid} as the owner of {path} (error 1307: SeRestorePrivilege is not enabled for this thread).");
        if (rc != 0) throw new IOException($"The owner of {path} could not be set (error {rc}).", unchecked((int)0x80070000) | rc);
    }

    /// <summary>The Zone.Identifier stream, on a drive that holds alternate streams (NTFS, ReFS); never through a link.</summary>
    public void SetZoneIdentifier(string path, byte[] content)
    {
        Record(TargetOpKind.File, "set-zone", path, true, () => { TargetRules.CheckFile(path); TargetRules.CheckZone(content); });
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        if (Attributes(real) is not { } a || a.HasFlag(FileAttributes.Directory)) throw new FileNotFoundException($"{path} was not found.", path);
        var plain = _fileRoot is null ? path : Path.Combine(_fileRoot, path[..1].ToUpperInvariant(), path[3..]);
        var format = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(plain))!).DriveFormat;
        if (format is not ("NTFS" or "ReFS")) throw new NotSupportedException($"The drive of {path} ({format}) cannot hold the mark that a file came from the internet.");
        using var fs = new FileStream(real + ":Zone.Identifier", FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(content);
    }

    /// <summary>The file's creation and last-write times; never through a link (the leaf and every folder on the way are checked).</summary>
    public void SetFileTimes(string path, DateTime createdUtc, DateTime modifiedUtc)
    {
        Record(TargetOpKind.File, "set-times", path, true, () => { TargetRules.CheckFile(path); TargetRules.CheckTimes(createdUtc, modifiedUtc); });
        var real = Map(path);
        RefuseLinks(real, path, includeLeaf: true);
        if (Attributes(real) is not { } a || a.HasFlag(FileAttributes.Directory)) throw new FileNotFoundException($"{path} was not found.", path);
        File.SetCreationTimeUtc(real, DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(real, DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc));
    }

    /// <summary>
    /// A fixed, ready drive (an internal disk; never a removable one such as a USB stick). Test mode: C: and every drive
    /// folder under the test root's files\ (made by the test).
    /// </summary>
    public bool DriveExists(char letter)
    {
        Record(TargetOpKind.File, "drive-exists", $"{letter}:", false, () => TargetRules.CheckDrive(letter));
        letter = char.ToUpperInvariant(letter);
        if (_fileRoot is not null) return letter == 'C' || Directory.Exists(Path.Combine(_fileRoot, letter.ToString()));
        var drive = new DriveInfo(letter + @":\");
        return drive.DriveType == DriveType.Fixed && drive.IsReady;
    }

    /// <summary>The path Windows is asked for: the path itself (\\?\ form), or its place under the test root.</summary>
    string Map(string path) => LongPath.Prefix(_fileRoot is null ? path : Path.Combine(_fileRoot, path[..1].ToUpperInvariant(), path[3..]));

    /// <summary>Every existing folder on the way (from the drive root or the test root) and, with <paramref name="includeLeaf"/>, the item itself must not be a link.</summary>
    void RefuseLinks(string real, string path, bool includeLeaf)
    {
        var start = LongPath.Prefix(_fileRoot ?? Path.GetPathRoot(path)!);
        var current = Path.TrimEndingDirectorySeparator(start);
        var rest = real[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < rest.Length; i++)
        {
            if (i == rest.Length - 1 && !includeLeaf) break;
            current += "\\" + rest[i];
            if (Attributes(current) is not { } a) return;                // the rest does not exist yet
            if (a.HasFlag(FileAttributes.ReparsePoint))
                throw new TargetRefusedException($"\"{path}\" goes through a link (junction or symbolic link); nothing is written there.");
        }
    }

    static FileAttributes? Attributes(string real)
    {
        try { return File.GetAttributes(real); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // ---- caller ----

    public void ActAsCaller(CallerOperation operation)
    {
        Record(TargetOpKind.ActsAsCaller, "call", operation.Name, true, () =>
        {
            if (!CallerIsUser) throw new InvalidOperationException($"{operation.Name} would change the account running PCPorter, not the signed-in user.");
        });
        _caller(operation);
    }

    void Record(TargetOpKind kind, string verb, string target, bool writes, Action check)
    {
        _log?.Invoke(new TargetOperation(kind, verb, target, writes));
        check();
    }

    // ---- advapi32 ----

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegLoadAppKeyW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegLoadAppKey(string file, out SafeRegistryHandle key, int access, int options, int reserved);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegOpenKeyEx(SafeRegistryHandle key, string subKey, int options, int access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegCreateKeyExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegCreateKeyEx(SafeRegistryHandle key, string subKey, int reserved, string? cls, int options, int access, IntPtr security,
        out SafeRegistryHandle result, out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved, out int type, byte[]? data, ref int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegSetValueEx(SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegDeleteValueW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegDeleteValue(SafeRegistryHandle key, string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SetSecurityInfo(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int objectType, uint info, byte[] owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegDeleteTreeW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int RegDeleteTree(SafeRegistryHandle key, string subKey);
}
