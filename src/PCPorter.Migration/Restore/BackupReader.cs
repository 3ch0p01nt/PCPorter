using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Quarantine;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Restore;

public enum BackupReaderKind { Folder, OldDrive, Image }

/// <summary>
/// What a restore reads (design 2026-11-27 section 2.1): a backup folder, or the old PC's drive (or a disk image of it)
/// read directly. Every reader gives the same view: backup.db's rows, users, payloads and quarantine list, and the
/// content of a restorable row. Readers never write to what they read.
/// </summary>
public interface IBackupReader : IDisposable
{
    BackupReaderKind Kind { get; }
    /// <summary>What the Defender pre-scan scans: the backup folder, or the old drive's read root.</summary>
    string ScanRoot { get; }
    string? Meta(string key);
    IReadOnlyList<BackupUser> Users();
    string? Payload(string itemId, string key);
    /// <summary>The keys an item saved payloads under (one per app rule, for example).</summary>
    IReadOnlyList<string> PayloadKeys(string itemId);
    /// <summary>The rows; <see cref="EntryStatus.Copied"/> ones can be restored (on an old drive: what the excludes and quarantine let through).</summary>
    IReadOnlyList<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null);
    IReadOnlyList<QuarantineRow> Quarantine();
    /// <summary>Where the pre-scan sees a row's file (under <see cref="ScanRoot"/>), to match Defender's findings to rows.</summary>
    string ScanPathOf(BackupEntry entry);
    /// <summary>A quarantined file that can be read for the opt-in re-check, or null when the backup does not hold it (a backup folder never does).</summary>
    string? QuarantinedFile(QuarantineRow row);
    /// <summary>The held copy of an opted-in quarantined file (<see cref="QuarantinedFile"/>), read inside the backup or the old drive.</summary>
    /// <exception cref="UnauthorizedAccessException">The backup does not hold it (not opted in, changed, missing), or it leads outside.</exception>
    Stream OpenQuarantined(QuarantineRow row);
    /// <summary>The content of a restorable file row.</summary>
    /// <exception cref="UnauthorizedAccessException">The row leads outside the backup or through a link, or its content is a program.</exception>
    /// <exception cref="InvalidOperationException">The row is not a restorable file.</exception>
    Stream OpenEntry(BackupEntry entry);
    /// <summary>A file an item kept beside its payload ("secrets\wifi\Home.xml", "settings\appearance\wall.jpg").</summary>
    /// <exception cref="UnauthorizedAccessException">The path leads outside the backup or through a link.</exception>
    Stream OpenStored(string relPath);
    /// <summary>A row's ACL and alternate streams kept in backup.db (format 3 on); null when not there (older backups keep a meta\ file).</summary>
    byte[]? Sidecar(BackupEntry entry) => null;
}

/// <summary>
/// A backup folder brought to the new PC: backup.db is opened with <see cref="BackupStore.OpenReadOnly"/> (immutable,
/// hardened, our tables only: a stranger's or tampered file cannot run code, replay a journal or point outside), and
/// every file is opened confined to the folder (no "..", no links, real location inside it).
/// </summary>
public sealed class FolderBackupReader : IBackupReader
{
    readonly BackupStore _store;
    readonly string _folder;

    /// <exception cref="InvalidDataException">Not a PCPorter backup, or tampered with.</exception>
    /// <exception cref="FileNotFoundException">No backup.db in the folder.</exception>
    public FolderBackupReader(string backupFolder)
    {
        _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupFolder));
        var db = BackupLayout.Db(_folder);
        if (!File.Exists(db)) throw new FileNotFoundException($"There is no PCPorter backup in {_folder} (backup.db is missing).", db);
        _store = BackupStore.OpenReadOnly(db);
    }

    public BackupReaderKind Kind => BackupReaderKind.Folder;
    public string ScanRoot => _folder;
    public string? Meta(string key) => _store.GetMeta(key);
    public IReadOnlyList<BackupUser> Users() => _store.Users();
    public string? Payload(string itemId, string key) => _store.Payload(itemId, key);
    public IReadOnlyList<string> PayloadKeys(string itemId) => _store.PayloadKeys(itemId);
    public IReadOnlyList<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null) => _store.Entries(itemId, status);
    public IReadOnlyList<QuarantineRow> Quarantine() => _store.Quarantine();
    public string ScanPathOf(BackupEntry entry) => Path.Combine(_folder, entry.ItemId, entry.StoredRelPath);
    /// <summary>
    /// Quarantined files are listed, not copied; only those the owner opted in are held, in opted-in\ (copied at backup
    /// or top-up time). Null unless the row is opted in and the held copy, read inside the folder, has the row's SHA-256.
    /// </summary>
    public string? QuarantinedFile(QuarantineRow row)
    {
        if (!row.OptedIn || BackupLayout.OptedInPath(_folder, row) is not { } path) return null;
        try
        {
            using var s = BackupReaders.OpenConfined(_folder, Path.GetRelativePath(_folder, path));
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s)) == row.Sha256 ? path : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public Stream OpenEntry(BackupEntry entry)
    {
        BackupReaders.RequireRestorable(entry);
        return BackupReaders.OpenConfined(_folder, Path.Combine(entry.ItemId, entry.StoredRelPath));
    }

    public Stream OpenQuarantined(QuarantineRow row) =>
        QuarantinedFile(row) is { } path ? BackupReaders.OpenConfined(_folder, Path.GetRelativePath(_folder, path))
            : throw new UnauthorizedAccessException("The backup does not hold this program (it was not opted in, or its copy changed).");

    public Stream OpenStored(string relPath) => BackupReaders.OpenConfined(_folder, relPath);

    public byte[]? Sidecar(BackupEntry entry) => _store.Sidecar(entry.Id);

    public void Dispose() => _store.Dispose();
}

/// <summary>
/// Restore straight from the old PC's drive or a disk image of it (plan 8 "direct restore"): the same excludes and
/// quarantine the backup applies are applied on the fly, and the items' backup halves run into a private staging
/// folder, so a direct restore sees exactly the rows, quarantine list and payloads a backup of that drive would have.
/// The staging folder (it can hold secrets: Wi-Fi profiles, password exports) is deleted when the reader is disposed.
/// </summary>
public sealed class OldDriveReader : IBackupReader
{
    readonly BackupSource _source;
    readonly BackupStore _store;
    readonly string _staging;

    OldDriveReader(BackupSource source, BackupStore store, string staging, IReadOnlyList<string> notes)
    {
        _source = source;
        _store = store;
        _staging = staging;
        Notes = notes;
    }

    /// <summary>Items whose backup half failed, and why.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <param name="source">An old drive or a mounted image (<see cref="BackupSource.OldDrive"/>, <see cref="BackupSource.Image"/>); owned by the reader.</param>
    /// <param name="staging">A new folder on this PC for the items' payloads; made private, deleted on dispose.</param>
    /// <param name="signatures">Signature check for the quarantine list (opt-in needs a valid signature).</param>
    public static OldDriveReader Open(BackupSource source, string staging, IReadOnlyList<IBackupItem> items, RuleSet? rules = null,
        ISignatureChecker? signatures = null, TimeProvider? time = null, CancellationToken ct = default)
    {
        if (source.Kind == SourceKind.Live) throw new ArgumentException("A direct restore reads an old drive or an image, not the running PC.", nameof(source));
        if (Directory.Exists(staging) && Directory.EnumerateFileSystemEntries(staging).Any())
            throw new IOException($"The staging folder {staging} is not empty.");
        Core.Case.CaseFolder.CreatePrivate(staging);
        rules ??= RuleSet.Default();
        signatures ??= new NoSignatureChecker();
        time ??= TimeProvider.System;
        var excludes = new ExcludeRules(rules);
        var store = BackupStore.Open(BackupLayout.Db(staging), time);
        var notes = new List<string>();
        try
        {
            using (source.Confine())
            {
                var enumerator = new FileEnumerator(Win32FileTree.Instance, excludes);
                var rows = new List<BackupEntry>();
                foreach (var root in source.Roots)
                    foreach (var e in enumerator.Enumerate(root, ct))
                        rows.Add(Screen(e, root.OriginalOf(e.RelPath), source.Reader, store, signatures));
                store.UpsertPlanned(rows);

                var context = new BackupContext(source.OldPc, source, staging, rules, excludes, time) { WorkFolder = Path.Combine(staging, "work") };
                foreach (var item in new ItemRegistry(items).Items)
                {
                    ct.ThrowIfCancellationRequested();
                    try { item.Backup(context, store, item.Inventory(context, ct).Where(p => p.Selected).ToList(), ct); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
                    {
                        notes.Add($"{item.Id}: {e.Message}");
                    }
                }
            }
            store.SetMeta("source_kind", source.Kind.ToString().ToLowerInvariant());
            store.SetMeta("direct", "1");
            return new OldDriveReader(source, store, staging, notes);
        }
        catch
        {
            store.Dispose();
            BackupReaders.DeleteStaging(staging);
            throw;
        }
    }

    /// <summary>A walked row as the backup would leave it: files the copy would take are restorable, programs are quarantined.</summary>
    static BackupEntry Screen(BackupEntry e, string? originalPath, ISourceReader reader, BackupStore store, ISignatureChecker signatures)
    {
        if (e.Status == EntryStatus.Skipped || e.Kind != EntryKind.File) return e;
        var reason = QuarantineRules.Classify(Path.GetFileName(e.RelPath), []);         // by name: as the copier, before reading
        var sha = "unreadable";
        try
        {
            using var s = reader.OpenRead(e.SourcePath);
            if (reason == QuarantineReason.None)
            {
                var first = new byte[QuarantineRules.HeaderBytes];
                int n = s.ReadAtLeast(first, first.Length, throwOnEndOfStream: false);
                reason = QuarantineRules.Classify("", first.AsSpan(0, n));             // by content: MZ whatever the name
                if (reason == QuarantineReason.None) return e with { Status = EntryStatus.Copied };
                s.Position = 0;
            }
            sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(s));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            if (reason == QuarantineReason.None) return e with { Status = EntryStatus.Failed, Error = x.Message };
        }
        var signature = signatures.Check(e.SourcePath);
        store.AddQuarantine(new QuarantineRow(e.SourcePath, e.Size, sha, QuarantineRules.Code(reason), signature.Status.ToString().ToLowerInvariant(), signature.Signer, false)
            { OriginalPath = originalPath });
        return e with { Status = EntryStatus.Skipped, Error = Copier.QuarantinePrefix + QuarantineRules.Describe(reason) };
    }

    public BackupReaderKind Kind => _source.Kind == SourceKind.Image ? BackupReaderKind.Image : BackupReaderKind.OldDrive;
    public string ScanRoot => _source.Roots.Count > 0 ? _source.Roots[0].ReadPath : _staging;
    public string? Meta(string key) => _store.GetMeta(key);
    public IReadOnlyList<BackupUser> Users() => _store.Users();
    public string? Payload(string itemId, string key) => _store.Payload(itemId, key);
    public IReadOnlyList<string> PayloadKeys(string itemId) => _store.PayloadKeys(itemId);
    public IReadOnlyList<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null) => _store.Entries(itemId, status);
    public IReadOnlyList<QuarantineRow> Quarantine() => _store.Quarantine();
    public string ScanPathOf(BackupEntry entry) => entry.SourcePath;

    /// <summary>The quarantined file on the old drive, when it is still there and inside it (no link on the way).</summary>
    public string? QuarantinedFile(QuarantineRow row)
    {
        using (_source.Confine()) return SourceFiles.IsInside(row.SourcePath) && File.Exists(Core.IO.LongPath.ForWin32(row.SourcePath)) ? row.SourcePath : null;
    }

    public Stream OpenQuarantined(QuarantineRow row)
    {
        if (QuarantinedFile(row) is not { } path) throw new UnauthorizedAccessException("The old drive does not hold this program any more.");
        using (_source.Confine()) return _source.Reader.OpenRead(path);
    }

    /// <summary>Read from the old drive (confined to it); the quarantine's content check is made again on the bytes read.</summary>
    public Stream OpenEntry(BackupEntry entry)
    {
        BackupReaders.RequireRestorable(entry);
        Stream s;
        using (_source.Confine()) s = _source.Reader.OpenRead(entry.SourcePath);
        try
        {
            var first = new byte[QuarantineRules.HeaderBytes];
            int n = s.ReadAtLeast(first, first.Length, throwOnEndOfStream: false);
            if (QuarantineRules.Classify("", first.AsSpan(0, n)) != QuarantineReason.None)
                throw new UnauthorizedAccessException($"{Path.GetFileName(entry.RelPath)} is a program now; it is not restored.");
            s.Position = 0;
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    public Stream OpenStored(string relPath) => BackupReaders.OpenConfined(_staging, relPath);

    public byte[]? Sidecar(BackupEntry entry) => _store.Sidecar(entry.Id);

    public void Dispose()
    {
        _store.Dispose();
        _source.Dispose();
        BackupReaders.DeleteStaging(_staging);
    }
}

static class BackupReaders
{
    public static void RequireRestorable(BackupEntry entry)
    {
        if (entry is not { Status: EntryStatus.Copied, Kind: EntryKind.File })
            throw new InvalidOperationException($"{entry.RelPath} is not a file that can be restored ({entry.Kind}, {entry.Status}).");
    }

    /// <summary>Opens a file inside <paramref name="root"/> only (no "..", no device or network path, no link on the way).</summary>
    public static Stream OpenConfined(string root, string relPath)
    {
        if (relPath.Length == 0 || Path.IsPathRooted(relPath) || relPath.Contains(':') || relPath.Split('\\', '/').Any(s => s is ".." or "."))
            throw new UnauthorizedAccessException($"\"{relPath}\" leads outside the backup; it was not read.");
        using (SourceFiles.Confine(root)) return SourceFiles.OpenRead(Path.Combine(root, relPath));
    }

    public static void DeleteStaging(string staging)
    {
        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
