using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PCPorter.Core.IO;

namespace PCPorter.Migration.Backup;

/// <summary>One folder entry as the listing reports it (a link is described, not followed).</summary>
public readonly record struct TreeEntry(string Name, FileAttributes Attributes, uint ReparseTag, long Size, FileTimes Times)
{
    public const uint SymlinkTag = 0xA000000C;

    public bool IsLink => Attributes.HasFlag(FileAttributes.ReparsePoint) && (ReparseTag & 0x20000000) != 0;    // name surrogate
    public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
}

/// <summary>The old PC's folders as the enumerator walks them. Read-only; nothing here follows a link or opens file content.</summary>
public interface IFileTree
{
    /// <summary>The folder's entries (no "." or ".."). A folder that is itself a link is refused.</summary>
    /// <exception cref="IOException">The folder cannot be listed (also: UnauthorizedAccessException).</exception>
    IReadOnlyList<TreeEntry> List(string folder);
    /// <summary>Where a junction or symbolic link points, as stored in it; null when unreadable.</summary>
    string? LinkTarget(string path);
    /// <summary>For a file with more than one name (hard links): a key every name of it shares; null for a file with one name.</summary>
    string? HardLinkKey(string path);
    /// <summary>The bytes a sparse file really takes on the old PC, or null.</summary>
    long? Allocated(string path);
    /// <summary>
    /// A folder's own times, or null. A listing reports folder times from the parent's index, which NTFS updates late
    /// (a file just written in it is not reflected yet).
    /// </summary>
    FileTimes? FolderTimes(string folder);
}

/// <summary>
/// The real tree: FindFirstFileEx with the basic info level and large fetch (plan 5.1), \\?\ paths (long names, trailing
/// dots), metadata-only opens with FILE_FLAG_OPEN_REPARSE_POINT and FILE_FLAG_OPEN_NO_RECALL (no link followed, no cloud
/// file downloaded).
/// </summary>
public sealed class Win32FileTree : IFileTree
{
    public static readonly Win32FileTree Instance = new();

    public IReadOnlyList<TreeEntry> List(string folder)
    {
        if (FileIdentity.Entry(folder) is not { } self) throw new DirectoryNotFoundException($"{folder} was not found.");
        if (self.IsLink) throw new UnauthorizedAccessException($"{folder} is a link; it was not followed.");
        var list = new List<TreeEntry>();
        using var find = FindFirstFileEx(Path.Combine(LongPath.Prefix(folder), "*"), 1 /* FindExInfoBasic */, out var data, 0, IntPtr.Zero, 2 /* LARGE_FETCH */);
        if (find.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 2 /* FILE_NOT_FOUND: empty */) return list;
            throw Marshal.GetExceptionForHR(unchecked((int)0x80070000) | error) ?? new IOException($"{folder} could not be listed (error {error}).");
        }
        do
        {
            if (data.cFileName is "." or "..") continue;
            var attrs = (FileAttributes)data.dwFileAttributes;
            list.Add(new TreeEntry(data.cFileName, attrs, attrs.HasFlag(FileAttributes.ReparsePoint) ? data.dwReserved0 : 0,
                ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow,
                new FileTimes(Time(data.ftCreationTime), Time(data.ftLastWriteTime), Time(data.ftLastAccessTime))));
        }
        while (FindNextFile(find, out data));
        return list;
    }

    public string? LinkTarget(string path)
    {
        using var h = OpenMetadata(path);
        if (h is null) return null;
        var buffer = new byte[16 * 1024];
        if (!DeviceIoControl(h, 0x000900A8 /* FSCTL_GET_REPARSE_POINT */, IntPtr.Zero, 0, buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < 16)
            return null;
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        int pathStart = tag switch { 0xA0000003 => 16, TreeEntry.SymlinkTag => 20, _ => -1 };
        if (pathStart < 0) return null;
        return Name(buffer, returned, pathStart, 12) ?? Name(buffer, returned, pathStart, 8);     // print name, else the substitute name
    }

    static string? Name(byte[] buffer, int length, int pathStart, int fieldAt)
    {
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(fieldAt)), size = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(fieldAt + 2));
        return size > 0 && pathStart + offset + size <= length ? System.Text.Encoding.Unicode.GetString(buffer, pathStart + offset, size) : null;
    }

    public string? HardLinkKey(string path)
    {
        using var h = OpenMetadata(path);
        if (h is null || !GetFileInformationByHandle(h, out var info) || info.NumberOfLinks < 2) return null;
        return $"{info.VolumeSerialNumber:x8}-{info.FileIndexHigh:x8}{info.FileIndexLow:x8}";
    }

    public FileTimes? FolderTimes(string folder)
    {
        using var h = OpenMetadata(folder);
        if (h is null || !GetFileInformationByHandle(h, out var i)) return null;
        return new FileTimes(Time(new FILETIME { Low = i.CreationLow, High = i.CreationHigh }), Time(new FILETIME { Low = i.LastWriteLow, High = i.LastWriteHigh }),
            Time(new FILETIME { Low = i.LastAccessLow, High = i.LastAccessHigh }));
    }

    public long? Allocated(string path)
    {
        uint low = GetCompressedFileSize(LongPath.Prefix(path), out uint high);
        return low == 0xFFFFFFFF && Marshal.GetLastPInvokeError() != 0 ? null : ((long)high << 32) | low;
    }

    static SafeFileHandle? OpenMetadata(string path)
    {
        // FILE_READ_ATTRIBUTES only; BACKUP_SEMANTICS (folders), OPEN_REPARSE_POINT (the link itself), OPEN_NO_RECALL.
        var h = CreateFile(LongPath.Prefix(path), 0x80, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000 | 0x00100000, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    static DateTime Time(FILETIME t)
    {
        long ticks = ((long)t.High << 32) | t.Low;
        return ticks <= 0 ? DateTime.FromFileTimeUtc(0) : DateTime.FromFileTimeUtc(ticks);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FILETIME { public uint Low, High; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    sealed class FindHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstFileExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern FindHandle FindFirstFileEx(string name, int infoLevel, out WIN32_FIND_DATA data, int searchOp, IntPtr filter, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindNextFile(FindHandle h, out WIN32_FIND_DATA data);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindClose(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuffer, int inSize, [Out] byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetCompressedFileSizeW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetCompressedFileSize(string name, out uint high);
}
