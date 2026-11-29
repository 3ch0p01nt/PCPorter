using System.Text;
using PCPorter.Core.Case;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.Migration.Tests.Apps;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Gate 4 (plan 14, phase 4): the fixture drive backed up with every item, then every restore item's ticked actions
/// run into the fake new PC and into the redirected real target (real files, private hives), then undone: both are
/// as before, byte for byte. The tools that act on Windows itself (winget, Wi-Fi, tasks, the power plan, closing
/// apps, the owner at the screen) are fakes that record what they were asked. Since 4.6-4.9 the round trip also
/// covers the pins policies and the sign-out-first group (the run waits for the sign-in, keeps the sign-in task, and
/// the start after the sign-in takes the one-time policies back and removes the task), the guided browser imports
/// (the temporary password file is gone afterwards) and the secrets deletion step (no canary left in the backup, the
/// undo store, the temporary folder or the journal).
/// </summary>
public sealed class GateFourTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
    const string StartMenu = @"C:\Users\dennis\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\";
    static readonly IReadOnlyList<NewPcAccount> Accounts = [new(Me, "dennis", @"C:\Users\dennis")];

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-gate4");
    string Backup => Path.Combine(_dir.FullName, "backup");
    string ImportRoot => Path.Combine(_dir.FullName, "localappdata", "PCPorter", "import");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    internal static IReadOnlyList<IBackupItem> BackupItems() =>
    [
        new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(), new SettingsItem(), new BrowsersItem(),
        new SecretsItem(), new ChecklistItem(), new DesktopPhotoItem(),
    ];

    void BackUpTheFixture()
    {
        using var drive = OldPcDrive.Create();
        drive.AddBackupEdgeCases();
        drive.AddSettings();
        drive.AddSecrets();
        drive.AddAppData();
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = Backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(Backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, BackupItems(), o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
    }

    internal sealed class Tools(string importRoot)
    {
        public WingetTests.FakeWinget Winget { get; } = new(0);
        public Dictionary<string, byte[]> Wifi { get; } = [];
        public Dictionary<string, (string, string)> Tasks { get; } = [];
        public string Power { get; set; } = "381b4222-f694-41f0-9685-ff5bb260df2e";
        public List<IReadOnlyList<string>> Closed { get; } = [];
        public Owner Owner { get; } = new();

        public IReadOnlyList<IRestoreItem> Items() =>
        [
            new FilesItem(), new AppsItem(winget: new WingetInstaller(Winget, new WingetTests.FakeFlags())), new AppDataItem(new Closer(this)),
            new SettingsItem(restoreTools: new SettingsRestoreTools(new TaskList(this), new PowerPlan(this))), new SecretsItem(wifi: new WifiList(this)),
            new AppShortcutsItem(), new BrowsersItem { Guide = Owner, Imports = new PasswordImports(importRoot) }, new DesktopPhotoItem(),
        ];

        public ITaskScheduler Scheduler => new TaskList(this);

        sealed class Closer(Tools t) : IAppProcesses { public IReadOnlyList<string> Close(IReadOnlyList<string> names, TimeSpan wait) { t.Closed.Add(names); return []; } }
        sealed class TaskList(Tools t) : ITaskScheduler
        {
            public bool Exists(string name) => t.Tasks.ContainsKey(name);
            public void Register(string name, string xml, string userSid) => t.Tasks[name] = (xml, userSid);
            public void Delete(string name) => t.Tasks.Remove(name);
        }
        sealed class PowerPlan(Tools t) : IPowerPlans { public string? Active() => t.Power; public void SetActive(string planId) => t.Power = planId; }
        sealed class WifiList(Tools t) : IWifiProfiles
        {
            public bool Exists(string name) => t.Wifi.ContainsKey(name);
            public void Add(byte[] xml) => t.Wifi[System.Text.RegularExpressions.Regex.Match(Encoding.UTF8.GetString(xml), "<name>([^<]+)</name>").Groups[1].Value] = xml;
            public void Delete(string name) => t.Wifi.Remove(name);
        }
    }

    /// <summary>The owner at the screen: imports every guided step; notes whether a password file was there while it was open.</summary>
    internal sealed class Owner : IGuidedSteps
    {
        public List<GuidedStep> Steps { get; } = [];
        public int PasswordFilesSeen { get; private set; }
        public bool WaitUntilDone(GuidedStep step, CancellationToken ct)
        {
            Steps.Add(step);
            if (step.File is { } f && f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) && File.Exists(f)) PasswordFilesSeen++;
            return true;
        }
    }

    internal sealed class NoPrivilege : IDisposable { public void Dispose() { } }
    sealed class AdminOnly : IAdminOwnership { public bool IsAdminOnly(string path) => true; }

    /// <summary>A Windows 11 Pro new PC (the pins policies apply), with File Explorer in the Start menu and Chrome installed.</summary>
    internal static void PlantNewPc(ITargetSystem t, Action<string, string, TargetValue> machine)
    {
        machine(CurrentVersion, "EditionID", TargetValue.String("Professional"));
        machine(CurrentVersion, "CurrentBuildNumber", TargetValue.String("26200"));
        machine(CurrentVersion, "UBR", TargetValue.DWord(7000));
        machine(AppPaths, "", TargetValue.String(Chrome));
        t.WriteFile(Chrome, new MemoryStream([0x4D, 0x5A]));
        t.WriteFile(StartMenu + "File Explorer.lnk", new MemoryStream([1]));
    }

    static readonly byte[][] Canaries = [Encoding.UTF8.GetBytes(OldPcDrive.Canary), Encoding.Unicode.GetBytes(OldPcDrive.Canary)];

    static IReadOnlyList<string> WithCanary(string root) => !Directory.Exists(root) ? []
        : Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => { var b = File.ReadAllBytes(f); return Canaries.Any(c => b.AsSpan().IndexOf(c) >= 0); }).ToList();

    /// <summary>Restores every item's ticked actions, checks what only fails on purpose, and undoes the run.</summary>
    void RoundTrip(ITargetSystem target, Func<IReadOnlyList<string>> snapshot, Action<string, string, TargetValue> machine)
    {
        BackUpTheFixture();
        PlantNewPc(target, machine);
        var before = snapshot();
        var tools = new Tools(ImportRoot);
        using var reader = new FolderBackupReader(Backup);
        var items = tools.Items();
        var review = RestorePlanOnly.Review(reader, target, Accounts, items.Cast<IRestorePreview>().ToList());
        Assert.Equal(before, snapshot());                                                    // the review writes nothing
        var context = new RestoreContext(reader, target) { Pairs = review.Pairs };
        var selected = items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected && !a.Locked && (a.Bytes ?? 0) < (1L << 30)).ToList();
        Assert.Contains(selected, a => a.ItemId == SettingsItem.ItemId);
        Assert.Contains(selected, a => a.ItemId == AppDataItem.ItemId);
        Assert.Contains(selected, a => a.ItemId == MigrationIds.Secrets);
        Assert.Contains(selected, a => a.ItemId == BrowsersItem.ItemId && a.Key.StartsWith("bookmarks:", StringComparison.Ordinal));
        Assert.Contains(selected, a => a.ItemId == BrowsersItem.ItemId && a.Key.StartsWith("passwords:", StringComparison.Ordinal));
        Assert.DoesNotContain(selected, a => a.ItemId == MigrationIds.Secrets && SecretsItem.IsPasswordExport(a.Key));       // imported, never copied
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
        Directory.CreateDirectory(paths.BinFolder);
        var exe = Path.Combine(_dir.FullName, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        var options = new RestoreRunOptions
        {
            Context = context, Items = items, Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege(),
            SignIn = new SignInOptions(tools.Scheduler, exe, PairedIsAdmin: true) { Ownership = new AdminOnly() },
        };

        // The main run: everything but the sign-out-first group; the taskbar layout waits for the sign-in.
        var r = new RestoreRun(options).Run();
        Assert.True(r.WaitingForSignIn);
        Assert.True(tools.Tasks.ContainsKey(SignInTask.TaskName));
        Assert.NotNull(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.StartLayoutFile));
        // Only what PCPorter leaves to the owner on purpose fails: certificates (imported by hand).
        var failed = r.Actions.Where(a => a.Status == ActionStatus.Failed).ToList();
        Assert.All(failed, a => Assert.True(a.Key.StartsWith("certificate:", StringComparison.Ordinal), $"{a.ItemId} {a.Key}: {a.Note}"));
        Assert.True(r.Done > selected.Count / 2);
        Assert.NotEqual(before, snapshot());
        Assert.True(tools.Owner.PasswordFilesSeen > 0);
        Assert.Empty(Directory.Exists(ImportRoot) ? Directory.GetFiles(ImportRoot, "*", SearchOption.AllDirectories) : []);      // the password file is gone

        // The sign-in task's start: the one-time policies are taken back, the task goes, the run is done.
        var after = new RestoreRun(options with { Selected = null, RunId = r.RunId, AfterSignIn = true }).Run();
        Assert.Equal(RunState.Done, after.State);
        Assert.Empty(tools.Tasks);
        Assert.Null(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.StartLayoutFile));

        // The secrets deletion step: nothing secret is left (hard rule 11).
        var imports = new PasswordImports(ImportRoot);
        var cleanup = SecretsCleanup.Delete(Backup, paths, RestoreRuns.BackupIdOf(reader), imports);
        Assert.Empty(cleanup.Failures);
        Assert.Empty(WithCanary(Path.Combine(Backup, MigrationIds.Secrets)));
        Assert.Empty(WithCanary(paths.UndoRoot));
        Assert.Empty(WithCanary(paths.RunsRoot));
        Assert.Empty(WithCanary(ImportRoot));

        var undo = RestoreRuns.Undo(paths, r.RunId, target, new UndoServices { Items = items, Context = context, Tasks = tools.Scheduler });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Equal(before, snapshot());
        Assert.Empty(tools.Wifi);
        Assert.Empty(tools.Tasks);
        Assert.Equal("381b4222-f694-41f0-9685-ff5bb260df2e", tools.Power);
    }

    [Fact]
    public void Every_item_restores_into_the_fake_new_PC_and_undoes_byte_for_byte()
    {
        var fake = new FakeTargetSystem(Me).PlantFile(@"C:\Users\dennis\Documents\aux.txt", "the new PC's own"u8.ToArray());
        RoundTrip(fake, () => fake.Snapshot().Lines, (key, name, value) => fake.PlantValue(RegistryRoot.Machine, key, name, value));
    }

    [Fact]
    public void Every_item_restores_into_the_redirected_real_target_and_undoes_byte_for_byte()
    {
        using var real = RealTargetSystem.Redirected(Path.Combine(_dir.FullName, "pc"), Me);
        // As on a real PC, the machine's environment key exists (the private hive starts empty; undo removes only what the run made).
        real.SetValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "Path", TargetValue.String(@"C:\Windows"));
        RoundTrip(real, real.SnapshotLines, real.PlantMachineValue);
    }
}
