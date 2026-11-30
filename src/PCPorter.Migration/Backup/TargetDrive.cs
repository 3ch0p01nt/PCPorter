using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PCPorter.Core.Drives;

namespace PCPorter.Migration.Backup;

/// <summary>What the backup needs to know about the drive it writes to. <see cref="Dirty"/> is null when Windows would not say.</summary>
public sealed record VolumeFacts(string Root, string FileSystem, long ClusterBytes, long FreeBytes, long TotalBytes, uint Serial, bool? Dirty);

public interface IVolumeProbe
{
    /// <summary>Facts about the volume holding <paramref name="path"/>, or null when it cannot be read (unplugged, no such drive).</summary>
    VolumeFacts? Read(string path);
}

/// <summary>How a backup is written on one file system (plan 2026-11-28 section 5.2).</summary>
/// <param name="PrivateAcl">The backup folder gets the owner-only ACL (else: the "anyone with the drive" note).</param>
/// <param name="KeepsSparse">Sparse files stay sparse (else they are written at full size, and the estimate counts that).</param>
/// <param name="HasJournal">The file system repairs itself after an unplug (else: dirty bit and re-verify the last rows).</param>
public sealed record TargetFormat(string FileSystem, bool Allowed, string? Refusal, bool PrivateAcl, bool KeepsSparse, bool HasJournal, IReadOnlyList<string> Notes);

/// <param name="RequiredBytes">The estimate plus the 5% margin.</param>
/// <param name="ReverifyRows">How many of the last committed rows to hash again before continuing (a dirty exFAT drive).</param>
public sealed record TargetVerdict(bool Allowed, string? Refusal, IReadOnlyList<string> Warnings, TargetFormat Format, long RequiredBytes, int ReverifyRows);

/// <summary>The backup drive policy: which formats are used and how, the cluster-aware space estimate and the free-space rule.</summary>
public static class TargetDrive
{
    public const long RecheckEveryBytes = 1L << 30;
    public const int ReverifyRowsAfterUnplug = 200;

    const string UseNtfsOrExfat = "Use a drive formatted as NTFS or exFAT (formatting erases the drive).";
    const string NotRemovedSafely = "Windows marked this drive as not removed safely. PCPorter checks the files it copied last again. " +
                                    "To repair the drive: File Explorer > right-click the drive > Properties > Tools > Check.";

    public static TargetFormat FormatOf(string? fileSystem)
    {
        switch (fileSystem?.ToUpperInvariant())
        {
            case "NTFS":
            case "REFS":
                return new(fileSystem!, true, null, PrivateAcl: true, KeepsSparse: true, HasJournal: true, []);
            case "EXFAT":
                return new(fileSystem!, true, null, PrivateAcl: false, KeepsSparse: false, HasJournal: false,
                [
                    "This drive uses exFAT, which cannot restrict who can read files: anyone with the drive can open the backup, " +
                    "including its secrets folder. Consider BitLocker To Go.",
                    "Files that take less space on this PC than their size (sparse files) are written at full size on exFAT.",
                ]);
            case "FAT32":
            case "FAT":
            case "FAT16":
            case "FAT12":
                return Refused(fileSystem!, $"This drive uses {fileSystem}, which cannot hold files over 4 GB or more than about " +
                    $"21,800 long names in one folder. {UseNtfsOrExfat}");
            case null or "":
                return Refused("unknown", $"PCPorter could not tell how this drive is formatted. {UseNtfsOrExfat}");
            default:
                return Refused(fileSystem, $"PCPorter cannot back up to a {fileSystem} drive. {UseNtfsOrExfat}");
        }

        static TargetFormat Refused(string fs, string why) => new(fs, false, why, false, false, false, []);
    }

    /// <summary>Bytes a file of <paramref name="size"/> takes: whole clusters (an empty file takes none).</summary>
    public static long OnDisk(long size, long clusterBytes) =>
        size <= 0 ? 0 : clusterBytes <= 1 ? size : (size + clusterBytes - 1) / clusterBytes * clusterBytes;

    /// <summary>
    /// Room for what PCPorter writes besides the copies: backup.db and its journal, the reports and checklists, the app
    /// and settings lists, sidecars. Not in the files' estimate; a few MB for most backups, so 32 MB covers it.
    /// </summary>
    public const long OwnFilesBytes = 32L << 20;

    /// <summary>The estimate plus 5% to spare (rounded up), plus <see cref="OwnFilesBytes"/>.</summary>
    public static long Required(long estimateBytes) => estimateBytes + (estimateBytes + 19) / 20 + OwnFilesBytes;

    /// <summary>Null when <paramref name="freeBytes"/> is more than <see cref="Required"/>; otherwise the plain reason.</summary>
    public static string? SpaceRefusal(string root, long freeBytes, long estimateBytes)
    {
        long required = Required(estimateBytes);
        return freeBytes > required ? null
            : $"The backup needs about {SaveDrive.Size(required)} (with 5% to spare and room for PCPorter's own files), but drive {root.TrimEnd('\\')} has " +
              $"{SaveDrive.Size(freeBytes)} free. Free up space on it or pick a bigger drive.";
    }

    public static TargetVerdict Evaluate(VolumeFacts facts, long estimateBytes)
    {
        var format = FormatOf(facts.FileSystem);
        long required = Required(estimateBytes);
        if (!format.Allowed) return new(false, format.Refusal, [], format, required, 0);
        var warnings = new List<string>(format.Notes);
        if (facts.Dirty == true) warnings.Add(NotRemovedSafely);
        var refusal = SpaceRefusal(facts.Root, facts.FreeBytes, estimateBytes);
        int reverify = facts.Dirty == true && !format.HasJournal ? ReverifyRowsAfterUnplug : 0;
        return new(refusal is null, refusal, warnings, format, required, reverify);
    }

    /// <summary>Reads the drive holding <paramref name="path"/> and evaluates it.</summary>
    public static TargetVerdict Check(IVolumeProbe probe, string path, long estimateBytes)
    {
        if (probe.Read(path) is { } facts) return Evaluate(facts, estimateBytes);
        var root = SafeRoot(path) ?? path;
        var format = FormatOf(null);
        return new(false, $"PCPorter could not read drive {root.TrimEnd('\\')}. Check that it is plugged in and try again.", [], format, Required(estimateBytes), 0);
    }

    internal static string? SafeRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) full = full[4..];
            var root = Path.GetPathRoot(full);
            return root is { Length: 3 } && root[1] == ':' ? root : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}

/// <summary>The cluster-aware size of the backup on one target (plan 5.2: 128 KB clusters make small files expensive).</summary>
public sealed class SpaceEstimate(TargetFormat format, long clusterBytes)
{
    public long Bytes { get; private set; }
    public int Files { get; private set; }

    /// <param name="sparseAllocated">For a sparse source file: the bytes it really takes on the old PC.</param>
    public void Add(long size, long? sparseAllocated = null)
    {
        Bytes += TargetDrive.OnDisk(format.KeepsSparse && sparseAllocated is { } a ? Math.Min(a, size) : size, clusterBytes);
        Files++;
    }
}

/// <summary>Re-reads the free space after every <see cref="TargetDrive.RecheckEveryBytes"/> written (other programs fill drives too).</summary>
public sealed class FreeSpaceWatch(IVolumeProbe probe, string root, long estimateBytes)
{
    long _written, _sinceCheck;

    /// <summary>Counts written bytes; null to go on, or the reason to pause (the drive is too full or gone).</summary>
    public string? Written(long bytes)
    {
        _written += bytes;
        _sinceCheck += bytes;
        if (_sinceCheck < TargetDrive.RecheckEveryBytes) return null;
        _sinceCheck = 0;
        if (probe.Read(root) is not { } facts) return $"Drive {root.TrimEnd('\\')} cannot be read any more. Plug it back in.";
        return TargetDrive.SpaceRefusal(facts.Root, facts.FreeBytes, Math.Max(0, estimateBytes - _written));
    }
}

/// <summary>Reads volume facts from Windows (GetVolumeInformation, GetDiskFreeSpace(Ex), FSCTL_IS_VOLUME_DIRTY). Read-only.</summary>
public sealed class WindowsVolumeProbe : IVolumeProbe
{
    public static readonly WindowsVolumeProbe Instance = new();

    public VolumeFacts? Read(string path)
    {
        if (TargetDrive.SafeRoot(path) is not { } root) return null;
        var fs = new char[261];
        if (!GetVolumeInformation(root, null, 0, out uint serial, out _, out _, fs, fs.Length)) return null;
        if (!GetDiskFreeSpace(root, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _)) return null;
        if (!GetDiskFreeSpaceEx(root, out ulong freeToCaller, out ulong total, out _)) return null;
        int end = Array.IndexOf(fs, '\0');
        return new VolumeFacts(root, new string(fs, 0, end < 0 ? fs.Length : end), (long)sectorsPerCluster * bytesPerSector,
            (long)freeToCaller, (long)total, serial, IsDirty(root));
    }

    /// <summary>The volume's dirty bit (set when it was not removed safely), or null when Windows refuses to say (not elevated).</summary>
    static bool? IsDirty(string root)
    {
        // No access rights needed for this control code (FILE_ANY_ACCESS); nothing is read from or written to the volume.
        using SafeFileHandle h = CreateFile(@"\\.\" + root[..2], 0x80 /* FILE_READ_ATTRIBUTES */, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) return null;
        return DeviceIoControl(h, FsctlIsVolumeDirty, IntPtr.Zero, 0, out uint flags, 4, out _, IntPtr.Zero) ? (flags & 1) != 0 : null;
    }

    const uint FsctlIsVolumeDirty = 0x00090078;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeInformationW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeInformation(string root, [Out] char[]? name, int nameSize, out uint serial, out uint maxComponent, out uint flags,
        [Out] char[] fs, int fsSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string root, out ulong freeToCaller, out ulong total, out ulong totalFree);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuffer, uint inSize, out uint outBuffer, uint outSize, out uint returned, IntPtr overlapped);
}
