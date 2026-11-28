using System.Runtime.InteropServices;
using PCPorter.Collectors.Health;
using PCPorter.Collectors.Offline;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;

namespace PCPorter.Migration.Backup;

public enum PreflightLevel { Refuse, Warn, Note }

public sealed record PreflightFinding(string Id, PreflightLevel Level, string Message);

/// <param name="ImportantFirst">The old disk looks unhealthy: copy Documents, Desktop and Pictures first (<see cref="BackupRunOptions.ImportantFirst"/>).</param>
public sealed record PreflightResult(IReadOnlyList<PreflightFinding> Findings, bool ImportantFirst, TargetVerdict? Target)
{
    public bool CanStart => Findings.All(f => f.Level != PreflightLevel.Refuse);
}

/// <summary>The PC's power state (GetSystemPowerStatus). Nulls: unknown; <see cref="HasBattery"/> false on a desktop.</summary>
public sealed record PowerStatus(bool HasBattery, bool? OnBattery, int? Percent)
{
    public static PowerStatus Read()
    {
        if (!GetSystemPowerStatus(out var s)) return new(false, null, null);
        bool hasBattery = s.BatteryFlag != 128 && s.BatteryFlag != 255;
        return new(hasBattery, s.ACLineStatus switch { 0 => true, 1 => false, _ => null }, s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}

/// <summary>A user's Documents, Desktop or Pictures kept in OneDrive (folder backup / known folder move).</summary>
public sealed record CloudFolder(string UserName, string Folder, string Path);

/// <summary>What the pre-flight looks at. The app fills it from the real PC; tests from fakes.</summary>
public sealed record PreflightInput
{
    public required string BackupFolder { get; init; }
    public required long EstimateBytes { get; init; }
    public required SourceKind Kind { get; init; }
    /// <summary>The old drive's root (old drive, image): the backup must not go there.</summary>
    public string? OldDriveRoot { get; init; }
    /// <summary>The running PC's Windows drive, e.g. C: (live backups must go elsewhere).</summary>
    public string? LiveSystemDrive { get; init; }
    public CaseLocationResult? Location { get; init; }
    public IVolumeProbe Probe { get; init; } = WindowsVolumeProbe.Instance;
    public IReadOnlyList<PhysicalDiskInfo>? SourceDisks { get; init; }
    public VolumeSafetyReport? OldDriveSafety { get; init; }
    public bool OldDriveLocked { get; init; }
    public PowerStatus? Power { get; init; }
    public IReadOnlyList<CloudFolder> CloudFolders { get; init; } = [];
    /// <summary>The owner chose "Back up anyway" for a drive that was not shut down cleanly (the old PC does not start).</summary>
    public bool AcceptUncleanOldDrive { get; init; }
}

/// <summary>
/// The checks before copying (plan 2026-11-28 section 5.3): refusals stop the run with the fix; warnings and notes are
/// shown and the run may go on.
/// </summary>
public static class Preflight
{
    public const int BatteryWarnBelow = 50;
    public const int WearWarnAt = 90;
    public const int TemperatureWarnAt = 70;
    public static readonly string[] ImportantFolders = ["Documents", "Desktop", "Pictures"];

    public static PreflightResult Check(PreflightInput input)
    {
        var findings = new List<PreflightFinding>();
        void Add(string id, PreflightLevel level, string message) => findings.Add(new(id, level, message));

        // The backup drive.
        if (input.Location is { IsAllowed: false } location) Add("target-location", PreflightLevel.Refuse, location.Reason ?? "This folder cannot hold a backup.");
        var target = TargetDrive.Check(input.Probe, input.BackupFolder, input.EstimateBytes);
        if (!target.Allowed) Add("target-drive", PreflightLevel.Refuse, target.Refusal!);
        foreach (var w in target.Warnings) Add("target-note", PreflightLevel.Warn, w);
        var targetRoot = TargetDrive.SafeRoot(input.BackupFolder);
        if (input.Kind == SourceKind.Live && input.LiveSystemDrive is { } system && targetRoot is not null && SameDrive(targetRoot, system))
            Add("target-system-drive", PreflightLevel.Refuse,
                $"The backup cannot go on this PC's own Windows drive ({system.TrimEnd('\\')}): if the PC fails, the backup is lost with it. Pick a USB drive.");
        if (input.OldDriveRoot is { } old && targetRoot is not null && SameDrive(targetRoot, old))
            Add("target-old-drive", PreflightLevel.Refuse, "The backup cannot go on the old drive itself: PCPorter never writes to it. Pick another drive.");

        // The old PC's disk.
        bool importantFirst = false;
        foreach (var d in input.SourceDisks ?? [])
        {
            var name = d.Name ?? d.DeviceId ?? "The disk";
            if (d.Health is { } h && !h.Equals("Healthy", StringComparison.OrdinalIgnoreCase) && !h.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            {
                importantFirst = true;
                Add("source-disk-health", PreflightLevel.Warn, $"{name} reports its health as \"{h}\". Copy the most important folders first: PCPorter backs up Documents, Desktop and Pictures before the rest.");
            }
            else if (d.WearPercent >= WearWarnAt)
            {
                importantFirst = true;
                Add("source-disk-wear", PreflightLevel.Warn, $"{name} has used {d.WearPercent}% of its rated life. PCPorter backs up Documents, Desktop and Pictures first.");
            }
            if (d.TemperatureC >= TemperatureWarnAt)
                Add("source-disk-temperature", PreflightLevel.Warn, $"{name} is at {d.TemperatureC} °C. Let the PC cool down and keep its vents free during the backup.");
        }

        // A drive from another PC.
        if (input.OldDriveLocked)
            Add("old-drive-locked", PreflightLevel.Refuse, "This drive is locked by BitLocker. Unlock it in File Explorer first (double-click it and enter the recovery key). " + BitLocker.WhereToFindTheKey);
        if (input.OldDriveSafety is { } safety && (safety.Hibernated == true || safety.Dirty == true))
        {
            var what = safety.Hibernated == true
                ? "Windows on this drive was put to sleep with Fast Startup or hibernation, so its last changes may not be on the drive."
                : "This drive was not shut down cleanly, so its last changes may be missing.";
            const string fix = " If the old PC still starts: start it, hold Shift while you click Shut down, then try again. If it does not start, choose \"Back up anyway\".";
            Add("old-drive-unclean", input.AcceptUncleanOldDrive ? PreflightLevel.Warn : PreflightLevel.Refuse, what + (input.AcceptUncleanOldDrive ? "" : fix));
        }

        // Power.
        if (input.Power is { HasBattery: true, OnBattery: not false, Percent: { } pct } && pct < BatteryWarnBelow)
            Add("battery", PreflightLevel.Warn, $"The battery is at {pct}%. Plug the PC in: a backup can take hours.");

        // OneDrive folder backup.
        foreach (var user in input.CloudFolders.GroupBy(c => c.UserName, StringComparer.OrdinalIgnoreCase))
            Add("cloud-folders", PreflightLevel.Note,
                $"{user.Key}'s {Join(user.Select(c => c.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList())} " +
                "are kept in OneDrive: they come back when you sign in to OneDrive on the new PC. Cloud-only files are never downloaded. " +
                "To also copy them to the backup drive, untick \"Cloud-synced folders\".");

        return new PreflightResult(findings, importantFirst, target);
    }

    static bool SameDrive(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    /// <summary>
    /// Documents, Desktop and Pictures that a user's User Shell Folders put inside OneDrive (folder backup), read from
    /// each user's settings hive (read-only).
    /// </summary>
    public static IReadOnlyList<CloudFolder> CloudFoldersOf(ISystemSource source)
    {
        var found = new List<CloudFolder>();
        foreach (var user in source.Users)
        {
            var shell = source.OpenHive(Hive.NtUser, user)?.Open(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (shell is null) continue;
            foreach (var (value, folder) in new[] { ("Personal", "Documents"), ("Desktop", "Desktop"), ("My Pictures", "Pictures") })
                if (shell.GetString(value) is { } path && path.Contains(@"\OneDrive", StringComparison.OrdinalIgnoreCase))
                    found.Add(new CloudFolder(user.UserName, folder, path));
        }
        return found;
    }
}
