using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using PCPorter.Core.IO;

namespace PCPorter.Core.Drives;

/// <summary>Finds and ranks the drives results can be saved to (shared by the app's pages and the CLI).</summary>
public static class SaveDrives
{
    /// <summary>A local folder outside any synced location: shown at once, until the backup drive is found.</summary>
    public const string DefaultSaveFolder = @"C:\PCPorterCases";

    /// <summary>Shown while the save folder is on the drive Windows runs from.</summary>
    public const string SystemDriveWarning = "Results saved on this PC are lost when it is reset: save to your backup drive.";

    /// <summary>The root of the drive Windows runs from, for example C:\.</summary>
    public static string SystemRoot => Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    /// <summary>Below this a drive cannot hold even a health check's results (a gallery needs far more).</summary>
    const long MinUsefulFreeBytes = 200L * 1024 * 1024;

    /// <summary>
    /// The drives worth saving to, best first: never the drive Windows runs from (it is about to be reset) nor a drive
    /// that holds another Windows (the old PC's drive, the one being checked). USB disks first (backup hard drives and
    /// SSDs say "Fixed", like the PC's own disk, so the bus is what tells them apart), then other removable drives (SD
    /// cards), then the rest; the most free space first within each, so a backup disk comes before a small stick. A full
    /// drive comes last.
    /// </summary>
    public static List<SaveDrive> Rank(IEnumerable<SaveDrive> drives, string systemRoot) =>
        drives.Where(d => !string.Equals(d.Root, systemRoot, StringComparison.OrdinalIgnoreCase) && !d.HoldsWindows)
              .OrderBy(d => d.FreeBytes < MinUsefulFreeBytes)          // a full drive is still listed, never suggested first
              .ThenByDescending(d => d.Usb ? 2 : d.Removable ? 1 : 0).ThenByDescending(d => d.FreeBytes)
              .ToList();

    /// <summary>
    /// True when <paramref name="folder"/> is on <paramref name="systemRoot"/>, also through a subst letter
    /// (<paramref name="dosDevice"/> answers what a letter maps to; an unusable path is not on it).
    /// </summary>
    public static bool IsOnSystemDrive(string? folder, string systemRoot, Func<string, string?>? dosDevice = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder.Trim())) return false;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder.Trim()));
            for (int hop = 0; root is { Length: 3 } && hop < 8; hop++)
            {
                if (string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase)) return true;
                var target = dosDevice?.Invoke(root[..2]);
                if (target is null || !target.StartsWith(@"\??\", StringComparison.Ordinal) || target.Length < 6) return false;
                root = Path.GetPathRoot(target[4..]);         // subst S: C:\Some\Folder -> C:\
            }
            return false;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    static bool IsSubst(string root) => FileIdentity.DosDeviceTarget(root[..2])?.StartsWith(@"\??\", StringComparison.Ordinal) == true;

    /// <summary>
    /// Every ready fixed or removable drive, ranked by <see cref="Rank"/>. Slow for a sleeping USB disk (IsReady
    /// waits for it) and asks WMI which disks are on USB: call off the UI thread.
    /// </summary>
    public static List<SaveDrive> Find()
    {
        var usb = UsbDriveLetters();
        var all = new List<SaveDrive>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        foreach (var d in drives)
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable) || !d.IsReady) continue;
                var root = d.RootDirectory.FullName;
                if (IsSubst(root)) continue;                  // a subst letter is a folder of another drive, not a drive
                all.Add(new SaveDrive(root, d.VolumeLabel, d.AvailableFreeSpace, usb.Contains(char.ToUpperInvariant(root[0])),
                    d.DriveType == DriveType.Removable, Directory.Exists(Path.Combine(root, "Windows", "System32"))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return Rank(all, SystemRoot);
    }

    /// <summary>Drive letters on USB disks (Storage WMI: MSFT_Disk.BusType 7 = USB, MSFT_Partition for the letters). Empty when WMI can't say.</summary>
    static HashSet<char> UsbDriveLetters()
    {
        var letters = new HashSet<char>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            var options = new System.Management.EnumerationOptions {Timeout = TimeSpan.FromSeconds(10) };
            var disks = new HashSet<uint>();
            using (var q = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Number FROM MSFT_Disk WHERE BusType = 7"), options))
            using (var found = q.Get())
                foreach (var disk in found)
                    using (disk) disks.Add(Convert.ToUInt32(disk["Number"], CultureInfo.InvariantCulture));
            if (disks.Count == 0) return letters;
            using (var q = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DiskNumber, DriveLetter FROM MSFT_Partition"), options))
            using (var found = q.Get())
                foreach (var part in found)
                    using (part)
                    {
                        if (part["DriveLetter"] is not { } value || !disks.Contains(Convert.ToUInt32(part["DiskNumber"], CultureInfo.InvariantCulture))) continue;
                        var letter = char.ToUpperInvariant(Convert.ToChar(value, CultureInfo.InvariantCulture));
                        if (char.IsAsciiLetter(letter)) letters.Add(letter);
                    }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException or FormatException or OverflowException) { }
        return letters;
    }
}

/// <summary>A drive the results could be saved to, as listed under the save folder.</summary>
public sealed record SaveDrive(string Root, string? Label, long FreeBytes, bool Usb, bool Removable, bool HoldsWindows)
{
    public override string ToString()
    {
        var kind = Usb ? "USB drive" : Removable ? "removable drive" : "drive";
        var name = string.IsNullOrWhiteSpace(Label) ? Root : $"{Root} {Label}";
        return $"{name} ({kind}, {Size(FreeBytes)} free)";
    }

    /// <summary>
    /// A size the way File Explorer shows it: 812 GB, 4.5 GB, 700 MB, 12 KB, 300 bytes. Below a megabyte it says KB
    /// (rounded up, as Explorer does), so a few small files never show as "0 MB".
    /// </summary>
    public static string Size(long bytes)
    {
        const double Kb = 1024d, Mb = Kb * 1024, Gb = Mb * 1024;
        if (bytes >= 1024 * Gb) return (bytes / (1024 * Gb)).ToString(bytes >= 10 * 1024 * Gb ? "0" : "0.#", CultureInfo.InvariantCulture) + " TB";
        if (bytes >= Gb) return (bytes / Gb).ToString(bytes >= 10 * Gb ? "0" : "0.#", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= Mb) return ((long)(bytes / Mb)).ToString(CultureInfo.InvariantCulture) + " MB";
        if (bytes >= Kb) return ((long)Math.Ceiling(bytes / Kb)).ToString(CultureInfo.InvariantCulture) + " KB";
        return bytes <= 0 ? "0 bytes" : bytes == 1 ? "1 byte" : bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
    }
}
