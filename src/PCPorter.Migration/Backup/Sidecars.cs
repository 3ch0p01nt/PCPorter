using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PCPorter.Core.IO;

namespace PCPorter.Migration.Backup;

/// <summary>An alternate data stream of a file (Zone.Identifier: the Mark of the Web). <see cref="Data"/> is null when it was too large to keep.</summary>
public sealed record AltStream(string Name, long Size, byte[]? Data);

/// <summary>What a file carries besides its content: its ACL when it is not just inherited, and its alternate streams.</summary>
public sealed record FileMetadata(string? Sddl, IReadOnlyList<AltStream> Streams)
{
    public bool IsEmpty => Sddl is null && Streams.Count == 0;
}

/// <summary>Reads a source file's ACL and alternate streams (metadata opens only; streams through the confined reader).</summary>
public interface IMetadataReader
{
    /// <summary>Null when the file's metadata cannot be read.</summary>
    FileMetadata? Read(string sourcePath, ISourceReader source);
}

/// <summary>
/// The sidecar of a copied file (plan 5.2): <c>meta\&lt;item&gt;\&lt;stored path&gt;.json</c> with the ACL as SDDL (only when
/// it is not purely inherited) and each alternate stream, Zone.Identifier included. Written only when there is
/// something to keep, through the run's writer (partial, flush, rename), so it works the same on NTFS and exFAT.
/// </summary>
public static class Sidecars
{
    public const string Extension = ".json";
    /// <summary>Streams larger than this are listed with their size, not kept (alternate streams are normally tiny).</summary>
    public const long MaxStreamBytes = 16L << 20;

    public static string PathOf(string backupFolder, BackupEntry e) => BackupLayout.MetaOf(backupFolder, e) + Extension;

    /// <summary>The sidecar's content.</summary>
    public static byte[] ToJson(FileMetadata meta) =>
        JsonSerializer.SerializeToUtf8Bytes(new SidecarJson(1, meta.Sddl,
            meta.Streams.Select(s => new StreamJson(s.Name, s.Size, s.Data is null ? null : Convert.ToBase64String(s.Data))).ToList()), Options);

    public static void Write(IFileWriter writer, string path, FileMetadata meta)
    {
        var json = ToJson(meta);
        var partial = path + Copier.PartialSuffix;
        using (var s = writer.CreatePartial(partial))
        {
            s.Write(json);
            writer.FlushToDisk(s);
        }
        writer.Replace(partial, path);
    }

    /// <summary>A sidecar kept in backup.db (format 3 on: <see cref="BackupStore.Sidecar"/>).</summary>
    public static FileMetadata Read(byte[] json) => Read(new MemoryStream(json, writable: false));

    public static FileMetadata Read(string path)
    {
        using var s = File.OpenRead(LongPath.Prefix(Path.GetFullPath(path)));
        return Read(s);
    }

    /// <summary>The largest sidecar read back (a few kept streams of up to <see cref="MaxStreamBytes"/>, as base64); real ones are tiny.</summary>
    public const int MaxReadBytes = 64 << 20;

    /// <summary>A sidecar as the restore reads it from a backup (through the reader, confined to the backup).</summary>
    /// <exception cref="JsonException">Not a sidecar (garbage, a wrong shape, a null where none belongs).</exception>
    /// <exception cref="InvalidDataException">Larger than <see cref="MaxReadBytes"/>, or a stream's data is not base64.</exception>
    public static FileMetadata Read(Stream stream)
    {
        if (stream.CanSeek && stream.Length - stream.Position > MaxReadBytes) throw new InvalidDataException("The sidecar is too large.");
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        for (int n; (n = stream.Read(buffer)) > 0; ms.Write(buffer, 0, n))
            if (ms.Length + n > MaxReadBytes) throw new InvalidDataException("The sidecar is too large.");
        var j = JsonSerializer.Deserialize<SidecarJson>(ms.GetBuffer().AsSpan(0, (int)ms.Length), Options) ?? throw new InvalidDataException("Empty sidecar.");
        try { return new FileMetadata(j.Sddl, (j.Streams ?? []).Select(s => new AltStream(s.Name, s.Size, s.Data is null ? null : Convert.FromBase64String(s.Data))).ToList()); }
        catch (FormatException e) { throw new InvalidDataException($"A stream in the sidecar is damaged: {e.Message}", e); }
    }

    /// <summary>True when the ACL is more than what the folder passes down: a protected DACL, no DACL, or an ACE set on the file itself.</summary>
    public static bool IsNonDefault(string sddl)
    {
        var sd = new RawSecurityDescriptor(sddl);
        if (sd.DiscretionaryAcl is null || sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)) return true;
        foreach (GenericAce ace in sd.DiscretionaryAcl)
            if (!ace.AceFlags.HasFlag(AceFlags.Inherited)) return true;
        return false;
    }

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true,
        // A sidecar read back comes from the backup: "streams": [null] or a stream without a name is a bad sidecar.
        RespectNullableAnnotations = true, TypeInfoResolver = Core.Security.UntrustedJson.Resolver(), Converters = { Core.Security.UntrustedJson.NoNullElements },
    };

    sealed record SidecarJson(int Version, string? Sddl, List<StreamJson>? Streams);
    sealed record StreamJson(string Name, long Size, string? Data);
}

/// <summary>The real metadata reader: GetSecurityInfo (owner, group, DACL) and FindFirstStreamW, both on \\?\ paths.</summary>
public sealed class Win32MetadataReader : IMetadataReader
{
    public static readonly Win32MetadataReader Instance = new();

    public FileMetadata? Read(string sourcePath, ISourceReader source)
    {
        var sddl = Sddl(sourcePath);
        if (sddl is null) return null;
        var streams = new List<AltStream>();
        foreach (var (name, size) in StreamNames(sourcePath))
        {
            if (size > Sidecars.MaxStreamBytes) { streams.Add(new AltStream(name, size, null)); continue; }
            try
            {
                using var s = source.OpenRead(sourcePath + ":" + name);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                streams.Add(new AltStream(name, ms.Length, ms.ToArray()));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new FileMetadata(Sidecars.IsNonDefault(sddl) ? sddl : null, streams);
    }

    static string? Sddl(string path)
    {
        // READ_CONTROL only; backup semantics, the link itself, no cloud download.
        using var h = CreateFile(LongPath.Prefix(path), 0x00020000, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000 | 0x00100000, IntPtr.Zero);
        if (h.IsInvalid) return null;
        const uint Info = 0x1 | 0x2 | 0x4;      // owner, group, DACL
        if (GetSecurityInfo(h, 1 /* SE_FILE_OBJECT */, Info, out _, out _, out _, out _, out var sd) != 0) return null;
        try
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptor(sd, 1, Info, out var str, out _)) return null;
            try { return Marshal.PtrToStringUni(str); }
            finally { LocalFree(str); }
        }
        finally { LocalFree(sd); }
    }

    /// <summary>Named data streams (not the file's own "::$DATA").</summary>
    static List<(string Name, long Size)> StreamNames(string path)
    {
        var list = new List<(string, long)>();
        var h = FindFirstStream(LongPath.Prefix(path), 0, out var data, 0);
        if (h == new IntPtr(-1)) return list;
        try
        {
            do
            {
                var raw = data.cStreamName;                                  // ":Zone.Identifier:$DATA"
                if (!raw.EndsWith(":$DATA", StringComparison.Ordinal) || raw == "::$DATA") continue;
                list.Add((raw[1..^":$DATA".Length], data.StreamSize));
            }
            while (FindNextStream(h, out data));
        }
        finally { FindClose(h); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WIN32_FIND_STREAM_DATA
    {
        public long StreamSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string cStreamName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetSecurityInfo(SafeFileHandle h, int objectType, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr sd, uint revision, uint info, out IntPtr str, out uint length);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr LocalFree(IntPtr p);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstStreamW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr FindFirstStream(string name, int level, out WIN32_FIND_STREAM_DATA data, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextStreamW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindNextStream(IntPtr h, out WIN32_FIND_STREAM_DATA data);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindClose(IntPtr h);
}
