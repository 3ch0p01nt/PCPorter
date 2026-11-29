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
/// apps) are fakes that record what they were asked.
/// </summary>
public sealed class GateFourTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    static readonly IReadOnlyList<NewPcAccount> Accounts = [new(Me, "dennis", @"C:\Users\dennis")];

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-gate4");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static IReadOnlyList<IBackupItem> BackupItems() =>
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

    sealed class Tools
    {
        public WingetTests.FakeWinget Winget { get; } = new(0);
        public Dictionary<string, byte[]> Wifi { get; } = [];
        public Dictionary<string, (string, string)> Tasks { get; } = [];
        public string Power { get; set; } = "381b4222-f694-41f0-9685-ff5bb260df2e";
        public List<IReadOnlyList<string>> Closed { get; } = [];

        public IReadOnlyList<IRestoreItem> Items() =>
        [
            new FilesItem(), new AppsItem(winget: new WingetInstaller(Winget, new WingetTests.FakeFlags())), new AppDataItem(new Closer(this)),
            new SettingsItem(restoreTools: new SettingsRestoreTools(new TaskList(this), new PowerPlan(this))), new SecretsItem(wifi: new WifiList(this)),
            new AppShortcutsItem(),
        ];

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
            public void Add(byte[] xml) => t.Wifi[System.Text.RegularExpressions.Regex.Match(System.Text.Encoding.UTF8.GetString(xml), "<name>([^<]+)</name>").Groups[1].Value] = xml;
            public void Delete(string name) => t.Wifi.Remove(name);
        }
    }

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    /// <summary>Restores every item's ticked actions, checks what only fails on purpose, and undoes the run.</summary>
    void RoundTrip(ITargetSystem target, Func<IReadOnlyList<string>> snapshot)
    {
        BackUpTheFixture();
        var before = snapshot();
        var tools = new Tools();
        using var reader = new FolderBackupReader(Backup);
        var items = tools.Items();
        var review = RestorePlanOnly.Review(reader, target, Accounts, items.Cast<IRestorePreview>().ToList());
        Assert.Equal(before, snapshot());                                                    // the review writes nothing
        var context = new RestoreContext(reader, target) { Pairs = review.Pairs };
        var selected = items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected && !a.Locked && (a.Bytes ?? 0) < (1L << 30)).ToList();
        Assert.Contains(selected, a => a.ItemId == SettingsItem.ItemId);
        Assert.Contains(selected, a => a.ItemId == AppDataItem.ItemId);
        Assert.Contains(selected, a => a.ItemId == MigrationIds.Secrets);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
        var r = new RestoreRun(new RestoreRunOptions { Context = context, Items = items, Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege() }).Run();

        Assert.Equal(RunState.Done, r.State);
        // Only what PCPorter leaves to the owner on purpose fails: groups restored in later steps (Start pins) and certificates.
        var failed = r.Actions.Where(a => a.Status == ActionStatus.Failed).ToList();
        Assert.All(failed, a => Assert.True(a.Key.StartsWith("pins", StringComparison.Ordinal) || a.Key.StartsWith("certificate:", StringComparison.Ordinal), $"{a.ItemId} {a.Key}: {a.Note}"));
        Assert.True(r.Done > selected.Count / 2);
        Assert.NotEqual(before, snapshot());

        var undo = RestoreRuns.Undo(paths, r.RunId, target, new UndoServices { Items = items, Context = context });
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
        RoundTrip(fake, () => fake.Snapshot().Lines);
    }

    [Fact]
    public void Every_item_restores_into_the_redirected_real_target_and_undoes_byte_for_byte()
    {
        using var real = RealTargetSystem.Redirected(Path.Combine(_dir.FullName, "pc"), Me);
        // As on a real PC, the machine's environment key exists (the private hive starts empty; undo removes only what the run made).
        real.SetValue(RegistryRoot.Machine, EnvironmentRestore.MachineKey, "Path", TargetValue.String(@"C:\Windows"));
        RoundTrip(real, real.SnapshotLines);
    }
}
