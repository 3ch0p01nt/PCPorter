using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Offline;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Case;
using PCPorter.Core.Drives;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;

namespace PCPorter.App.Move;

/// <summary>
/// The move's test mode, for the GUI check (scripts/regress/gui-check.ps1 -Only Move): every tool that would act on this
/// PC is a fake, and everything lives under one folder in %TEMP%: the fake old drive (oldpc\, exported by the
/// Migration tests), the new PC as a redirected target (newpc\: files and private registry hives, never this PC's),
/// and PCPorter's own folders (pcporter\). Backing up this PC, disk images, Defender, winget, netsh, the Task
/// Scheduler and restore points are never used. Only in debug builds, and only when PCPORTER_MOVE_FIXTURE names an
/// existing folder in %TEMP% outside any cloud folder; a release build never has it.
/// </summary>
public static class MoveFixture
{
    public const string Variable = "PCPORTER_MOVE_FIXTURE";
    public const string Sid = "S-1-5-21-9999-8888-7777-1001";
    public const string UserName = "dennis";
    public const string OldDriveFolder = "oldpc";

    /// <summary>The test mode was asked for (a debug build with the variable set); <see cref="FromEnvironment"/> still checks the folder.</summary>
    public static bool Requested =>
#if DEBUG
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable));
#else
        false;
#endif

    /// <summary>The test mode's tools when it was asked for (debug build, the variable set and safe); otherwise null.</summary>
    public static MoveTools? FromEnvironment()
    {
#if DEBUG
        var root = Environment.GetEnvironmentVariable(Variable);
        return string.IsNullOrWhiteSpace(root) ? null : Tools(root);
#else
        return null;
#endif
    }

    /// <summary>Why <paramref name="root"/> cannot hold the test mode; null when it can.</summary>
    public static string? Refusal(string root, string tempRoot)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return $"{root} is not a folder path."; }
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempRoot));
        if (!full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return $"The test mode only runs in a folder inside {temp}.";
        if (!Directory.Exists(full)) return $"{full} does not exist.";
        var check = CaseLocation.Check(full);
        return check.IsAllowed ? null : check.Reason;
    }

    /// <exception cref="InvalidOperationException">The folder is not a safe place for the test mode.</exception>
    public static MoveTools Tools(string root)
    {
        if (Refusal(root, Path.GetTempPath()) is { } why) throw new InvalidOperationException("PCPorter's test mode was refused: " + why);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var own = Path.Combine(root, "pcporter");
        var newPc = Path.Combine(root, "newpc");
        var oldDrive = Path.Combine(root, OldDriveFolder) + "\\";
        Directory.CreateDirectory(Path.Combine(newPc, "files", "C", "Users", UserName));
        Directory.CreateDirectory(own);
        var fakes = new Fakes(Path.Combine(own, "winget-failed-once"));
        string Work(string name) => Directory.CreateDirectory(Path.Combine(own, "work", name)).FullName;

        return new MoveTools
        {
            IsTestMode = true,
            CanBackUpThisPc = false,                          // never this PC: the test mode backs up the fake old drive only
            LiveSystem = () => throw new InvalidOperationException("The test mode never backs up this PC."),
            Snapshots = new NoSnapshots(),
            Volumes = WindowsVolumeProbe.Instance,
            Images = new NoImages(),
            FindOldDrives = () => Directory.Exists(oldDrive) ? [new DriveChoice(oldDrive, "Test old PC (fake drive)", true)] : [],
            RunningWindowsDrive = @"Z:\",
            BackupItems = () =>
            [
                new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(), new SettingsItem(), new BrowsersItem(),
                new SecretsItem(), new ChecklistItem(), new DesktopPhotoItem(),
            ],
            Signatures = () => new NoSignatureChecker(),
            Power = () => new PowerStatus(false, null, null),
            SourceDisks = () => null,
            LiveSystemDrive = SaveDrives.SystemRoot,
            WorkFolderFor = c => Path.Combine(own, "work", Path.GetFileName(Path.TrimEndingDirectorySeparator(c))),
            ComputerName = "TESTPC",

            SignedInSid = Sid,
            SignedInName = UserName,
            CallerIsUser = true,
            OpenTarget = () => RealTargetSystem.Redirected(newPc, Sid),
            Accounts = () => [new NewPcAccount(Sid, UserName, @"C:\Users\" + UserName)],
            PreScan = (_, _) => new PreScanResult(PreScanState.Clean, [], "Test mode: Microsoft Defender was not run, nothing was scanned."),
            Revocation = new NoRevocation(),
            RestoreItems = guide =>
            [
                new FilesItem(), new AppsItem(winget: new WingetInstaller(fakes.Winget, new NoRebootFlags())), new AppDataItem(fakes),
                new SettingsItem(restoreTools: new SettingsRestoreTools(fakes.Tasks, fakes)), new SecretsItem(wifi: fakes.Wifi), new AppShortcutsItem(),
                new BrowsersItem { Guide = guide, Imports = new PasswordImports(Path.Combine(own, "import")) }, new DesktopPhotoItem(),
            ],
            Paths = () => RestorePaths.Under(own),
            RestorePoints = () => fakes,
            Tasks = fakes.Tasks,
            SignInExe = null,
            WriterPrivilege = () => new Nothing(),
            Wifi = () => fakes.Wifi,
            InstalledApps = () => fakes,
            Imports = () => new PasswordImports(Path.Combine(own, "import")),
            IsAdministrator = _ => false,
            NewStagingFolder = () => Path.Combine(Work("staging"), Guid.NewGuid().ToString("N")[..12]),
            ReadablePagesRoot = () => Path.Combine(own, "pages"),
            MemoryFile = Path.Combine(own, "move-wizard.json"),
        };
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }

    sealed class NoSnapshots : ISnapshotProvider
    {
        public ISnapshot Create(string volumeRoot) => throw new InvalidOperationException("The test mode makes no shadow copies.");
    }

    sealed class NoImages : IDiskImageMounter
    {
        public IMountedImage MountReadOnly(string imagePath) => throw new IOException("The test mode does not open disk images.");
    }

    sealed class NoRevocation : IRevocationChecker
    {
        public RevocationResult Check(string path) => new(false, "The test mode does not check signatures online.");
    }

    sealed class NoRebootFlags : IRebootFlags
    {
        public IReadOnlySet<string> Pending() => new HashSet<string>();
    }

    /// <summary>The fake Windows of the test mode: it only remembers what it was asked.</summary>
    sealed class Fakes(string wingetMarker) : IAppProcesses, IPowerPlans, IRestorePoints, IInstalledApps
    {
        readonly Lock _gate = new();
        string? _power = "381b4222-f694-41f0-9685-ff5bb260df2e";
        long _sequence = 10;

        public FakeWinget Winget { get; } = new(wingetMarker);
        public FakeTasks Tasks { get; } = new();
        public FakeWifi Wifi { get; } = new();

        public IReadOnlyList<string> Close(IReadOnlyList<string> processNames, TimeSpan wait) => [];

        public string? Active() { lock (_gate) return _power; }
        public void SetActive(string planId) { lock (_gate) _power = planId; }

        public bool ProtectionOn() => true;
        public void TurnOnProtection() { }
        public long? LatestSequence() { lock (_gate) return _sequence; }
        public void Create(string description) { lock (_gate) _sequence++; }

        public bool? IsInstalled(AppEntry app) => app.Winget?.Id is { } id ? Winget.Installed(id) : null;
    }

    sealed class FakeTasks : ITaskScheduler
    {
        readonly Dictionary<string, string> _tasks = new(StringComparer.Ordinal);
        public bool Exists(string name) { lock (_tasks) return _tasks.ContainsKey(name); }
        public void Register(string name, string xml, string userSid) { lock (_tasks) _tasks[name] = xml; }
        public void Delete(string name) { lock (_tasks) _tasks.Remove(name); }
    }

    sealed class FakeWifi : IWifiProfiles
    {
        readonly Dictionary<string, byte[]> _wifi = new(StringComparer.OrdinalIgnoreCase);
        public bool Exists(string name) { lock (_wifi) return _wifi.ContainsKey(name); }
        public void Delete(string name) { lock (_wifi) _wifi.Remove(name); }
        public void Add(byte[] profileXml)
        {
            var name = Regex.Match(Encoding.UTF8.GetString(profileXml), "<name>([^<]+)</name>").Groups[1].Value;
            lock (_wifi) _wifi[name] = profileXml;
        }
    }

    /// <summary>
    /// winget that installs nothing: it says yes to every install and knows the options PCPorter passes. The very first
    /// install of the test-mode folder fails (a marker file remembers it, so a restart of PCPorter does not fail again).
    /// </summary>
    sealed class FakeWinget(string failedOnceMarker) : IWingetProcess
    {
        readonly HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase);

        public bool Installed(string id) { lock (_installed) return _installed.Contains(id); }

        public ProcessResult Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (args is ["--version"]) return new ProcessResult(0, "v1.9.25200", false);
            if (args is ["install", "--help"]) return new ProcessResult(0, "--id --exact --source --scope --no-upgrade --silent --disable-interactivity", false);
            // The first install "fails" (no network), so Retry failed and "Did we miss anything?" have something to show.
            if (args is ["install", "--id", var id, ..])
            {
                lock (_installed)
                {
                    if (!File.Exists(failedOnceMarker))
                    {
                        File.WriteAllText(failedOnceMarker, id);
                        return new ProcessResult(unchecked((int)0x8A150107), "", false);
                    }
                    _installed.Add(id);
                }
            }
            return new ProcessResult(0, "", false);
        }
    }
}
