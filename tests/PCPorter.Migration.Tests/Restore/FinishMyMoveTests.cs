using PCPorter.Collectors;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 4.8 (plan 7.1, 7.4, 11): Finish my move. The second user of the old PC signs in on the new one and finishes
/// their own move: their files, settings, mapped drives, printers and startup apps; nothing of the first user or of
/// the PC is done again, and no other user's hive is touched. Also: a brand-new account picks its old user, and the
/// caller operations deferred because PCPorter ran as another administrator are done when the user finishes. Each
/// signed-in user is a fake of its own (HKEY_USERS\&lt;SID&gt; differs per account; the runs share PCPorter's folders).
/// </summary>
public sealed class FinishMyMoveTests : IDisposable
{
    const string Dennis = "S-1-5-21-1-2-3-1001", Ann = "S-1-5-21-1-2-3-1002", Annie = "S-1-5-21-1-2-3-1003";
    const string OldBob = "S-1-5-21-9-9-9-1001", OldAnn = "S-1-5-21-9-9-9-1002";
    const string Notes = @"C:\Program Files\Notes\notes.exe";
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-finish");
    readonly FakeBackupReader _backup = new FakeBackupReader().AddUser(OldBob, "bob").AddUser(OldAnn, "ann");
    readonly SignInTaskTests.FakeTasks _tasks = new();
    RestorePaths Paths => RestorePaths.Under(Path.Combine(_dir.FullName, "programdata"));

    static readonly NewPcAccount DennisAccount = new(Dennis, "dennis", @"C:\Users\dennis"), AnnAccount = new(Ann, "ann", @"C:\Users\ann");

    public FinishMyMoveTests()
    {
        _backup.AddFile(@"users\bob\Documents\taxes.xlsx", new byte[500]);                        // bob: the main user (most data)
        _backup.AddFile(@"users\ann\Documents\poems.txt", "roses"u8.ToArray());
        _backup.AddFile(@"users\Public\Documents\shared.txt", "for all"u8.ToArray());
        _backup.AddPayload(SettingsItem.ItemId, WindowsSettings.Input.Id, ItemJson.Write(new SettingsPayload("input",
            [new SettingsUser("bob", OldBob, [Value("MouseSpeed", "1")]), new SettingsUser("ann", OldAnn, [Value("MouseSpeed", "2")])],
            [new SettingValue(@"HKLM\SYSTEM\CurrentControlSet\Control\Keyboard Layout", "Scancode Map", Collectors.Sources.RegType.Binary, Data: "AAAA")], [])));
        _backup.AddPayload(MigrationIds.Secrets, SecretsItem.PayloadKey, ItemJson.Write(new SecretsPayload(true,
            [new WifiProfile("Home", "wpa2psk", true, @"secrets\wifi\Home.xml")], [], [], [new VpnPhonebook("all users", @"secrets\vpn\all\rasphone.pbk")], [], [])));
        _backup.AddPayload(SettingsItem.ItemId, NetworkGroup.GroupId, ItemJson.Write(new NetworkPayload(
            [new MappedDrive("bob", "S", @"\\nas\bob", null), new MappedDrive("ann", "T", @"\\nas\ann", null)],
            [new PrinterEntry(@"\\print\bob", "bob", true, null, null), new PrinterEntry(@"\\print\ann", "ann", true, null, null)],
            [], [new HostsEntry("10.0.0.5", ["nas.home"], false, null)], [])));
        _backup.AddPayload(SettingsItem.ItemId, StartupGroup.GroupId, ItemJson.Write(new StartupPayload(
            [new StartupEntry("ann", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Notes", "\"" + Notes + "\"", Notes, "Contoso", SignatureStatus.Valid, false, false, null)], [], [])));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static SettingValue Value(string name, string text) => new(@"HKCU\Control Panel\Mouse", name, Collectors.Sources.RegType.String, Text: text);

    IReadOnlyList<IRestoreItem> Items() => [new FilesItem(), new SettingsItem(restoreTools: new SettingsRestoreTools(_tasks))];

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    RestoreRunResult Run(RestoreContext context, IReadOnlyList<RestoreAction> selected) => new RestoreRun(new RestoreRunOptions
    {
        Context = context, Items = Items(), Selected = selected, Paths = Paths, WriterPrivilege = () => new NoPrivilege(),
    }).Run();

    /// <summary>The main restore, signed in as dennis: bob paired with dennis, ann left for Finish my move.</summary>
    RestoreRunResult MainRun(FakeTargetSystem dennis, IReadOnlyList<NewPcAccount> accounts)
    {
        var context = new RestoreContext(_backup, dennis) { Pairs = UserPairing.Default(_backup, accounts, dennis) };
        return Run(context, Items().SelectMany(i => i.Preview(context, default)).Where(a => a.Selected && !a.Locked).ToList());
    }

    static FakeTargetSystem NewPc(string sid, bool callerIsUser = true) => new FakeTargetSystem(sid, callerIsUser)
        .PlantFile(@"C:\Windows\System32\drivers\etc\hosts", "127.0.0.1 localhost\r\n"u8.ToArray())
        .PlantFile(Notes, [0x4D, 0x5A]);

    static string Ops(FakeTargetSystem t) => string.Join("; ", t.CallerOperations.Select(o => o.Name + " " + string.Join(" ", o.Args)));

    [Fact]
    public void The_second_user_finishes_their_own_move_and_nothing_of_the_first_user_or_the_PC_is_done_again()
    {
        IReadOnlyList<NewPcAccount> accounts = [DennisAccount, AnnAccount];
        var dennis = NewPc(Dennis);
        var main = MainRun(dennis, accounts);
        Assert.Equal(RunState.Done, main.State);
        Assert.NotNull(dennis.Content(@"C:\Users\dennis\Documents\taxes.xlsx"));
        Assert.NotNull(dennis.Content(@"C:\Users\Public\Documents\shared.txt"));
        Assert.DoesNotContain(dennis.Writes, w => w.Target.Contains(@"\ann", StringComparison.OrdinalIgnoreCase) && w.Kind == TargetOpKind.File);
        Assert.Equal(@"add-printer \\print\bob", Ops(dennis));                                         // not ann's
        Assert.Null(dennis.GetValue(RegistryRoot.User, StartupRestore.RunKey, "Notes"));              // ann's startup app is not dennis's

        // ann signs in on the new PC and opens PCPorter: Finish my move.
        var ann = NewPc(Ann);
        var before = ann.Snapshot();
        var old = FinishMyMove.OldUserFor(_backup, AnnAccount, Paths);
        Assert.Equal(OldAnn, old?.OldSid);                                                              // the one the main run left for her
        var context = new RestoreContext(_backup, ann) { Pairs = FinishMyMove.Pairs(_backup, accounts, ann, old!), Finishing = true };
        var plan = FinishMyMove.Plan(context, Items(), Paths);
        Assert.Equal(["input:ann", "network:ann", "startup:ann", @"users\ann\Documents\poems.txt"], plan.Select(a => a.Key).Order(StringComparer.Ordinal));
        // Even what the main run left unticked: the PC's parts are never Finish my move's.
        var preview = new IRestorePreview[] { new FilesItem(), new SettingsItem(), new SecretsItem() }.SelectMany(i => i.Preview(context, default)).ToList();
        foreach (var key in new[] { @"users\Public\Documents\shared.txt", "input:machine", "wifi:Home", "vpn:all users" })
            Assert.True(preview.Single(a => a.Key == key) is { Locked: true, Selected: false, Reason: SettingsItem.ForThePc }, key);

        var finish = Run(context, plan);
        Assert.Equal(RunState.Done, finish.State);
        Assert.All(finish.Actions, a => Assert.Equal(ActionStatus.Done, a.Status));
        Assert.Equal("roses"u8.ToArray(), ann.Content(@"C:\Users\ann\Documents\poems.txt"));
        Assert.Equal("2", Tests.Settings.SettingsRestoreHarness.TextOf(ann, @"Control Panel\Mouse", "MouseSpeed"));
        Assert.Equal(@"\\nas\ann", Tests.Settings.SettingsRestoreHarness.TextOf(ann, @"Network\T", "RemotePath"));
        Assert.False(ann.KeyExists(RegistryRoot.User, @"Network\S"));                                  // bob's drive stays bob's
        Assert.Equal(@"add-printer \\print\ann", Ops(ann));
        Assert.NotNull(ann.GetValue(RegistryRoot.User, StartupRestore.RunKey, "Notes"));
        Assert.DoesNotContain(ann.Writes, w => w.Target.Contains("hosts", StringComparison.OrdinalIgnoreCase));   // the PC's part was the main run's
        Assert.DoesNotContain(ann.Writes, w => w.Kind == TargetOpKind.Registry && !w.Target.StartsWith(@"User\", StringComparison.Ordinal));

        Assert.Empty(FinishMyMove.Plan(context, Items(), Paths));                                      // nothing is left for ann
        var undo = RestoreRuns.Undo(Paths, finish.RunId, ann, new UndoServices { Items = Items(), Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Empty(ann.Snapshot().Diff(before));
    }

    [Fact]
    public void A_brand_new_account_picks_its_old_user_and_gets_their_files_and_settings()
    {
        var dennis = NewPc(Dennis);
        var context0 = new RestoreContext(_backup, dennis);
        var pairs = UserPairing.Default(_backup, [DennisAccount], dennis);
        pairs = UserPairing.Change(pairs, OldAnn, PairMode.Skip, null, _backup, [DennisAccount], dennis);  // "I'll make her an account later"
        var main = Run(context0 with { Pairs = pairs }, Items().SelectMany(i => i.Preview(context0 with { Pairs = pairs }, default)).Where(a => a.Selected && !a.Locked).ToList());
        Assert.Equal(RunState.Done, main.State);

        // Later: the account "annie" is made, signs in once and opens PCPorter.
        var annie = new NewPcAccount(Annie, "annie", @"C:\Users\annie");
        Assert.Null(FinishMyMove.OldUserFor(_backup, annie, Paths));                                    // no name match: she picks
        var old = FinishMyMove.OldUserFor(_backup, annie, Paths, oldSid: OldAnn)!;
        var target = NewPc(Annie);
        var context = new RestoreContext(_backup, target) { Pairs = FinishMyMove.Pairs(_backup, [DennisAccount, annie], target, old), Finishing = true };
        var plan = FinishMyMove.Plan(context, Items(), Paths);
        Assert.Contains(plan, a => a.Label == @"C:\Users\annie\Documents\poems.txt");
        Assert.Contains(plan, a => a.Key == "input:ann");
        Assert.DoesNotContain(plan, a => a.Key.Contains("bob", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(RunState.Done, Run(context, plan).State);
        Assert.NotNull(target.Content(@"C:\Users\annie\Documents\poems.txt"));
    }

    [Fact]
    public void The_old_user_the_owner_left_for_an_account_is_found_by_the_journal_not_by_the_name()
    {
        var anna = new NewPcAccount(Ann, "anna.k", @"C:\Users\anna.k");
        IReadOnlyList<NewPcAccount> accounts = [DennisAccount, anna];
        var dennis = NewPc(Dennis);
        var pairs = UserPairing.Change(UserPairing.Default(_backup, accounts, dennis), OldAnn, PairMode.FinishMyMove, Ann, _backup, accounts, dennis);
        var context0 = new RestoreContext(_backup, dennis) { Pairs = pairs };
        Run(context0, Items().SelectMany(i => i.Preview(context0, default)).Where(a => a.Selected && !a.Locked).ToList());

        Assert.Equal(OldAnn, FinishMyMove.OldUserFor(_backup, anna, Paths)?.OldSid);
        Assert.Null(FinishMyMove.OldUserFor(_backup, new NewPcAccount(Annie, "anna.k2", @"C:\Users\anna.k2"), Paths));
    }

    /// <summary>
    /// Scheduled tasks are the main restore's: Finish my move never registers one, even when the task is not on the PC
    /// (here the owner deleted it after the main run), so the "already on this PC" check cannot hide a missing skip.
    /// </summary>
    [Fact]
    public void Finish_my_move_never_registers_a_scheduled_task_even_when_it_is_not_on_this_PC()
    {
        const string TaskPath = @"\Contoso\Notes sync";
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Settings><Enabled>true</Enabled></Settings></Task>";
        _backup.AddPayload(SettingsItem.ItemId, StartupGroup.GroupId, ItemJson.Write(new StartupPayload(
            [new StartupEntry("ann", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Notes", "\"" + Notes + "\"", Notes, "Contoso", SignatureStatus.Valid, false, false, null)],
            [new ScheduledTaskEntry(TaskPath, "\"" + Notes + "\"", Notes, "Contoso", SignatureStatus.Valid, false, false, false, xml, null)], [])));
        IReadOnlyList<NewPcAccount> accounts = [DennisAccount, AnnAccount];
        Assert.Equal(RunState.Done, MainRun(NewPc(Dennis), accounts).State);
        Assert.True(_tasks.Exists(TaskPath));                                                           // the main restore made it
        _tasks.Delete(TaskPath);                                                                        // the owner removed it later

        var ann = NewPc(Ann);
        var context = new RestoreContext(_backup, ann) { Pairs = FinishMyMove.Pairs(_backup, accounts, ann, FinishMyMove.OldUserFor(_backup, AnnAccount, Paths)!), Finishing = true };
        var plan = FinishMyMove.Plan(context, Items(), Paths);
        Assert.Contains(plan, a => a.Key == "startup:ann");
        var finish = Run(context, plan);
        Assert.Equal(RunState.Done, finish.State);
        Assert.NotNull(ann.GetValue(RegistryRoot.User, StartupRestore.RunKey, "Notes"));               // her startup app is hers to finish
        Assert.False(_tasks.Exists(TaskPath));                                                          // the task is not
        Assert.Contains("0 task(s)", finish.Actions.Single(a => a.Key == "startup:ann").Note, StringComparison.Ordinal);
    }

    /// <summary>
    /// Apps installed for all users are the main restore's: in Finish my move they are locked for the whole PC, while a
    /// user-only app stays the signed-in user's to install.
    /// </summary>
    [Fact]
    public void Finish_my_move_locks_apps_for_all_users_and_leaves_user_only_apps_to_the_user()
    {
        static AppEntry App(string name, bool userOnly) =>
            new(name, "1.0", "Maker", userOnly ? "user" : "machine", Collectors.Apps.AppKind.Win32, AppPlan.Winget, true, null,
                new WingetMatch("Maker." + name, "winget", true, "InstalledByWinget"), null, null, null, userOnly, null, "uninstall:" + name);
        _backup.AddPayload(AppsItem.Folder, AppsItem.AppsKey, ItemJson.Write(new AppsPayload([App("Editor", false), App("Chat", true)], [])));
        IReadOnlyList<NewPcAccount> accounts = [DennisAccount, AnnAccount];
        var ann = NewPc(Ann);
        var pairs = FinishMyMove.Pairs(_backup, accounts, ann, _backup.Users().Single(u => u.OldSid == OldAnn));

        var main = new AppsItem().Preview(new RestoreContext(_backup, ann) { Pairs = pairs }, default);
        Assert.All(main, a => Assert.True(a is { Selected: true, Locked: false }, a.Label));             // the main restore installs both

        var finishing = new AppsItem().Preview(new RestoreContext(_backup, ann) { Pairs = pairs, Finishing = true }, default);
        Assert.True(finishing.Single(a => a.Label == "Editor") is { Selected: false, Locked: true, Reason: SettingsItem.ForThePc });
        Assert.True(finishing.Single(a => a.Label == "Chat") is { Selected: true, Locked: false });
        var plan = FinishMyMove.Plan(new RestoreContext(_backup, ann) { Pairs = pairs, Finishing = true }, [new AppsItem()], Paths);
        Assert.Equal(["Chat"], plan.Select(a => a.Label));
    }

    [Fact]
    public void What_waited_because_PCPorter_ran_as_another_administrator_is_done_when_the_user_finishes()
    {
        IReadOnlyList<NewPcAccount> accounts = [DennisAccount, AnnAccount];
        var asAdmin = NewPc(Dennis, callerIsUser: false);                                               // UAC with another admin's password
        var main = MainRun(asAdmin, accounts);
        Assert.Equal(RunState.Done, main.State);
        Assert.Empty(asAdmin.CallerOperations);
        Assert.Contains(main.Actions, a => a.Note?.Contains(@"Printer \\print\bob: added when you sign in", StringComparison.Ordinal) == true);

        var dennis = NewPc(Dennis);                                                                     // dennis opens PCPorter himself
        var old = FinishMyMove.OldUserFor(_backup, DennisAccount, Paths)!;
        Assert.Equal(OldBob, old.OldSid);
        var context = new RestoreContext(_backup, dennis) { Pairs = FinishMyMove.Pairs(_backup, accounts, dennis, old), Finishing = true };
        var plan = FinishMyMove.Plan(context, Items(), Paths);
        Assert.Equal(["network:bob"], plan.Select(a => a.Key).Where(k => !k.StartsWith("startup", StringComparison.Ordinal)));    // files and settings were done
        Assert.Equal(RunState.Done, Run(context, plan).State);
        Assert.Equal(@"add-printer \\print\bob", Ops(dennis));
    }
}
