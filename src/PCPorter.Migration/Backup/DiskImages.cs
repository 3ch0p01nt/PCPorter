using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PCPorter.Migration.Backup;

/// <summary>A disk image attached read-only; detached when disposed.</summary>
public interface IMountedImage : IDisposable
{
    /// <summary>Its volumes as \\?\Volume{...}\ roots (no drive letter needed).</summary>
    IReadOnlyList<string> VolumeRoots { get; }
}

public interface IDiskImageMounter
{
    /// <summary>Attaches a .vhd/.vhdx read-only (Windows never writes to it). Needs administrator rights.</summary>
    /// <exception cref="IOException">It could not be attached.</exception>
    IMountedImage MountReadOnly(string imagePath);
}

/// <summary>
/// Windows Backup (Backup and Restore, Windows 7) system images: <c>WindowsImageBackup\&lt;PC&gt;\Backup &lt;date&gt;\*.vhdx</c>.
/// Given that folder, its PC folder, or the drive or folder holding it, the newest backup's disk images are returned,
/// largest first (the Windows volume is normally the largest; the EFI and recovery partitions are small).
/// </summary>
public static class WindowsBackupImage
{
    public static IReadOnlyList<string> Find(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        var candidates = new List<string>();
        foreach (var start in new[] { Path.Combine(folder, "WindowsImageBackup"), folder })
        {
            if (!Directory.Exists(start)) continue;
            // start may be WindowsImageBackup (PC folders below), a PC folder (Backup folders below), or a Backup folder.
            candidates.AddRange(BackupFolders(start));
            foreach (var pc in SafeDirs(start)) candidates.AddRange(BackupFolders(pc));
            if (candidates.Count > 0) break;
        }
        var newest = candidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).FirstOrDefault();
        if (newest is null) return [];
        return Images(newest).OrderByDescending(f => new FileInfo(f).Length).ToList();
    }

    static IEnumerable<string> BackupFolders(string dir) =>
        SafeDirs(dir).Where(d => Path.GetFileName(d).StartsWith("Backup ", StringComparison.OrdinalIgnoreCase) && Images(d).Any());

    static IEnumerable<string> Images(string dir)
    {
        try { return Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}

/// <summary>
/// The real mounter (virtdisk.dll): OpenVirtualDisk for read-only attach, AttachVirtualDisk with
/// ATTACH_VIRTUAL_DISK_FLAG_READ_ONLY (not permanent: closing the handle detaches it), then the volumes whose disk
/// extents lie on the attached disk. Needs administrator rights, so it is exercised by the smoke run only (task 7.1).
/// </summary>
public sealed class VirtDiskMounter : IDiskImageMounter
{
    public static readonly VirtDiskMounter Instance = new();
    public static readonly TimeSpan VolumeWait = TimeSpan.FromSeconds(10);

    public IMountedImage MountReadOnly(string imagePath)
    {
        var type = new VIRTUAL_STORAGE_TYPE { DeviceId = 0, VendorId = Guid.Empty };     // detected from the file
        const uint AccessAttachRo = 0x00010000, AccessGetInfo = 0x00080000;
        int rc = OpenVirtualDisk(ref type, imagePath, AccessAttachRo | AccessGetInfo, 0, IntPtr.Zero, out var disk);
        if (rc != 0) throw Error("open", rc);
        try
        {
            var attach = new ATTACH_VIRTUAL_DISK_PARAMETERS { Version = 1 };
            rc = AttachVirtualDisk(disk, IntPtr.Zero, 0x1 /* READ_ONLY */, 0, ref attach, IntPtr.Zero);
            if (rc != 0) throw Error("attach", rc);
            int size = 520;
            var sb = new StringBuilder(size / 2);
            rc = GetVirtualDiskPhysicalPath(disk, ref size, sb);
            if (rc != 0) throw Error("find", rc);
            var physical = sb.ToString();                                     // \\.\PhysicalDriveN
            if (!int.TryParse(physical.AsSpan(physical.LastIndexOfAny(['e', 'E']) + 1), out int diskNumber)) throw new IOException($"Unexpected disk path {physical}.");
            var deadline = DateTime.UtcNow + VolumeWait;
            List<string> volumes;
            while ((volumes = VolumesOn(diskNumber)).Count == 0 && DateTime.UtcNow < deadline) Thread.Sleep(250);
            return new Mounted(disk, volumes);
        }
        catch { disk.Dispose(); throw; }
    }

    static IOException Error(string step, int rc) => new($"The disk image could not be {step switch { "open" => "opened", "attach" => "attached read-only", _ => "found after attaching" }} (error {rc}).", unchecked((int)0x80070000) | rc);

    static List<string> VolumesOn(int diskNumber)
    {
        var list = new List<string>();
        var name = new StringBuilder(64);
        using var find = FindFirstVolume(name, name.Capacity);
        if (find.IsInvalid) return list;
        do
        {
            var volume = name.ToString();                                     // \\?\Volume{guid}\
            using var h = CreateFile(volume.TrimEnd('\\'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            var buffer = new byte[256];
            if (!DeviceIoControl(h, 0x00560000 /* IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS */, IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero)) continue;
            int count = BitConverter.ToInt32(buffer, 0);
            for (int i = 0; i < count && 8 + i * 24 + 4 <= buffer.Length; i++)
                if (BitConverter.ToInt32(buffer, 8 + i * 24) == diskNumber) { list.Add(volume); break; }
        }
        while (FindNextVolume(find, name, name.Capacity));
        return list;
    }

    sealed class Mounted(SafeFileHandle disk, IReadOnlyList<string> volumes) : IMountedImage
    {
        public IReadOnlyList<string> VolumeRoots => volumes;
        public void Dispose() => disk.Dispose();          // not attached permanently: closing the handle detaches it
    }

    [StructLayout(LayoutKind.Sequential)]
    struct VIRTUAL_STORAGE_TYPE { public uint DeviceId; public Guid VendorId; }

    [StructLayout(LayoutKind.Sequential)]
    struct ATTACH_VIRTUAL_DISK_PARAMETERS { public int Version; public uint Reserved; }

    sealed class VolumeFind() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindVolumeClose(handle);
    }

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int OpenVirtualDisk(ref VIRTUAL_STORAGE_TYPE type, string path, uint access, int flags, IntPtr parameters, out SafeFileHandle handle);

    [DllImport("virtdisk.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int AttachVirtualDisk(SafeFileHandle disk, IntPtr securityDescriptor, int flags, uint providerFlags, ref ATTACH_VIRTUAL_DISK_PARAMETERS parameters, IntPtr overlapped);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetVirtualDiskPhysicalPath(SafeFileHandle disk, ref int size, StringBuilder path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstVolumeW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern VolumeFind FindFirstVolume(StringBuilder name, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextVolumeW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindNextVolume(VolumeFind h, StringBuilder name, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindVolumeClose(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuffer, int inSize, [Out] byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);
}
