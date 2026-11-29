using System.IO;
using System.Diagnostics;
using Microsoft.Win32;
using PCPorter.Collectors;
using PCPorter.Collectors.Health;
using PCPorter.Collectors.Offline;
using PCPorter.Collectors.Signing;
using PCPorter.Collectors.Sources;
using PCPorter.Core;
using PCPorter.Core.Drives;
using PCPorter.Core.Security;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using Serilog;

namespace PCPorter.App.Move;

/// <summary>
/// Everything a move (backup and restore) uses that acts on this PC, composed in one place: the real tools for this PC
/// (<see cref="ForThisPc"/>), or the test mode's fakes (<see cref="MoveFixture"/>, debug builds only). The wizards and
/// the command line (task 6.4) get their tools only from here, through <see cref="BackupSession"/> and
/// <see cref="RestoreSession"/>.
/// </summary>
public sealed class MoveTools
{
    /// <summary>The test mode (fakes and temporary folders); shown in the window title.</summary>
    public bool IsTestMode { get; init; }
    /// <summary>PCPorter runs as administrator (or the test mode, which needs no rights).</summary>
    public required bool CanBackUpThisPc { get; init; }

    // ---- the backup side ----
    /// <summary>This PC as the items read it (registry, users) for a live backup.</summary>
    public required Func<ISystemSource> LiveSystem { get; init; }
    public required ISnapshotProvider Snapshots { get; init; }
    public required IVolumeProbe Volumes { get; init; }
    public required IDiskImageMounter Images { get; init; }
    /// <summary>The old drives connected to this PC (slow: call off the UI thread).</summary>
    public required Func<List<DriveChoice>> FindOldDrives { get; init; }
    /// <summary>Test hook of <see cref="OfflineSource"/> (a fixture folder on the system drive); null on a real PC.</summary>
    public string? RunningWindowsDrive { get; init; }
    /// <summary>The items of a backup, with their tools.</summary>
    public required Func<IReadOnlyList<IBackupItem>> BackupItems { get; init; }
    /// <summary>A new signature checker (disposed by the caller).</summary>
    public required Func<ISignatureChecker> Signatures { get; init; }
    public required Func<PowerStatus> Power { get; init; }
    /// <summary>This PC's disks with their health (a live backup's pre-flight); null when they cannot be read.</summary>
    public required Func<IReadOnlyList<PhysicalDiskInfo>?> SourceDisks { get; init; }
    /// <summary>This PC's Windows drive ("C:\"): a live backup must go elsewhere.</summary>
    public required string LiveSystemDrive { get; init; }
    /// <summary>The private work folder of a case (exports land there first, never in %TEMP%).</summary>
    public required Func<string, string> WorkFolderFor { get; init; }
    public required string ComputerName { get; init; }

    // ---- the restore side ----
    /// <summary>The account the restore is for (the signed-in user) and whether PCPorter runs as it.</summary>
    public required string SignedInSid { get; init; }
    public required string SignedInName { get; init; }
    public required bool CallerIsUser { get; init; }
    /// <summary>The new PC for the signed-in user (registry under HKEY_USERS\SID, files, caller operations).</summary>
    public required Func<ITargetSystem> OpenTarget { get; init; }
    public required Func<IReadOnlyList<NewPcAccount>> Accounts { get; init; }
    public required Func<IBackupReader, CancellationToken, PreScanResult> PreScan { get; init; }
    public required IRevocationChecker Revocation { get; init; }
    /// <summary>The restore halves of the items; <paramref name="guide"/> is the owner at the screen for the guided steps.</summary>
    public required Func<IGuidedSteps, IReadOnlyList<IRestoreItem>> RestoreItems { get; init; }
    public required Func<RestorePaths> Paths { get; init; }
    public required Func<IRestorePoints?> RestorePoints { get; init; }
    public required ITaskScheduler Tasks { get; init; }
    /// <summary>PCPorter's own EXE (the sign-in task copies it); null: no sign-in task.</summary>
    public string? SignInExe { get; init; }
    public IAdminOwnership Ownership { get; init; } = AdminOwnership.Instance;
    public Func<IDisposable> WriterPrivilege { get; init; } = RestorePrivilege.EnableOnThisThread;
    public required Func<IWifiProfiles> Wifi { get; init; }
    public required Func<IInstalledApps?> InstalledApps { get; init; }
    public required Func<PasswordImports?> Imports { get; init; }
    /// <summary>Whether an account of this PC is an administrator (only then can the sign-in task reopen PCPorter).</summary>
    public required Func<string, bool> IsAdministrator { get; init; }
    /// <summary>A new, empty folder for a direct restore's staging (payloads read from the old drive).</summary>
    public required Func<string> NewStagingFolder { get; init; }
    /// <summary>Where copies of a restore run's pages go, readable by the signed-in user (the run folder is admin-only).</summary>
    public required Func<string> ReadablePagesRoot { get; init; }
    public ICloudSpace Cloud { get; init; } = UnknownCloudSpace.Instance;
    /// <summary>The wizards' page memory (a half-done run reopens after a restart): %LocalAppData%, or the test mode's folder.</summary>
    public string MemoryFile { get; init; } = WizardMemory.DefaultFile;
    public WizardMemory Memory => new(MemoryFile);

    /// <summary>The item previews of the review: the restore items and the checklist (preview only).</summary>
    public static IReadOnlyList<IRestorePreview> Previews(IReadOnlyList<IRestoreItem> items) =>
        [.. items, new ChecklistItem()];

    static MoveTools? _current;

    /// <summary>The tools of this app run: the test mode when it was asked for (debug builds only), else this PC's.</summary>
    public static MoveTools Current => _current ??= MoveFixture.FromEnvironment() ?? ForThisPc();

    /// <summary>The real tools of this PC. Nothing is started or read until a wizard asks.</summary>
    public static MoveTools ForThisPc()
    {
        var accounts = InteractiveUser.Current;
        var signedIn = accounts.SignedIn;
        string? exe = Environment.ProcessPath;
        if (exe is not null && !string.Equals(Path.GetFileName(exe), SignInTask.ExeName, StringComparison.OrdinalIgnoreCase)) exe = null;   // dotnet.exe running a debug build
        var signatures = () => (ISignatureChecker)new AuthenticodeChecker();
        WingetInstaller Winget()
        {
            var locator = new AppInstallerLocator(new AuthenticodeChecker(), AdminOwnership.Instance);
            return new WingetInstaller(new WingetProcess(locator), new WindowsRebootFlags(), log: line => Log.Information("winget: {Line}", line));
        }
        string Work(string name) => Path.Combine(Core.Security.AppFolders.For("work"), name);
        return new MoveTools
        {
            CanBackUpThisPc = AppInfo.IsElevated,
            LiveSystem = () => new LiveSource(),
            Snapshots = new VssSnapshotProvider(),
            Volumes = WindowsVolumeProbe.Instance,
            Images = VirtDiskMounter.Instance,
            FindOldDrives = OldDrives.Find,
            BackupItems = () =>
            [
                new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(),
                new SettingsItem(tools: new SettingsTools(new AuthenticodeChecker(), new PowerShellStartLayoutExporter())),
                new BrowsersItem(), new SecretsItem(new ProcessRunner(), new CurrentUserCertificateExporter(), null),
                new ChecklistItem(new ProcessRunner()), new DesktopPhotoItem(new ScreenCapturer()),
            ],
            Signatures = signatures,
            Power = PowerStatus.Read,
            SourceDisks = () =>
            {
                var warnings = new List<string>();
                try { return WmiProfile.Apply(new PcProfile(), new WmiClient(), warnings).PhysicalDisks; }
                catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    Log.Warning(e, "the disks' health could not be read for the backup check");
                    return null;
                }
            },
            LiveSystemDrive = SaveDrives.SystemRoot,
            WorkFolderFor = Core.Case.CaseFolder.WorkFolderFor,
            ComputerName = Environment.MachineName,

            SignedInSid = signedIn.Sid.Value,
            SignedInName = signedIn.ShortName,
            CallerIsUser = !accounts.Differ,
            OpenTarget = () =>
            {
                var runner = new CallerOperationRunner(Winget());
                return RealTargetSystem.ForSignedInUser(signedIn.Sid.Value, !accounts.Differ, runner.Run);
            },
            Accounts = () =>
            {
                using var software = LiveRegKey.Open(RegistryHive.LocalMachine, "SOFTWARE");
                return UserPairing.Accounts(software, Environment.GetEnvironmentVariable("SystemDrive") ?? "C:");
            },
            PreScan = (reader, ct) =>
            {
                using var checker = new AuthenticodeChecker();
                ct.ThrowIfCancellationRequested();
                return DefenderPreScan.Scan(reader.ScanRoot, new DefenderTools(new WmiClient(), new ExternalRunner(), checker, AdminOwnership.Instance));
            },
            Revocation = new OnlineRevocationChecker(),
            RestoreItems = guide =>
            [
                new FilesItem(), new AppsItem(winget: Winget()), new AppDataItem(new WindowsAppProcesses(Process.GetCurrentProcess().SessionId)),
                new SettingsItem(restoreTools: new SettingsRestoreTools(new WindowsTaskScheduler(), new WindowsPowerPlans())),
                new SecretsItem(wifi: new NetshWifiProfiles(Work("wifi"))), new AppShortcutsItem(),
                new BrowsersItem { Guide = guide, Imports = PasswordImports.ForThisUser() }, new DesktopPhotoItem(),
            ],
            Paths = RestorePaths.ForThisPc,
            RestorePoints = () => new WindowsRestorePoints(),
            Tasks = new LazyTaskScheduler(),
            SignInExe = exe,
            Wifi = () => new NetshWifiProfiles(Work("wifi")),
            InstalledApps = () => new UninstallKeyApps(signedIn.Sid.Value),
            Imports = PasswordImports.ForThisUser,
            IsAdministrator = sid => MoveRules.PairedIsAdmin(AppInfo.IsElevated, accounts.Differ, sid, signedIn.Sid.Value, LocalAdmins.Sids),
            NewStagingFolder = () => Path.Combine(Core.Security.AppFolders.For("work"), "direct-" + Guid.NewGuid().ToString("N")[..12]),
            ReadablePagesRoot = () => Path.Combine(signedIn.ProfilePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Local", "PCPorter", "restore-reports"),
        };
    }

    /// <summary>The Task Scheduler is a COM server: connected the first time a task is made or removed, not at start-up.</summary>
    sealed class LazyTaskScheduler : ITaskScheduler
    {
        WindowsTaskScheduler? _real;
        WindowsTaskScheduler Real => _real ??= new WindowsTaskScheduler();
        public bool Exists(string name) => Real.Exists(name);
        public void Register(string name, string xml, string userSid) => Real.Register(name, xml, userSid);
        public void Delete(string name) => Real.Delete(name);
    }
}
