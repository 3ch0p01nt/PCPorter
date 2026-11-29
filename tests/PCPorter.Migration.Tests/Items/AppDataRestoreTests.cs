using PCPorter.Collectors.Sources;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Rules;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>
/// Task 4.3: per-app data restore. Every built-in rule's data goes over the fresh install's defaults in the paired
/// account's profile (overwrite, journalled), with the app's programs closed before and after, and undo brings the
/// defaults back byte for byte. Registry values go only where a rule may name a key; program code, paths that leave
/// the profile, unpaired users and an app that will not close write nothing.
/// </summary>
public sealed class AppDataRestoreTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001", Bob = "S-1-5-21-9-9-9-1001";
    const string Profile = @"C:\Users\dennis";
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-appdata-restore");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Records what it was asked to close; names in <see cref="Stuck"/> stay running.</summary>
    sealed class FakeProcesses : IAppProcesses
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public HashSet<string> Stuck { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> Close(IReadOnlyList<string> processNames, TimeSpan wait)
        {
            Calls.Add(processNames);
            return processNames.Where(Stuck.Contains).ToList();
        }
    }

    /// <summary>The built-in rules that take files (the others only keep a browser's or chat app's folders out of the copy).</summary>
    public static TheoryData<string> BuiltInRules => new(RuleSet.BuiltIn().Rules.Where(r => r.Files.Count > 0).Select(r => r.Id));

    [Fact]
    public void Most_built_in_rules_take_files()
    {
        Assert.True(BuiltInRules.Count >= 12);
        Assert.All(RuleSet.BuiltIn().Rules.Where(r => r.Files.Count == 0), r => Assert.NotEmpty(r.Skip));
    }

    /// <summary>A concrete file each of the rule's paths takes (wildcards filled in).</summary>
    static IReadOnlyList<string> FilesOf(AppRule rule)
    {
        var list = new List<string>();
        foreach (var f in rule.Files)
        {
            var path = string.Join('\\', f.ProfileRelative.Split('\\').Select(s => s == "**" ? "sub" : s.Replace("*", "x", StringComparison.Ordinal)));
            if (!f.Pattern.Matches(path)) path += @"\data.bin";
            Assert.True(f.Pattern.Matches(path), path);
            list.Add(path);
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static (FakeBackupReader Backup, AppDataPayload Payload) Backup(string ruleId, string name, IReadOnlyList<string> processes, IReadOnlyList<AppDataFile> files,
        IReadOnlyList<RegistryKeyExport>? registry = null, string user = "bob", string sid = Bob)
    {
        var payload = new AppDataPayload(ruleId, name, processes, true, [new AppDataUser(user, sid, files, [], registry ?? [])]);
        var backup = new FakeBackupReader().AddUser(sid, user).AddPayload(AppDataItem.ItemId, ruleId, ItemJson.Write(payload));
        return (backup, payload);
    }

    static RestoreContext Context(IBackupReader backup, ITargetSystem target) =>
        new(backup, target) { Pairs = UserPairing.Default(backup, [new NewPcAccount(Me, "dennis", Profile)], target) };

    RestoreRunResult Run(RestoreContext context, AppDataItem item, string runFolder) =>
        new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [item], Selected = item.Preview(context, default).Where(a => a.Selected).ToList(),
            Paths = RestorePaths.Under(Path.Combine(_dir.FullName, runFolder)), WriterPrivilege = () => new NoPrivilege(),
        }).Run();

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    [Theory, MemberData(nameof(BuiltInRules))]
    public void Each_built_in_rule_s_data_replaces_the_new_install_s_defaults_and_undo_brings_them_back(string ruleId)
    {
        var rule = RuleSet.BuiltIn().Rules.Single(r => r.Id == ruleId);
        var paths = FilesOf(rule);
        var backup = new FakeBackupReader().AddUser(Bob, "bob");
        var files = new List<AppDataFile>();
        foreach (var (p, i) in paths.Select((p, i) => (p, i)))
        {
            var stored = $@"files\users\bob\{p}";
            backup.AddStored(stored, [(byte)'o', (byte)'l', (byte)'d', (byte)i]);
            files.Add(new AppDataFile(p, stored, 4, null));
        }
        var payload = new AppDataPayload(rule.Id, rule.Name, rule.Processes, rule.RestoreAfterInstall, [new AppDataUser("bob", Bob, files, [], [])]);
        backup.AddPayload(AppDataItem.ItemId, rule.Id, ItemJson.Write(payload));
        var fake = new FakeTargetSystem(Me).PlantFile($@"{Profile}\{paths[0]}", "the fresh install's defaults"u8.ToArray());
        var before = fake.Snapshot();
        var processes = new FakeProcesses();
        var item = new AppDataItem(processes);
        var context = Context(backup, fake);

        var r = Run(context, item, rule.Id);
        Assert.True(r.Failed == 0, string.Join("; ", r.Actions.Select(a => a.Note)));
        foreach (var (p, i) in paths.Select((p, i) => (p, i)))
            Assert.Equal([(byte)'o', (byte)'l', (byte)'d', (byte)i], fake.Content($@"{Profile}\{p}")!);
        if (rule.Processes.Count > 0) Assert.Equal([rule.Processes, rule.Processes], processes.Calls);       // before and after

        var undo = RestoreRuns.Undo(RestorePaths.Under(Path.Combine(_dir.FullName, rule.Id)), r.RunId, fake, new UndoServices { Items = [item], Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void A_rule_s_registry_settings_go_to_the_signed_in_user_s_hive_and_undo_removes_them()
    {
        var registry = new RegistryKeyExport(@"HKCU\Software\Maker\App",
            [new("Theme", RegType.String, Convert.ToBase64String(RegValueDecoder.EncodeString("dark"))), new("Size", RegType.DWord, Convert.ToBase64String(RegValueDecoder.EncodeDWord(12)))],
            [new(@"HKCU\Software\Maker\App\Recent", [new("1", RegType.String, Convert.ToBase64String(RegValueDecoder.EncodeString("a.txt")))], [])]);
        var (backup, _) = Backup("maker-app", "Maker App", ["app.exe"], [], [registry]);
        var fake = new FakeTargetSystem(Me);
        var before = fake.Snapshot();
        var item = new AppDataItem(new FakeProcesses());
        var context = Context(backup, fake);
        var r = Run(context, item, "reg");
        Assert.Equal(0, r.Failed);
        Assert.Equal(TargetValue.String("dark"), fake.GetValue(RegistryRoot.User, @"Software\Maker\App", "Theme"));
        Assert.Equal(TargetValue.DWord(12), fake.GetValue(RegistryRoot.User, @"Software\Maker\App", "Size"));
        Assert.Equal(TargetValue.String("a.txt"), fake.GetValue(RegistryRoot.User, @"Software\Maker\App\Recent", "1"));

        Assert.True(RestoreRuns.Undo(RestorePaths.Under(Path.Combine(_dir.FullName, "reg")), r.RunId, fake, new UndoServices { Items = [item], Context = context }).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKCU\Software\Classes\exefile\shell\open\command")]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\Software\Policies\Maker")]
    public void Registry_keys_a_rule_may_not_name_are_never_written_from_a_tampered_backup(string key)
    {
        var tampered = new RegistryKeyExport(key, [new("x", RegType.String, Convert.ToBase64String(RegValueDecoder.EncodeString(@"C:\evil.exe")))], []);
        var (backup, _) = Backup("maker-app", "Maker App", [], [], [tampered]);
        var fake = new FakeTargetSystem(Me);
        var r = new AppDataItem(new FakeProcesses()).Restore(Context(backup, fake), new AppDataItem().Preview(Context(backup, fake), default).Single(), default);
        Assert.True(r.Ok);
        Assert.Contains(r.Notes, n => n.Contains("left alone", StringComparison.Ordinal));
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void Program_code_and_paths_that_leave_the_profile_are_not_written()
    {
        var (backup, _) = Backup("maker-app", "Maker App", [], [
            new AppDataFile(@"AppData\Roaming\Maker\plugin.dat", @"files\users\bob\AppData\Roaming\Maker\plugin.dat", 4, null),
            new AppDataFile(@"..\..\Windows\System32\evil.dll", @"files\users\bob\x", 1, null),
            new AppDataFile(@"C:\Windows\evil.dll", @"files\users\bob\x", 1, null)]);
        backup.AddStored(@"files\users\bob\AppData\Roaming\Maker\plugin.dat", [(byte)'M', (byte)'Z', 0x90, 0]).AddStored(@"files\users\bob\x", [1]);
        var fake = new FakeTargetSystem(Me);
        var context = Context(backup, fake);
        var r = new AppDataItem(new FakeProcesses()).Restore(context, new AppDataItem().Preview(context, default).Single(), default);
        Assert.True(r.Ok);
        Assert.Contains(r.Notes, n => n.Contains("starts like a program", StringComparison.Ordinal));
        Assert.Equal(2, r.Notes.Count(n => n.Contains("leave the profile", StringComparison.Ordinal)));
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void An_app_that_will_not_close_gets_nothing_written_and_Retry_is_offered()
    {
        var (backup, _) = Backup("notepad-plus-plus", "Notepad++", ["notepad++.exe"],
            [new AppDataFile(@"AppData\Roaming\Notepad++\config.xml", @"files\users\bob\AppData\Roaming\Notepad++\config.xml", 3, null)]);
        backup.AddStored(@"files\users\bob\AppData\Roaming\Notepad++\config.xml", "xml"u8.ToArray());
        var processes = new FakeProcesses();
        processes.Stuck.Add("notepad++.exe");
        var fake = new FakeTargetSystem(Me);
        var context = Context(backup, fake);
        var r = new AppDataItem(processes).Restore(context, new AppDataItem().Preview(context, default).Single(), default);
        Assert.False(r.Ok);
        Assert.Contains("close it, then Retry", r.Error, StringComparison.Ordinal);
        Assert.Empty(fake.Writes);
        Assert.False(new AppDataItem().Restore(context, new AppDataItem().Preview(context, default).Single(), default).Ok);     // no closer: refused too
    }

    [Fact]
    public void Another_account_s_data_waits_for_Finish_my_move_and_nothing_is_closed_or_written()
    {
        var (backup, _) = Backup("notepad-plus-plus", "Notepad++", ["notepad++.exe"],
            [new AppDataFile(@"AppData\Roaming\Notepad++\config.xml", @"files\users\ann\AppData\Roaming\Notepad++\config.xml", 3, null)], user: "ann", sid: "S-1-5-21-9-9-9-1002");
        backup.AddUser(Bob, "bob").AddFile(@"users\bob\Documents\big.bin", new byte[100]);           // bob is the main user, paired with me
        var fake = new FakeTargetSystem(Me);
        var context = new RestoreContext(backup, fake)
        {
            Pairs = UserPairing.Default(backup, [new NewPcAccount(Me, "dennis", Profile), new NewPcAccount("S-1-5-21-1-2-3-1002", "ann", @"C:\Users\ann")], fake),
        };
        var step = new AppDataItem().Preview(context, default).Single();
        Assert.True(step is { Locked: true, Selected: false });
        var processes = new FakeProcesses();
        var r = new AppDataItem(processes).Restore(context, step, default);
        Assert.False(r.Ok);
        Assert.Contains("Finish my move", r.Error, StringComparison.Ordinal);
        Assert.Empty(processes.Calls);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void An_overwritten_secret_s_undo_copy_is_marked_secret()
    {
        var (backup, _) = Backup("ssh", "SSH keys", [], [new AppDataFile(@".ssh\config", @"secrets\users\bob\.ssh\config", 4, null)]);
        backup.AddStored(@"secrets\users\bob\.ssh\config", "Host"u8.ToArray());
        var fake = new FakeTargetSystem(Me).PlantFile($@"{Profile}\.ssh\config", "mine"u8.ToArray());
        var context = Context(backup, fake);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "secret"));
        var r = Run(context, new AppDataItem(new FakeProcesses()), "secret");
        Assert.Equal(0, r.Failed);
        using var journal = RestoreJournal.Open(paths.RunFolder(r.RunId));
        var row = Assert.Single(journal.Rows(), x => x.Step.Kind == JournalStep.File);
        Assert.True(row.Secret);
        Assert.EndsWith(UndoStore.SecretSuffix, row.Step.Copy, StringComparison.Ordinal);
    }

    [Fact]
    public void On_the_redirected_target_the_data_overwrites_real_files_and_undo_leaves_it_as_before()
    {
        var (backup, _) = Backup("vscode", "Visual Studio Code", ["Code.exe"],
            [new AppDataFile(@"AppData\Roaming\Code\User\settings.json", @"files\users\bob\AppData\Roaming\Code\User\settings.json", 2, null)],
            [new RegistryKeyExport(@"HKCU\Software\Maker\App", [new("Theme", RegType.String, Convert.ToBase64String(RegValueDecoder.EncodeString("dark")))], [])]);
        backup.AddStored(@"files\users\bob\AppData\Roaming\Code\User\settings.json", "{}"u8.ToArray());
        var root = Path.Combine(_dir.FullName, "pc");
        using var real = RealTargetSystem.Redirected(root, Me);
        real.WriteFile($@"{Profile}\AppData\Roaming\Code\User\settings.json", new MemoryStream("defaults"u8.ToArray()));
        var before = real.SnapshotLines();
        var item = new AppDataItem(new FakeProcesses());
        var context = Context(backup, real);
        var r = Run(context, item, "real");
        Assert.Equal(0, r.Failed);
        Assert.Equal("{}"u8.ToArray(), File.ReadAllBytes(Path.Combine(root, "files", "C", @"Users\dennis\AppData\Roaming\Code\User\settings.json")));
        Assert.Equal(TargetValue.String("dark"), real.GetValue(RegistryRoot.User, @"Software\Maker\App", "Theme"));

        Assert.True(RestoreRuns.Undo(RestorePaths.Under(Path.Combine(_dir.FullName, "real")), r.RunId, real, new UndoServices { Items = [item], Context = context }).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }

    [Fact]
    public void App_data_runs_after_the_apps_are_installed() => Assert.True(new AppDataItem().Phase > new AppsItem().Phase);

    [Fact]
    public void Programs_are_never_closed_inside_a_test_run() => Assert.Throws<InvalidOperationException>(() => new WindowsAppProcesses(1));
}
