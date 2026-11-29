using PCPorter.Migration.Target;

namespace PCPorter.TestKit;

/// <summary>
/// An in-memory new PC (design 2026-11-27 section 2.1): files, folders and three registry roots. Every call through
/// <see cref="ITargetSystem"/> is recorded in <see cref="Operations"/> and checked with <see cref="TargetRules"/> like the
/// real target. <see cref="Snapshot"/> copies the whole state, so a test can prove "plan-only writes nothing" (hard rule 9:
/// <see cref="Writes"/> is empty) and "undo returns the PC byte for byte" (hard rule 12: snapshots equal).
/// The Plant methods set up a starting state without being recorded.
/// </summary>
public sealed class FakeTargetSystem(string userSid = "S-1-5-21-9999-8888-7777-1001", bool callerIsUser = true) : ITargetSystem
{
    static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;

    readonly Dictionary<string, byte[]> _files = new(Ci);
    readonly HashSet<string> _folders = new(Ci);
    readonly Dictionary<(RegistryRoot Root, string Key), Dictionary<string, TargetValue>> _keys = new(new KeyComparer());
    readonly List<TargetOperation> _operations = [];
    readonly HashSet<char> _drives = ['C'];
    readonly Dictionary<string, string> _owners = new(Ci);
    readonly Dictionary<string, byte[]> _zones = new(Ci);
    readonly Dictionary<string, (DateTime, DateTime)> _times = new(Ci);

    public string UserSid { get; } = userSid;
    public bool CallerIsUser { get; } = callerIsUser;

    public IReadOnlyList<TargetOperation> Operations => _operations;
    public IReadOnlyList<TargetOperation> Writes => _operations.Where(o => o.Writes).ToList();
    public List<CallerOperation> CallerOperations { get; } = [];

    // ---- setup (not recorded) ----

    public FakeTargetSystem PlantFile(string path, byte[] content)
    {
        TargetRules.CheckFile(path);
        _files[path] = [.. content];
        AddFolders(path);
        return this;
    }

    /// <summary>A fixed drive besides C: (D: for a second disk).</summary>
    public FakeTargetSystem PlantDrive(char letter)
    {
        _drives.Add(char.ToUpperInvariant(letter));
        return this;
    }

    public FakeTargetSystem PlantValue(RegistryRoot root, string key, string name, TargetValue value)
    {
        TargetRules.CheckKey(root, key, write: false);
        Key(root, key)[name] = value with { Data = [.. value.Data] };
        return this;
    }

    // ---- ITargetSystem ----

    public TargetValue? GetValue(RegistryRoot root, string key, string name)
    {
        Record(TargetOpKind.Registry, "get-value", $@"{root}\{key}\{name}", false, () => { TargetRules.CheckKey(root, key, false); TargetRules.CheckValueName(name); });
        return _keys.TryGetValue((root, key), out var values) && values.TryGetValue(name, out var v) ? v with { Data = [.. v.Data] } : null;
    }

    public bool KeyExists(RegistryRoot root, string key)
    {
        Record(TargetOpKind.Registry, "key-exists", $@"{root}\{key}", false, () => TargetRules.CheckKey(root, key, false));
        return _keys.Keys.Any(k => k.Root == root && Under(k.Key, key));
    }

    public void SetValue(RegistryRoot root, string key, string name, TargetValue value)
    {
        Record(TargetOpKind.Registry, "set-value", $@"{root}\{key}\{name}", true, () => { TargetRules.CheckKey(root, key, true); TargetRules.CheckValueName(name); });
        Key(root, key)[name] = value with { Data = [.. value.Data] };
    }

    public void DeleteValue(RegistryRoot root, string key, string name)
    {
        Record(TargetOpKind.Registry, "delete-value", $@"{root}\{key}\{name}", true, () => { TargetRules.CheckKey(root, key, true); TargetRules.CheckValueName(name); });
        if (_keys.TryGetValue((root, key), out var values)) values.Remove(name);
    }

    public void DeleteKey(RegistryRoot root, string key)
    {
        Record(TargetOpKind.Registry, "delete-key", $@"{root}\{key}", true, () => TargetRules.CheckKey(root, key, true));
        foreach (var k in _keys.Keys.Where(k => k.Root == root && Under(k.Key, key)).ToList()) _keys.Remove(k);
    }

    public bool FileExists(string path)
    {
        Record(TargetOpKind.File, "exists", path, false, () => TargetRules.CheckFile(path));
        return _files.ContainsKey(path);
    }

    public Stream OpenRead(string path)
    {
        Record(TargetOpKind.File, "read", path, false, () => TargetRules.CheckFile(path));
        return _files.TryGetValue(path, out var b) ? new MemoryStream(b, writable: false) : throw new FileNotFoundException($"{path} was not found.", path);
    }

    public void WriteFile(string path, Stream content)
    {
        Record(TargetOpKind.File, "write", path, true, () => TargetRules.CheckFile(path));
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        _files[path] = ms.ToArray();
        _owners.Remove(path);                  // a replaced file is a new file: Windows gives it the writer as owner, no streams
        _zones.Remove(path);
        _times.Remove(path);
        AddFolders(path);
    }

    public void DeleteFile(string path)
    {
        Record(TargetOpKind.File, "delete", path, true, () => TargetRules.CheckFile(path));
        _files.Remove(path);
        _owners.Remove(path);
        _zones.Remove(path);
        _times.Remove(path);
    }

    public void SetOwner(string path, string sid)
    {
        Record(TargetOpKind.File, "set-owner", path, true, () => { TargetRules.CheckFile(path); TargetRules.CheckSid(sid); });
        if (!_files.ContainsKey(path)) throw new FileNotFoundException($"{path} was not found.", path);
        _owners[path] = sid;
    }

    public void SetZoneIdentifier(string path, byte[] content)
    {
        Record(TargetOpKind.File, "set-zone", path, true, () => { TargetRules.CheckFile(path); TargetRules.CheckZone(content); });
        if (!_files.ContainsKey(path)) throw new FileNotFoundException($"{path} was not found.", path);
        _zones[path] = [.. content];
    }

    public void SetFileTimes(string path, DateTime createdUtc, DateTime modifiedUtc)
    {
        Record(TargetOpKind.File, "set-times", path, true, () => { TargetRules.CheckFile(path); TargetRules.CheckTimes(createdUtc, modifiedUtc); });
        if (!_files.ContainsKey(path)) throw new FileNotFoundException($"{path} was not found.", path);
        _times[path] = (createdUtc, modifiedUtc);
    }

    /// <summary>The times set through <see cref="SetFileTimes"/>; null when none were (a new file has "now").</summary>
    public (DateTime CreatedUtc, DateTime ModifiedUtc)? TimesOf(string path) => _times.TryGetValue(path, out var t) ? t : null;

    /// <summary>A file's content (null when there is none), its owner set through <see cref="SetOwner"/>, its Zone.Identifier.</summary>
    public byte[]? Content(string path) => _files.TryGetValue(path, out var b) ? [.. b] : null;
    public string? OwnerOf(string path) => _owners.GetValueOrDefault(path);
    public byte[]? ZoneOf(string path) => _zones.TryGetValue(path, out var z) ? [.. z] : null;

    public bool FolderExists(string path)
    {
        Record(TargetOpKind.File, "folder-exists", path, false, () => TargetRules.CheckFile(path));
        return _folders.Contains(path);
    }

    public bool DeleteEmptyFolder(string path)
    {
        Record(TargetOpKind.File, "delete-folder", path, true, () => TargetRules.CheckFile(path));
        var prefix = path.TrimEnd('\\') + "\\";
        if (_files.Keys.Concat(_folders).Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return false;
        _folders.Remove(path);
        return true;
    }

    public bool DriveExists(char letter)
    {
        Record(TargetOpKind.File, "drive-exists", $"{letter}:", false, () => TargetRules.CheckDrive(letter));
        return _drives.Contains(char.ToUpperInvariant(letter));
    }

    public void ActAsCaller(CallerOperation operation)
    {
        Record(TargetOpKind.ActsAsCaller, "call", operation.Name, true, () =>
        {
            if (!CallerIsUser) throw new InvalidOperationException($"{operation.Name} would change the account running PCPorter, not the signed-in user.");
        });
        CallerOperations.Add(operation);
    }

    // ---- state ----

    /// <summary>
    /// A deep copy of everything on the fake PC; equal snapshots are byte-identical states. An empty key shows as
    /// "(key)" only when no other key is under it (as the redirected target's snapshot: a parent key exists either way).
    /// </summary>
    public TargetSnapshot Snapshot() => new(
        _files.OrderBy(f => f.Key, Ci).Select(f => (f.Key.ToLowerInvariant(), Convert.ToHexString(f.Value))).ToList(),
        _folders.Select(f => f.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList(),
        _keys.OrderBy(k => k.Key.Root).ThenBy(k => k.Key.Key, Ci)
            .SelectMany(k => k.Value.Count == 0
                ? _keys.Keys.Any(o => o.Root == k.Key.Root && o.Key.StartsWith(k.Key.Key + "\\", StringComparison.OrdinalIgnoreCase)) ? []
                    : [($@"{k.Key.Root}\{k.Key.Key}".ToLowerInvariant(), "(key)")]
                : k.Value.OrderBy(v => v.Key, Ci).Select(v => ($@"{k.Key.Root}\{k.Key.Key}\{v.Key}".ToLowerInvariant(), $"{v.Value.Type} {Convert.ToHexString(v.Value.Data)}")))
            .ToList(),
        [.. _owners.Select(o => $"owner {o.Key.ToLowerInvariant()} {o.Value}"), .. _zones.Select(z => $"zone {z.Key.ToLowerInvariant()} {Convert.ToHexString(z.Value)}"),
         .. _times.Select(t => $"times {t.Key.ToLowerInvariant()} {t.Value.Item1.Ticks} {t.Value.Item2.Ticks}")]);

    void Record(TargetOpKind kind, string verb, string target, bool writes, Action check)
    {
        _operations.Add(new TargetOperation(kind, verb, target, writes));
        check();
    }

    Dictionary<string, TargetValue> Key(RegistryRoot root, string key)
    {
        if (!_keys.TryGetValue((root, key), out var values)) _keys[(root, key)] = values = new Dictionary<string, TargetValue>(Ci);
        return values;
    }

    void AddFolders(string path)
    {
        for (var d = Path.GetDirectoryName(path); d is { Length: > 3 }; d = Path.GetDirectoryName(d)) _folders.Add(d);
    }

    static bool Under(string key, string prefix) => key.Equals(prefix, StringComparison.OrdinalIgnoreCase) || key.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase);

    sealed class KeyComparer : IEqualityComparer<(RegistryRoot Root, string Key)>
    {
        public bool Equals((RegistryRoot Root, string Key) a, (RegistryRoot Root, string Key) b) => a.Root == b.Root && Ci.Equals(a.Key, b.Key);
        public int GetHashCode((RegistryRoot Root, string Key) k) => HashCode.Combine(k.Root, Ci.GetHashCode(k.Key));
    }
}

/// <summary>The fake PC's whole state as sorted text lines; compare with <see cref="Diff"/>.</summary>
/// <param name="Meta">Owners and Zone.Identifier streams set on files ("owner path sid", "zone path hex").</param>
public sealed record TargetSnapshot(IReadOnlyList<(string Path, string Hex)> Files, IReadOnlyList<string> Folders, IReadOnlyList<(string Value, string Data)> Registry,
    IReadOnlyList<string> Meta)
{
    public IReadOnlyList<string> Lines =>
        [.. Files.Select(f => $"file {f.Path} {f.Hex}"), .. Folders.Select(f => $"folder {f}"), .. Registry.Select(r => $"reg {r.Value} = {r.Data}"), .. Meta.Order(StringComparer.Ordinal)];

    /// <summary>Lines only in this snapshot ("-") or only in <paramref name="other"/> ("+").</summary>
    public IReadOnlyList<string> Diff(TargetSnapshot other)
    {
        var mine = Lines.ToHashSet(StringComparer.Ordinal);
        var theirs = other.Lines.ToHashSet(StringComparer.Ordinal);
        return [.. mine.Where(l => !theirs.Contains(l)).Select(l => "- " + l), .. theirs.Where(l => !mine.Contains(l)).Select(l => "+ " + l)];
    }

    public bool Same(TargetSnapshot other) => Diff(other).Count == 0;
}
