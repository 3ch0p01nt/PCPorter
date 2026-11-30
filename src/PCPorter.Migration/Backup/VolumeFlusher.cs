using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PCPorter.Migration.Backup;

/// <summary>Forces everything written on the backup drive (data, names, times, folders) onto the drive itself.</summary>
public interface IVolumeFlusher
{
    /// <exception cref="IOException">The drive could not be flushed (unplugged, gone): nothing written since the last flush counts.</exception>
    void Flush();
}

/// <summary>
/// Backup speed F1 (docs/plans/2026-11-30-backup-speed.md): one flush of the whole backup drive before each commit of
/// backup.db, instead of one per file. FlushFileBuffers on the volume (<c>\\.\E:</c>) makes the file system write the data
/// and metadata of every modified file on it and the device flush its cache, so every file finished before the call is
/// on the drive. Opening the volume needs administrator rights; without them (or for a folder without a drive letter)
/// there is no flusher and each file is flushed on its own as before.
/// </summary>
public sealed class VolumeFlusher : IVolumeFlusher
{
    readonly char _letter;

    VolumeFlusher(char letter) => _letter = letter;

    /// <summary>The flusher for the drive holding <paramref name="folder"/>, tried once now; null when it cannot be used.</summary>
    public static IVolumeFlusher? TryFor(string folder)
    {
        string? root;
        try { root = Path.GetPathRoot(Path.GetFullPath(folder)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (root is not { Length: 3 } || root[1] != ':' || !char.IsAsciiLetter(root[0])) return null;
        var flusher = new VolumeFlusher(char.ToUpperInvariant(root[0]));
        try { flusher.Flush(); return flusher; }
        catch (IOException) { return null; }
    }

    public void Flush()
    {
        using var h = CreateFileW($@"\\.\{_letter}:", GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h.IsInvalid) throw Error($"Drive {_letter}: could not be opened to save what was written");
        if (!FlushFileBuffers(h)) throw Error($"What was written to drive {_letter}: could not be saved");
    }

    static IOException Error(string what)
    {
        int code = Marshal.GetLastPInvokeError();
        return new IOException($"{what} (Windows error {code}).", unchecked((int)0x80070000) | code);
    }

    const uint GenericWrite = 0x40000000, FileShareRead = 1, FileShareWrite = 2, OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FlushFileBuffers(SafeFileHandle handle);
}

/// <summary>The run's writer when the drive is flushed as a whole: each file is not flushed on its own.</summary>
sealed class DeferredFlushWriter(IFileWriter inner) : IFileWriter
{
    public Stream? CreateNew(string finalPath) => inner.CreateNew(finalPath);
    public Stream CreatePartial(string partialPath) => inner.CreatePartial(partialPath);
    public void FlushToDisk(Stream stream) { }                 // the drive flush before the commit covers it
    public void Replace(string partialPath, string finalPath) => inner.Replace(partialPath, finalPath);
    public void SetTimesAndAttributes(Stream stream, FileTimes times, FileAttributes attributes) => inner.SetTimesAndAttributes(stream, times, attributes);
    public void Delete(string path) => inner.Delete(path);
    public bool MakeSparse(Stream stream) => inner.MakeSparse(stream);
}
