using System.Buffers;
using PCPorter.Collectors.Sources;
using PCPorter.Core.IO;
using PCPorter.Migration.Quarantine;
using Q = PCPorter.Migration.Quarantine.QuarantineReason;

namespace PCPorter.Migration.Backup;

/// <summary>Reads files of the old PC (live through a snapshot, or a plugged-in drive).</summary>
public interface ISourceReader
{
    Stream OpenRead(string path);
}

/// <summary>The real reader: confined to the source drive, never downloads cloud placeholders, takes long paths.</summary>
public sealed class NoRecallSource : ISourceReader
{
    public Stream OpenRead(string path) => SourceFiles.OpenReadNoRecall(path);
}

/// <summary>Writes into the backup folder. The real one is <see cref="FileSystemWriter"/>; tests inject faults (unplug, disk full).</summary>
public interface IFileWriter
{
    /// <summary>
    /// Creates <paramref name="finalPath"/> (and its folders) when nothing is there yet; null when a file is already there
    /// (a top-up: the copy then goes through a partial and <see cref="Replace"/>, so a crash keeps the old copy).
    /// </summary>
    Stream? CreateNew(string finalPath);
    /// <summary>Creates (or truncates) <paramref name="partialPath"/> and its folders.</summary>
    Stream CreatePartial(string partialPath);
    /// <summary>Flushes the file's data to the drive itself, not just to Windows' cache.</summary>
    void FlushToDisk(Stream stream);
    /// <summary>Renames the partial file to its final name, replacing an older copy.</summary>
    void Replace(string partialPath, string finalPath);
    /// <summary>Sets the times and attributes on the open file (after its last write), so no second open is needed.</summary>
    void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes);
    /// <summary>Best effort: removes a file if it is there.</summary>
    void Delete(string path);
    /// <summary>Marks a new partial file sparse (NTFS); false where the drive cannot hold sparse files (exFAT): it is written full.</summary>
    bool MakeSparse(Stream stream) => false;
}

/// <summary>The backup folder on a real drive, every path in its \\?\ form (long paths).</summary>
public sealed class FileSystemWriter : IFileWriter
{
    public Stream? CreateNew(string finalPath)
    {
        var p = LongPath.Prefix(finalPath);
        try { return Open(p); }
        catch (DirectoryNotFoundException) { }                              // the folder's first file: make it once, here
        catch (IOException e) when ((e.HResult & 0xFFFF) is 80 or 183) { return null; }      // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        try { return Open(p); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 80 or 183) { return null; }

        static FileStream Open(string p) => new(p, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1);
    }

    public Stream CreatePartial(string partialPath)
    {
        var p = LongPath.Prefix(partialPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        return new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);
    }

    public void FlushToDisk(Stream stream)
    {
        if (stream is FileStream fs) fs.Flush(flushToDisk: true);
        else stream.Flush();
    }

    public void Replace(string partialPath, string finalPath)
    {
        var target = LongPath.Prefix(finalPath);
        // A top-up replaces the copy made last time, which carries the old file's read-only attribute.
        if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
        File.Move(LongPath.Prefix(partialPath), target, overwrite: true);
    }

    public void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes)
    {
        // On the open handle, after the last write: times set explicitly are not changed again when the file closes.
        var h = ((FileStream)stream).SafeFileHandle;
        File.SetCreationTimeUtc(h, times.CreatedUtc);
        File.SetLastWriteTimeUtc(h, times.ModifiedUtc);
        File.SetLastAccessTimeUtc(h, times.AccessedUtc);
        File.SetAttributes(h, attributes == 0 ? FileAttributes.Normal : attributes);     // read-only too: it only stops later opens
    }

    public void Delete(string path)
    {
        try
        {
            var p = LongPath.Prefix(path);
            if (!File.Exists(p)) return;
            File.SetAttributes(p, FileAttributes.Normal);
            File.Delete(p);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public bool MakeSparse(Stream stream) =>
        stream is FileStream fs && DeviceIoControl(fs.SafeFileHandle, 0x000900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);
}

/// <summary>Quarantined: listed in backup.db (quarantine table), not copied (design 2026-11-27 section 4).</summary>
public enum CopyOutcome { Copied, Skipped, Failed, Quarantined }

public enum CopyFailure { None, SourceGone, SourceLocked, SourceUnreadable, AccessDenied, TargetGone, DiskFull, TargetError }

/// <param name="Reason">Why it was skipped or failed, in plain words (stored as the row's error).</param>
public sealed record CopyResult(CopyOutcome Outcome, CopyFailure Failure, string? HashXx3, long Size, string? Reason, int Attempts)
{
    /// <summary>The backup drive is full or gone: the run pauses and this file is copied again later (its row stays planned).</summary>
    public bool PausesRun => Failure is CopyFailure.TargetGone or CopyFailure.DiskFull;

    public Q Quarantine { get; init; }
}

/// <summary>
/// Copies one file into the backup (plan 2026-11-28 section 5.1, backup speed F2): a new file is written under its final
/// name in one open, its times and attributes set on that open file, then flushed (or, in a run with a drive-wide flush,
/// left for the flush before its row is committed: <see cref="BackupStore.BeforeCommit"/>). A file already in the
/// backup (a top-up) goes through name.partial and a rename, so a crash keeps the old copy. Its row is committed after.
/// A source read error is retried <see cref="ReadRetries"/> times,
/// then becomes a failed row and the run goes on; a full or unplugged drive stops at once (<see cref="CopyResult.PausesRun"/>).
/// Cloud placeholders are never opened. With <paramref name="quarantine"/>, programs, scripts, macro documents and disk
/// images (by name, never opened) and files that start like a program (MZ, seen in the first bytes read) are not
/// copied but returned as <see cref="CopyOutcome.Quarantined"/>. A sparse file stays sparse where the drive allows it.
/// </summary>
public sealed class Copier(ISourceReader source, IFileWriter writer, int bufferSize = FileHasher.BufferSize, Action<TimeSpan, CancellationToken>? wait = null,
    bool quarantine = false)
{
    public const int ReadRetries = 3;
    public const string PartialSuffix = ".partial";

    /// <summary>The attributes a copy keeps; the rest (compressed, sparse, placeholder ...) describe the old PC's storage.</summary>
    const FileAttributes Kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;

    static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
    const string CloudOnly = "A cloud-only file: it was not downloaded (it comes back from the cloud on the new PC).";

    readonly Action<TimeSpan, CancellationToken> _wait = wait ?? ((delay, ct) => ct.WaitHandle.WaitOne(delay));

    /// <summary>Copies and records the result in <paramref name="store"/> (a pausing failure leaves the row planned).</summary>
    public CopyResult CopyAndRecord(BackupStore store, BackupEntry entry, string finalPath, CancellationToken ct)
    {
        var r = Copy(entry, finalPath, ct);
        switch (r.Outcome)
        {
            case CopyOutcome.Copied: store.MarkCopied(entry.Id, r.HashXx3!, r.Size, entry.Times); break;
            case CopyOutcome.Skipped or CopyOutcome.Quarantined: store.MarkSkipped(entry.Id, r.Reason!); break;
            case CopyOutcome.Failed when !r.PausesRun: store.MarkFailed(entry.Id, r.Reason!); break;
        }
        return r;
    }

    /// <summary>False when <see cref="Copy"/> settles the entry without opening its source (a cloud placeholder, a program by name).</summary>
    public static bool Opens(BackupEntry entry, bool quarantine = false) =>
        (entry.Attrs & FileIdentity.RecallAttributes) == 0 && !(quarantine && ByName(entry) != Q.None);

    static Q ByName(BackupEntry e) => QuarantineRules.Classify(e.RelPath, []);

    static CopyResult Quarantined(Q reason, int attempts) =>
        new(CopyOutcome.Quarantined, CopyFailure.None, null, 0, QuarantinePrefix + QuarantineRules.Describe(reason), attempts) { Quarantine = reason };

    public const string QuarantinePrefix = "Quarantine: ";

    public CopyResult Copy(BackupEntry entry, string finalPath, CancellationToken ct)
    {
        if ((entry.Attrs & FileIdentity.RecallAttributes) != 0) return new(CopyOutcome.Skipped, CopyFailure.None, null, 0, CloudOnly, 0);
        if (quarantine && ByName(entry) is var named and not Q.None) return Quarantined(named, 0);
        var partial = finalPath + PartialSuffix;
        bool sparse = entry.Attrs.HasFlag(FileAttributes.SparseFile);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                string? written = null;         // the file this attempt created: removed again when it fails
                try
                {
                    string hash;
                    long length;
                    bool replacing = false;
                    using (var src = OpenSource(entry.SourcePath))
                    {
                        // A new file is written under its final name in one open; one already in the backup (a top-up)
                        // through a partial, so a crash before the rename keeps the old copy.
                        var dst = writer.CreateNew(finalPath);
                        if (dst is not null) written = finalPath;
                        else { dst = writer.CreatePartial(partial); written = partial; replacing = true; }
                        using (dst)
                        {
                            bool keepSparse = sparse && writer.MakeSparse(dst);
                            (hash, length) = FileHasher.CopyAndHash(new SourceGuard(src), dst, buffer, ct, keepSparse,
                                quarantine ? first => QuarantineRules.Classify("", first) == Q.None : null);
                            writer.SetTimesAndAttributes(dst, entry.Times, entry.Attrs & Kept);
                            writer.FlushToDisk(dst);
                        }
                    }
                    if (replacing) writer.Replace(partial, finalPath);
                    return new(CopyOutcome.Copied, CopyFailure.None, hash, length, null, attempt);
                }
                catch (FileHasher.RejectedException)
                {
                    Remove(written);
                    return Quarantined(Q.MzHeader, attempt);
                }
                catch (SourceFault f) when (f.InnerException is CloudOnlyFileException)
                {
                    Remove(written);
                    return new(CopyOutcome.Skipped, CopyFailure.None, null, 0, CloudOnly, attempt);
                }
                catch (SourceFault f)
                {
                    Remove(written);
                    var (failure, retry) = ClassifySource(f.InnerException!);
                    if (retry && attempt <= ReadRetries)
                    {
                        _wait(RetryDelays[attempt - 1], ct);
                        continue;
                    }
                    return new(CopyOutcome.Failed, failure, null, 0, SourceReason(failure, f.InnerException!, attempt), attempt);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Remove(written);
                    var failure = ClassifyTarget(e);
                    return new(CopyOutcome.Failed, failure, null, 0, TargetReason(failure, e), attempt);
                }
                catch
                {
                    Remove(written);      // cancelled, or a bug: never leave a half-written file behind
                    throw;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    void Remove(string? written)
    {
        if (written is not null) writer.Delete(written);
    }

    Stream OpenSource(string path)
    {
        try { return source.OpenRead(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceFault(e); }
    }

    static (CopyFailure Failure, bool Retry) ClassifySource(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => (CopyFailure.SourceGone, false),
        UnauthorizedAccessException => (CopyFailure.AccessDenied, false),
        IOException when Win32(e) is 32 or 33 => (CopyFailure.SourceLocked, true),       // sharing / lock violation
        _ => (CopyFailure.SourceUnreadable, true),
    };

    internal static CopyFailure ClassifyTarget(Exception e) => e switch
    {
        DirectoryNotFoundException or DriveNotFoundException => CopyFailure.TargetGone,
        IOException when Win32(e) is 112 or 39 => CopyFailure.DiskFull,                  // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
        // not ready, device not connected, network/device gone, invalid drive, no such device, volume changed, hardware error, write protected
        IOException when Win32(e) is 21 or 1167 or 55 or 15 or 433 or 1006 or 483 or 19 => CopyFailure.TargetGone,
        _ => CopyFailure.TargetError,
    };

    static int Win32(Exception e) => (e.HResult & 0xFFFF0000) == 0x80070000 ? e.HResult & 0xFFFF : 0;

    static string SourceReason(CopyFailure failure, Exception e, int attempts) => failure switch
    {
        CopyFailure.SourceGone => "The file was deleted or moved before it could be copied.",
        CopyFailure.AccessDenied => "Windows refused access to the file.",
        CopyFailure.SourceLocked => $"Another program kept the file open (tried {attempts} times).",
        _ => $"The file could not be read (tried {attempts} times): {e.Message}",
    };

    static string TargetReason(CopyFailure failure, Exception e) => failure switch
    {
        CopyFailure.DiskFull => "The backup drive is full.",
        CopyFailure.TargetGone => "The backup drive cannot be written to (unplugged or write-protected).",
        _ => $"The file could not be written to the backup drive: {e.Message}",
    };

    /// <summary>Marks an error as the source's, so it is never mistaken for a backup-drive error.</summary>
    sealed class SourceFault(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Read-only view of the source stream that turns its read errors into <see cref="SourceFault"/>.</summary>
    sealed class SourceGuard(Stream inner) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceFault(e); }
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
