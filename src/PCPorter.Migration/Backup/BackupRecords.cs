namespace PCPorter.Migration.Backup;

public enum EntryKind { File, Dir, Symlink, Junction, HardLink }

/// <summary>
/// planned: to copy; copied: committed (size, times, hash); skipped: left out on purpose (Error says why); failed: Error
/// says why; deleted: a secret the owner deleted from the backup after the restore ("Delete the secrets", plan 7.8), so
/// verify and the reports say so instead of calling it missing (Error says when).
/// </summary>
public enum EntryStatus { Planned, Copied, Skipped, Failed, Deleted }

/// <summary>
/// A file's three timestamps, UTC, to the 100 ns tick. Kept in backup.db because exFAT (most backup drives) stores
/// them at 10 ms and its times are not what restore should trust.
/// </summary>
public readonly record struct FileTimes(DateTime CreatedUtc, DateTime ModifiedUtc, DateTime AccessedUtc);

/// <summary>
/// One row of the backup plan/journal. <see cref="RelPath"/> is the ORIGINAL relative path (the old PC's name, the row's
/// key); <see cref="StoredPath"/> is where it sits in the backup when that name could not be used as is (reserved
/// names, trailing dots, case collisions), with <see cref="NameNote"/> saying why. Null means stored under its own name.
/// </summary>
public sealed record BackupEntry(string ItemId, string RelPath, string SourcePath, EntryKind Kind, long Size, FileTimes Times, FileAttributes Attrs)
{
    public long Id { get; init; }
    public string? StoredPath { get; init; }
    public string? NameNote { get; init; }
    public string? HashXx3 { get; init; }
    public string? LinkTarget { get; init; }
    public string? HardLinkGroup { get; init; }
    public bool HasSidecar { get; init; }
    public EntryStatus Status { get; init; } = EntryStatus.Planned;
    public string? Error { get; init; }
    /// <summary>A skipped row: the exclude rule or category that left it out ("caches", "app:firefox"). Not stored in backup.db.</summary>
    public string? SkipRule { get; init; }
    /// <summary>A skipped folder sized during the walk (<see cref="FileEnumerator"/> sizeSkipped): its files; <see cref="Size"/> holds their bytes. Not stored.</summary>
    public int? FilesInside { get; init; }

    /// <summary>The path inside the backup (the name map applied).</summary>
    public string StoredRelPath => StoredPath ?? RelPath;
}

public sealed record BackupUser(string OldSid, string Name, string? ProfilePath, bool Selected);

/// <summary>A file listed, not copied (design 2026-11-27 section 4). Reason: extension | mz-header | macro | disk-image | shortcut | defender.</summary>
/// <param name="SourcePath">Where the file was read (the plugged-in old drive, a snapshot, the running PC): the key of the row.</param>
public sealed record QuarantineRow(string SourcePath, long Size, string Sha256, string Reason, string SignatureStatus, string? Signer, bool OptedIn)
{
    /// <summary>Where the file was on the old PC (C:\Users\bob\Downloads\setup.exe); null in a backup made before format 2.</summary>
    public string? OriginalPath { get; init; }

    /// <summary>The path to show the owner: the old PC's own path when it is known.</summary>
    public string Shown => OriginalPath ?? SourcePath;
}

/// <summary>Another run (another PCPorter window, the CLI) has this backup open for writing.</summary>
public sealed class BackupInUseException(string path, Exception inner)
    : IOException($"This backup is being written by another PCPorter run ({path}). Finish or close that run first.", inner);

public sealed class BackupTooNewException(int version)
    : Exception($"This backup was made by a newer PCPorter (backup format {version}). Update PCPorter to open it.");
