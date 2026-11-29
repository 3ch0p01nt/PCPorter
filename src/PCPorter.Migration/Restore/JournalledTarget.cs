using PCPorter.Migration.Files;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>
/// The target a restore run hands its items (task 3.6): every change is journalled BEFORE it is made, with what undo
/// needs: a copy of the value or file it overwrites or deletes (in the <see cref="UndoStore"/>), or the note that there
/// was none, plus the registry key and the folders it creates. Reads pass through. A restore never deletes registry
/// keys or folders it did not make, so those calls are refused here; undo makes them on the inner target.
/// Copies of secrets (by <see cref="SecretPaths"/>, or inside <see cref="Secret"/>) are marked.
/// </summary>
public sealed class JournalledTarget(ITargetSystem inner, RestoreJournal journal, UndoStore undo) : ITargetSystem
{
    int _secret;
    HashSet<string>? _made;

    /// <summary>The action the next changes belong to (set by the run); null for the run's own steps.</summary>
    public long? ActionId { get; set; }

    public ITargetSystem Inner => inner;
    public RestoreJournal Journal => journal;
    public UndoStore Undo => undo;

    public string UserSid => inner.UserSid;
    public bool CallerIsUser => inner.CallerIsUser;

    /// <summary>Until disposed, every undo copy is marked secret (an item restoring a secret says so).</summary>
    public IDisposable Secret()
    {
        Interlocked.Increment(ref _secret);
        return new Scope(() => Interlocked.Decrement(ref _secret));
    }

    // ---- reads ----

    public TargetValue? GetValue(RegistryRoot root, string key, string name) => inner.GetValue(root, key, name);
    public bool KeyExists(RegistryRoot root, string key) => inner.KeyExists(root, key);
    public bool FileExists(string path) => inner.FileExists(path);
    public Stream OpenRead(string path) => inner.OpenRead(path);
    public bool FolderExists(string path) => inner.FolderExists(path);
    public bool DriveExists(char letter) => inner.DriveExists(letter);

    // ---- registry ----

    public void SetValue(RegistryRoot root, string key, string name, TargetValue value)
    {
        TargetRules.CheckKey(root, key, write: true);
        TargetRules.CheckValueName(name);
        var old = inner.GetValue(root, key, name);
        bool secret = Volatile.Read(ref _secret) > 0;
        var step = new JournalStep(JournalStep.Value, $@"{root}\{key}\{name}")
        {
            Root = root, Key = key, Name = name, Existed = old is not null,
            Copy = old is null ? null : undo.Save(old, secret),
            CreatedKey = old is null ? CreatedKey(root, key) : null,
        };
        Change(step, secret, () => inner.SetValue(root, key, name, value));
    }

    public void DeleteValue(RegistryRoot root, string key, string name)
    {
        TargetRules.CheckKey(root, key, write: true);
        TargetRules.CheckValueName(name);
        if (inner.GetValue(root, key, name) is not { } old) return;               // nothing to delete, nothing to undo
        bool secret = Volatile.Read(ref _secret) > 0;
        var step = new JournalStep(JournalStep.Value, $@"{root}\{key}\{name}") { Root = root, Key = key, Name = name, Existed = true, Copy = undo.Save(old, secret) };
        Change(step, secret, () => inner.DeleteValue(root, key, name));
    }

    /// <exception cref="NotSupportedException">Always: a restore never deletes a registry key.</exception>
    public void DeleteKey(RegistryRoot root, string key) =>
        throw new NotSupportedException("A restore does not delete registry keys; only undo removes the keys a run made.");

    /// <summary>
    /// The value as it was before this run changed it (the first journalled copy), else as it is now. The restore point
    /// step uses it to put the frequency value back even when a run is continued after a crash.
    /// </summary>
    public TargetValue? Original(RegistryRoot root, string key, string name)
    {
        var first = journal.Rows().FirstOrDefault(r => r.Step is { Kind: JournalStep.Value } s && s.Root == root
            && string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase) && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (first is null) return inner.GetValue(root, key, name);
        return first.Step.Copy is { } copy ? undo.ReadValue(copy) : null;
    }

    /// <summary>The shallowest key on the way that does not exist yet (and may be written); null when the key exists.</summary>
    string? CreatedKey(RegistryRoot root, string key)
    {
        var parts = key.Split('\\');
        for (int i = 1; i <= parts.Length; i++)
        {
            var prefix = string.Join('\\', parts[..i]);
            if (!Writable(root, prefix)) continue;                                 // HKLM above the allowlisted key
            if (!inner.KeyExists(root, prefix)) return prefix;
        }
        return null;
    }

    static bool Writable(RegistryRoot root, string key)
    {
        try { TargetRules.CheckKey(root, key, write: true); return true; }
        catch (TargetRefusedException) { return false; }
    }

    // ---- files ----

    public void WriteFile(string path, Stream content)
    {
        TargetRules.CheckFile(path);
        bool existed = inner.FileExists(path);
        bool secret = IsSecret(path);
        string? copy = null;
        if (existed) using (var old = inner.OpenRead(path)) copy = undo.Save(old, secret);
        var step = new JournalStep(JournalStep.File, path) { Existed = existed, Copy = copy, CreatedFolders = existed ? null : CreatedFolders(path) };
        Change(step, secret, () => inner.WriteFile(path, content));
        if (!existed) Made().Add(path);
    }

    public void DeleteFile(string path)
    {
        TargetRules.CheckFile(path);
        if (!inner.FileExists(path)) return;
        bool secret = IsSecret(path);
        string copy;
        using (var old = inner.OpenRead(path)) copy = undo.Save(old, secret);
        Change(new JournalStep(JournalStep.File, path) { Existed = true, Copy = copy }, secret, () => inner.DeleteFile(path));
        Made().Remove(path);
    }

    /// <exception cref="NotSupportedException">Always: a restore never deletes a folder.</exception>
    public bool DeleteEmptyFolder(string path) =>
        throw new NotSupportedException("A restore does not delete folders; only undo removes the folders a run made.");

    /// <summary>The folders writing <paramref name="path"/> creates, deepest first.</summary>
    List<string> CreatedFolders(string path)
    {
        var list = new List<string>();
        for (var d = Path.GetDirectoryName(path); d is { Length: > 3 } && !inner.FolderExists(d); d = Path.GetDirectoryName(d)) list.Add(d);
        return list;
    }

    /// <summary>Inside <see cref="Secret"/>, or a secret by its path (drive-relative, or relative to a user's profile).</summary>
    bool IsSecret(string path)
    {
        if (Volatile.Read(ref _secret) > 0) return true;
        var rest = path[3..];
        if (SecretPaths.Classify(rest) is not null) return true;
        var parts = rest.Split('\\', 3);
        return parts.Length == 3 && parts[0].Equals("Users", StringComparison.OrdinalIgnoreCase) && SecretPaths.Classify(parts[2]) is not null;
    }

    /// <summary>Only on a file this run wrote new (undo removes the file, owner and stream with it); journalled for the report.</summary>
    /// <exception cref="TargetRefusedException">The file was there before the run or was not written by it.</exception>
    public void SetOwner(string path, string sid)
    {
        TargetRules.CheckSid(sid);
        RequireWrittenByThisRun(path);
        Change(new JournalStep(JournalStep.Owner, path), false, () => inner.SetOwner(path, sid));
    }

    /// <inheritdoc cref="SetOwner"/>
    public void SetZoneIdentifier(string path, byte[] content)
    {
        TargetRules.CheckZone(content);
        RequireWrittenByThisRun(path);
        Change(new JournalStep(JournalStep.Zone, path), false, () => inner.SetZoneIdentifier(path, content));
    }

    /// <inheritdoc cref="SetOwner"/>
    public void SetFileTimes(string path, DateTime createdUtc, DateTime modifiedUtc)
    {
        TargetRules.CheckTimes(createdUtc, modifiedUtc);
        RequireWrittenByThisRun(path);
        Change(new JournalStep(JournalStep.Times, path), false, () => inner.SetFileTimes(path, createdUtc, modifiedUtc));
    }

    void RequireWrittenByThisRun(string path)
    {
        TargetRules.CheckFile(path);
        if (!Made().Contains(path)) throw new TargetRefusedException($"{path} was not written new by this restore; its owner, marks and times are left as they are.");
    }

    /// <summary>The files this run wrote where there was none (read from the journal once: a continued run knows them too).</summary>
    HashSet<string> Made() => _made ??= journal.Rows()
        .Where(r => r.Step is { Kind: JournalStep.File, Existed: false } && r.State == RowState.Done)
        .Select(r => r.Step.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ---- caller ----

    /// <summary>Journalled for the report; its undo is the item's (an UndoRecord), never generic.</summary>
    public void ActAsCaller(CallerOperation operation) =>
        Change(new JournalStep(JournalStep.Call, operation.Name), false, () => inner.ActAsCaller(operation));

    // ---- journal ----

    /// <summary>Commits the row, makes the change, marks the row done. A change that fails leaves its row pending: undo still replays it (it is idempotent).</summary>
    void Change(JournalStep step, bool secret, Action change)
    {
        var seq = journal.Begin(ActionId, step, secret);
        change();
        journal.Mark(seq, RowState.Done);
    }

    sealed class Scope(Action dispose) : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) dispose(); }
    }
}
