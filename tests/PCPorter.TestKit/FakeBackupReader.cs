using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;

namespace PCPorter.TestKit;

/// <summary>
/// An in-memory backup as a restore reads it (a backup folder at <paramref name="scanRoot"/>): users, payloads, file
/// rows with their content, and quarantine rows whose file is present or not. Built with the Add methods.
/// </summary>
public sealed class FakeBackupReader(string scanRoot = @"E:\PCPorter\OLDPC_20261128T100000Z_abc123", BackupReaderKind kind = BackupReaderKind.Folder) : IBackupReader
{
    readonly List<BackupUser> _users = [];
    readonly Dictionary<(string, string), string> _payloads = [];
    readonly List<BackupEntry> _rows = [];
    readonly Dictionary<(string, string), byte[]> _content = [];
    readonly Dictionary<string, byte[]> _stored = new(StringComparer.OrdinalIgnoreCase);
    readonly List<QuarantineRow> _quarantine = [];
    readonly HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, byte[]> _held = new(StringComparer.OrdinalIgnoreCase);
    long _nextId = 1;

    public FakeBackupReader AddUser(string sid, string name, string? profilePath = null, bool selected = true)
    {
        _users.Add(new BackupUser(sid, name, profilePath ?? $@"C:\Users\{name}", selected));
        return this;
    }

    public FakeBackupReader AddPayload(string itemId, string key, string json)
    {
        _payloads[(itemId, key)] = json;
        return this;
    }

    /// <summary>
    /// A copied file row (item "files" unless given) with its content, and its sidecar (ACL, alternate streams) when given:
    /// kept in backup.db as format 3 does, or with <paramref name="sidecarAsFile"/> as a meta\ file as older backups did.
    /// </summary>
    public FakeBackupReader AddFile(string relPath, byte[] content, string itemId = "files", DateTime? modifiedUtc = null, FileMetadata? sidecar = null,
        bool sidecarAsFile = false)
    {
        var id = _nextId;
        var t = modifiedUtc ?? new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _rows.Add(new BackupEntry(itemId, relPath, @"C:\" + relPath, EntryKind.File, content.Length, new FileTimes(t, t, t), FileAttributes.Archive)
        {
            Id = _nextId++,
            Status = EntryStatus.Copied,
            HashXx3 = FileHasher.Hash(new MemoryStream(content)),
            HasSidecar = sidecar is not null,
        });
        _content[(itemId, relPath)] = content;
        if (sidecar is null) return this;
        if (sidecarAsFile) AddStored(Path.Combine(BackupLayout.MetaFolder, itemId, relPath + Sidecars.Extension), Sidecars.ToJson(sidecar));
        else _sidecars[id] = Sidecars.ToJson(sidecar);
        return this;
    }

    /// <summary>Replaces a row's sidecar kept in backup.db with raw bytes (hostile-input tests).</summary>
    public FakeBackupReader SetSidecarBytes(long id, byte[] json)
    {
        _sidecars[id] = json;
        return this;
    }

    readonly Dictionary<long, byte[]> _sidecars = [];

    public byte[]? Sidecar(BackupEntry entry) => _sidecars.GetValueOrDefault(entry.Id);

    /// <summary>A row that was not copied (skipped or failed), with why.</summary>
    public FakeBackupReader AddRow(BackupEntry row)
    {
        _rows.Add(row with { Id = _nextId++ });
        return this;
    }

    /// <summary>A file an item kept beside its payload ("settings\appearance\wall.jpg").</summary>
    public FakeBackupReader AddStored(string relPath, byte[] content)
    {
        _stored[relPath] = content;
        return this;
    }

    /// <param name="content">The held copy of an opted-in file (makes it present).</param>
    public FakeBackupReader AddQuarantine(QuarantineRow row, bool present = false, byte[]? content = null)
    {
        _quarantine.Add(row);
        if (present || content is not null) _present.Add(row.SourcePath);
        if (content is not null) _held[row.SourcePath] = content;
        return this;
    }

    public BackupReaderKind Kind => kind;
    public string ScanRoot => scanRoot;
    public string? Meta(string key) => null;
    public IReadOnlyList<BackupUser> Users() => _users;
    public string? Payload(string itemId, string key) => _payloads.GetValueOrDefault((itemId, key));
    public IReadOnlyList<string> PayloadKeys(string itemId) => _payloads.Keys.Where(k => k.Item1 == itemId).Select(k => k.Item2).Order(StringComparer.Ordinal).ToList();
    public IReadOnlyList<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null) =>
        _rows.Where(e => (itemId is null || e.ItemId == itemId) && (status is null || e.Status == status)).ToList();
    public IReadOnlyList<QuarantineRow> Quarantine() => _quarantine;
    public string ScanPathOf(BackupEntry entry) => Path.Combine(scanRoot, entry.ItemId, entry.StoredRelPath);
    public string? QuarantinedFile(QuarantineRow row) => _present.Contains(row.SourcePath) ? row.SourcePath : null;

    public Stream OpenQuarantined(QuarantineRow row) => _held.TryGetValue(row.SourcePath, out var b) ? new MemoryStream(b, writable: false)
        : throw new UnauthorizedAccessException($"{row.SourcePath} is not held in the backup.");

    public Stream OpenEntry(BackupEntry entry) => _content.TryGetValue((entry.ItemId, entry.RelPath), out var b) && entry.Status == EntryStatus.Copied
        ? new MemoryStream(b, writable: false) : throw new InvalidOperationException($"{entry.RelPath} is not a restorable file.");

    public Stream OpenStored(string relPath) => _stored.TryGetValue(relPath, out var b) ? new MemoryStream(b, writable: false) : throw new FileNotFoundException(relPath);

    public void Dispose() { }
}
