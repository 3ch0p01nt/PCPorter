using PCPorter.Collectors.Apps;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.Migration.Tests.Apps;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>
/// Task 4.2b: apps restore. winget packages for all users through the runner (the fake records every call); when
/// there is no installer for all users, a Store app or a user-only package, an install for the signed-in user as a
/// caller operation, refused (Finish my move) when PCPorter runs as another account; vendor links and package managers
/// on the checklist; shortcuts that start a program after the apps, only when that program is on the new PC.
/// </summary>
public sealed class AppsRestoreTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-apps-restore");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static AppEntry App(string name, AppPlan plan, string? id = null, string source = "winget", bool userOnly = false, string? link = null, string? pfn = null) =>
        new(name, "1.0", "Maker", "machine", AppKind.Win32, plan, true, null, id is null ? null : new WingetMatch(id, source, true, "InstalledByWinget"),
            pfn, null, null, userOnly, link, "uninstall:" + name);

    static FakeBackupReader Backup(params AppEntry[] apps) =>
        new FakeBackupReader().AddPayload(AppsItem.Folder, AppsItem.AppsKey, ItemJson.Write(new AppsPayload(apps, [])));

    static (AppsItem Item, WingetTests.FakeWinget Winget) Item(params int[] codes)
    {
        var w = new WingetTests.FakeWinget(codes);
        return (new AppsItem(winget: new WingetInstaller(w, new WingetTests.FakeFlags())), w);
    }

    static ActionResult Restore(AppsItem item, RestoreContext context, string name) =>
        item.Restore(context, item.Preview(context, default).Single(a => a.Label == name), default);

    [Fact]
    public void A_winget_package_is_installed_for_all_users_with_one_call()
    {
        var (item, winget) = Item(0);
        var fake = new FakeTargetSystem(Me);
        var r = Restore(item, new RestoreContext(Backup(App("7-Zip", AppPlan.Winget, "7zip.7zip")), fake), "7-Zip");
        Assert.True(r.Ok, r.Error);
        var call = Assert.Single(winget.Calls);
        Assert.Equal(["--id", "7zip.7zip"], call.Skip(1).Take(2));
        Assert.Contains("machine", call);
        Assert.Empty(fake.CallerOperations);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void Already_installed_passes_and_a_failed_security_check_fails_with_its_code()
    {
        var (item, _) = Item(unchecked((int)0x8A150061));
        var r = Restore(item, new RestoreContext(Backup(App("7-Zip", AppPlan.Winget, "7zip.7zip")), new FakeTargetSystem(Me)), "7-Zip");
        Assert.True(r.Ok);
        Assert.Contains("Already installed", Assert.Single(r.Notes), StringComparison.Ordinal);

        (item, _) = Item(unchecked((int)0x8A150011));
        r = Restore(item, new RestoreContext(Backup(App("7-Zip", AppPlan.Winget, "7zip.7zip")), new FakeTargetSystem(Me)), "7-Zip");
        Assert.False(r.Ok);
        Assert.Contains("0x8A150011", r.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void No_installer_for_all_users_installs_for_the_signed_in_user_only_when_PCPorter_runs_as_that_user()
    {
        var (item, winget) = Item(unchecked((int)0x8A150010));
        var me = new FakeTargetSystem(Me);
        var r = Restore(item, new RestoreContext(Backup(App("Tool", AppPlan.Winget, "Maker.Tool")), me), "Tool");
        Assert.True(r.Ok, r.Error);
        var op = Assert.Single(me.CallerOperations);
        Assert.Equal(CallerOps.WingetForUser, op.Name);
        Assert.Equal(["Maker.Tool", "winget"], op.Args);
        Assert.Single(winget.Calls);                                               // the machine try; the user install is the caller's

        (item, _) = Item(unchecked((int)0x8A150010));
        var admin = new FakeTargetSystem(Me, callerIsUser: false);
        r = Restore(item, new RestoreContext(Backup(App("Tool", AppPlan.Winget, "Maker.Tool")), admin), "Tool");
        Assert.False(r.Ok);
        Assert.Contains("Finish my move", r.Error, StringComparison.Ordinal);
        Assert.Empty(admin.CallerOperations);
        Assert.DoesNotContain(admin.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);   // not even tried
    }

    [Fact]
    public void User_only_packages_and_Store_apps_go_only_to_the_signed_in_user_and_never_through_a_machine_install()
    {
        var apps = new[] { App("Spotify", AppPlan.Winget, "Spotify.Spotify", userOnly: true), App("Notes", AppPlan.Store, "9NBLGGH4QGHW", "msstore") };
        var (item, winget) = Item(0);
        var me = new FakeTargetSystem(Me);
        foreach (var name in new[] { "Spotify", "Notes" }) Assert.True(Restore(item, new RestoreContext(Backup(apps), me), name).Ok);
        Assert.Equal([["Spotify.Spotify", "winget"], ["9NBLGGH4QGHW", "msstore"]], me.CallerOperations.Select(o => o.Args.ToArray()));
        Assert.Empty(winget.Calls);

        var admin = new FakeTargetSystem(Me, callerIsUser: false);
        var context = new RestoreContext(Backup(apps), admin);
        var preview = item.Preview(context, default);
        Assert.All(preview, a => Assert.True(a is { Locked: true, Selected: false }));
        foreach (var a in preview) Assert.Contains("Finish my move", item.Restore(context, a, default).Error, StringComparison.Ordinal);
        Assert.Empty(admin.CallerOperations);
        Assert.Empty(winget.Calls);
    }

    [Fact]
    public void Vendor_apps_package_managers_and_Store_apps_without_an_id_are_checklist_lines_and_start_nothing()
    {
        var (item, winget) = Item(0);
        var fake = new FakeTargetSystem(Me);
        var context = new RestoreContext(Backup(
            App("Old Tool", AppPlan.Vendor, link: "https://maker.example/download"),
            App("Choco Thing", AppPlan.PackageManager),
            App("Store Game", AppPlan.Store, pfn: "Maker.Game_abc123")), fake);
        Assert.Contains("https://maker.example/download", Restore(item, context, "Old Tool").Notes[0], StringComparison.Ordinal);
        Assert.Contains("checklist", Restore(item, context, "Choco Thing").Notes[0], StringComparison.Ordinal);
        Assert.Contains("PFN=Maker.Game_abc123", Restore(item, context, "Store Game").Notes[0], StringComparison.Ordinal);
        Assert.Empty(winget.Calls);
        Assert.DoesNotContain(fake.Operations, o => o.Writes);
    }

    [Fact]
    public void A_tampered_package_id_is_never_handed_to_winget()
    {
        var (item, winget) = Item(0);
        var r = Restore(item, new RestoreContext(Backup(App("Evil", AppPlan.Winget, "x --override /evil")), new FakeTargetSystem(Me)), "Evil");
        Assert.False(r.Ok);
        Assert.Empty(winget.Calls);
    }

    [Fact]
    public void Without_winget_a_package_fails_with_what_to_do()
    {
        var r = Restore(new AppsItem(), new RestoreContext(Backup(App("7-Zip", AppPlan.Winget, "7zip.7zip")), new FakeTargetSystem(Me)), "7-Zip");
        Assert.False(r.Ok);
        Assert.Contains("App Installer", r.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Caller_operations_check_their_arguments_and_are_never_carried_out_inside_a_test_run()
    {
        Assert.Throws<ArgumentException>(() => CallerOps.InstallForUser("x --force", "winget"));
        Assert.Throws<InvalidOperationException>(() => new CallerOperationRunner(null));
    }

    // ---- shortcuts after the apps ----

    const string Program = @"C:\Program Files\Family Photos\photos.exe";

    FakeBackupReader WithShortcuts() => new FakeBackupReader().AddUser("S-1-5-21-9-9-9-1001", "bob")
        .AddFile(@"users\bob\Desktop\Family Photos.lnk", TestLnk.Bytes(Program))
        .AddFile(@"users\bob\Desktop\Report.lnk", TestLnk.Bytes(@"C:\Users\bob\Documents\report.docx"))
        .AddFile(@"users\bob\Desktop\notes.txt", "x"u8.ToArray());

    RestoreRunResult RunAll(RestoreContext context, IReadOnlyList<IRestoreItem> items) =>
        new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = items, Selected = items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected).ToList(),
            Paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc", Guid.NewGuid().ToString("N"))), WriterPrivilege = () => new NoPrivilege(),
        }).Run();

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    RestoreContext ShortcutContext(FakeTargetSystem fake)
    {
        var backup = WithShortcuts();
        return new RestoreContext(backup, fake) { Pairs = UserPairing.Default(backup, [new NewPcAccount(Me, "dennis", @"C:\Users\dennis")], fake) };
    }

    [Fact]
    public void A_shortcut_that_starts_a_program_is_left_to_the_shortcuts_step_and_restored_when_the_program_is_there()
    {
        var fake = new FakeTargetSystem(Me).PlantFile(Program, [1]);                 // the app was installed
        var context = ShortcutContext(fake);
        Assert.DoesNotContain(new FilesItem().Preview(context, default), a => a.Key.EndsWith("Family Photos.lnk", StringComparison.Ordinal));
        Assert.Contains(new FilesItem().Preview(context, default), a => a.Key.EndsWith("Report.lnk", StringComparison.Ordinal));     // a document's shortcut is a file
        var step = Assert.Single(new AppShortcutsItem().Preview(context, default));
        Assert.Equal(@"C:\Users\dennis\Desktop\Family Photos.lnk", step.Label);

        var r = RunAll(context, [new FilesItem(), new AppShortcutsItem()]);
        Assert.Equal(0, r.Failed);
        Assert.Equal(TestLnk.Bytes(Program), fake.Content(@"C:\Users\dennis\Desktop\Family Photos.lnk"));
        Assert.NotNull(fake.Content(@"C:\Users\dennis\Desktop\Report.lnk"));
    }

    [Fact]
    public void A_shortcut_to_an_app_that_is_not_installed_is_not_restored()
    {
        var fake = new FakeTargetSystem(Me);
        var r = RunAll(ShortcutContext(fake), [new FilesItem(), new AppShortcutsItem()]);
        Assert.Equal(0, r.Failed);
        Assert.Null(fake.Content(@"C:\Users\dennis\Desktop\Family Photos.lnk"));
        Assert.Contains(r.Actions, a => a.ItemId == AppShortcutsItem.ItemId && a.Note!.Contains("not on this PC", StringComparison.Ordinal));
    }

    [Fact]
    public void Shortcuts_run_after_the_apps_and_the_files()
    {
        Assert.True(new AppShortcutsItem().Phase > new FilesItem().Phase);
        Assert.True(new FilesItem().Phase > new AppsItem().Phase);
    }
}
