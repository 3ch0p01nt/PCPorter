using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.Migration.Tests.Settings;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 4.6, plan 8: the sign-out-first group. The run waits for the paired user's next sign-in while desktop icon
/// positions are to be set or one-time pins policies are in place; the sign-in task is kept until then. The start
/// after the sign-in places the icons (a caller operation), takes the one-time policies back, removes the task and
/// ends the run; undo afterwards still returns the PC to how it was.
/// </summary>
public sealed class SignOutFirstTests : IDisposable
{
    const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    static readonly string Xml = Profile + @"\" + SignOutFirst.TaskbarXml;
    readonly SettingsRestoreHarness _h = new();
    readonly SignInTaskTests.FakeTasks _tasks = new();

    public void Dispose() => _h.Dispose();

    sealed class AdminOnly : IAdminOwnership { public bool IsAdminOnly(string path) => true; }
    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    void Backup()
    {
        var layout = _h.Keep(PinsRestore.StartLayoutRole, @"settings\pins\bob\start-layout.json", """{"pinnedList":[{"packagedAppId":"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"}]}"""u8.ToArray());
        _h.Payload(PinsGroup.GroupId, ItemJson.Write(new PinsPayload([new PinsUser("bob", Bob, [layout], [new TaskbarPin("File Explorer", null)], ["Calculator"])], [])));
        _h.Backup.AddPayload(DesktopPhotoItem.ItemId, DesktopPhotoItem.PayloadKey, ItemJson.Write(new DesktopPhotoPayload("bob", [],
            [new DesktopIcon("Report.docx", 100, 40), new DesktopIcon("Old tool.lnk", 100, 140), new DesktopIcon("::{645FF040-5081-101B-9F08-00AA002F954E}", 0, 0)], "2560x1440")));
    }

    static FakeTargetSystem NewPc() => new FakeTargetSystem(Me)
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "EditionID", TargetValue.String("Professional"))
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "CurrentBuildNumber", TargetValue.String("26200"))
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "UBR", TargetValue.DWord(7000))
        .PlantFile(Profile + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk", [1])
        .PlantFile(Profile + @"\Desktop\Report.docx", [2]);

    RestoreRunOptions Options(FakeTargetSystem target, IReadOnlyList<IRestoreItem> items, RestorePaths paths, string exe, IReadOnlyList<RestoreAction>? selected) => new()
    {
        Context = _h.Context(target), Items = items, Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege(),
        SignIn = new SignInOptions(_tasks, exe, PairedIsAdmin: true) { Ownership = new AdminOnly() },
    };

    [Fact]
    public void The_run_waits_for_the_sign_in_keeps_the_task_then_places_the_icons_and_takes_the_one_time_policies_back()
    {
        Backup();
        var target = NewPc();
        var before = target.Snapshot();
        var paths = RestorePaths.Under(Path.Combine(_h.Folder, "pc"));
        Directory.CreateDirectory(paths.BinFolder);
        var exe = Path.Combine(_h.Folder, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        IReadOnlyList<IRestoreItem> items = [new SettingsItem(), new DesktopPhotoItem()];
        var context = _h.Context(target);
        var selected = items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected && !a.Locked).ToList();
        Assert.Contains(selected, a => a.ItemId == DesktopPhotoItem.ItemId && a.Key == DesktopPhotoItem.LayoutKey);

        // 1. The main run: everything but the sign-out-first group; it waits, the task stays.
        var first = new RestoreRun(Options(target, items, paths, exe, selected)).Run();
        Assert.True(first.WaitingForSignIn);
        Assert.Equal(RunState.Pending, first.State);
        Assert.True(_tasks.Exists(SignInTask.TaskName));
        Assert.NotNull(target.Content(Xml));
        Assert.NotNull(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.ConfigureStartPins));
        Assert.Equal(ActionStatus.Planned, first.Actions.Single(a => a.Key == DesktopPhotoItem.LayoutKey).Status);
        Assert.Empty(target.CallerOperations);
        Assert.True(RestoreRuns.All(paths).Single().WaitingForSignIn);

        // A restart of PCPorter before signing out changes nothing.
        var early = new RestoreRun(Options(target, items, paths, exe, null) with { RunId = first.RunId }).Run();
        Assert.True(early.WaitingForSignIn);
        Assert.True(_tasks.Exists(SignInTask.TaskName));

        // 2. The sign-in task's start: icons placed, one-time policies gone, task gone, run done.
        var after = new RestoreRun(Options(target, items, paths, exe, null) with { RunId = first.RunId, AfterSignIn = true }).Run();
        Assert.Equal(RunState.Done, after.State);
        Assert.False(after.WaitingForSignIn);
        Assert.False(_tasks.Exists(SignInTask.TaskName));
        var call = Assert.Single(target.CallerOperations);
        Assert.Equal(CallerOps.DesktopIcons, call.Name);
        Assert.Equal(["2560x1440", "100|40|Report.docx", "0|0|::{645FF040-5081-101B-9F08-00AA002F954E}"], call.Args);     // the tool is not on this desktop
        Assert.Null(target.Content(Xml));
        foreach (var name in new[] { SignOutFirst.ConfigureStartPins, SignOutFirst.StartLayoutFile, SignOutFirst.LockedStartLayout })
            Assert.Null(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, name));

        // 3. Undo afterwards: the PC as it was (the policies are not put back).
        var undo = RestoreRuns.Undo(paths, first.RunId, target, new UndoServices { Items = items, Context = context, Tasks = _tasks });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Empty(target.Snapshot().Diff(before));
    }

    [Fact]
    public void Undo_while_the_run_waits_removes_the_XML_the_policies_and_the_task()
    {
        Backup();
        var target = NewPc();
        var before = target.Snapshot();
        var paths = RestorePaths.Under(Path.Combine(_h.Folder, "pc"));
        Directory.CreateDirectory(paths.BinFolder);
        var exe = Path.Combine(_h.Folder, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        IReadOnlyList<IRestoreItem> items = [new SettingsItem(), new DesktopPhotoItem()];
        var context = _h.Context(target);
        var first = new RestoreRun(Options(target, items, paths, exe, items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected && !a.Locked).ToList())).Run();
        Assert.True(first.WaitingForSignIn);

        var undo = RestoreRuns.Undo(paths, first.RunId, target, new UndoServices { Items = items, Context = context, Tasks = _tasks });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Null(target.Content(Xml));
        Assert.Empty(_tasks.Tasks);
        Assert.Empty(Directory.GetFiles(paths.BinFolder));
        Assert.Empty(target.Snapshot().Diff(before));
    }

    [Fact]
    public void One_time_pins_policies_alone_keep_the_task_until_the_sign_in_applied_them()
    {
        Backup();
        var target = NewPc();
        var paths = RestorePaths.Under(Path.Combine(_h.Folder, "pc"));
        Directory.CreateDirectory(paths.BinFolder);
        var exe = Path.Combine(_h.Folder, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        IReadOnlyList<IRestoreItem> items = [new SettingsItem()];                         // no desktop layout: only the policies wait
        var selected = items.SelectMany(i => i.Preview(_h.Context(target), default)).Where(a => a.Selected && !a.Locked).ToList();

        var first = new RestoreRun(Options(target, items, paths, exe, selected)).Run();
        Assert.True(first.WaitingForSignIn);
        Assert.True(_tasks.Exists(SignInTask.TaskName));

        var after = new RestoreRun(Options(target, items, paths, exe, null) with { RunId = first.RunId, AfterSignIn = true }).Run();
        Assert.Equal(RunState.Done, after.State);
        Assert.False(_tasks.Exists(SignInTask.TaskName));
        Assert.Null(target.Content(Xml));
    }

    [Fact]
    public void Without_sign_out_first_work_the_run_ends_at_once_and_removes_the_task()
    {
        _h.Payload(WindowsSettings.Input.Id, ItemJson.Write(new SettingsPayload("input", [new SettingsUser("bob", Bob, [Text(@"Control Panel\Mouse", "MouseSpeed", "1")])], [], [])));
        var target = new FakeTargetSystem(Me);
        var paths = RestorePaths.Under(Path.Combine(_h.Folder, "pc"));
        Directory.CreateDirectory(paths.BinFolder);
        var exe = Path.Combine(_h.Folder, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        IReadOnlyList<IRestoreItem> items = [new SettingsItem(), new DesktopPhotoItem()];
        var context = _h.Context(target);
        var r = new RestoreRun(Options(target, items, paths, exe, items.SelectMany(i => i.Preview(context, default)).Where(a => a.Selected).ToList())).Run();
        Assert.False(r.WaitingForSignIn);
        Assert.Equal(RunState.Done, r.State);
        Assert.Empty(_tasks.Tasks);
    }

    [Fact]
    public void The_desktop_layout_waits_for_Finish_my_move_when_PCPorter_runs_as_another_account_and_never_for_an_unpaired_user()
    {
        Backup();
        var other = new FakeTargetSystem(Me, callerIsUser: false);
        var layout = new DesktopPhotoItem().Preview(_h.Context(other), default).Single(a => a.Key == DesktopPhotoItem.LayoutKey);
        Assert.True(layout.Locked);
        Assert.Contains("Finish my move", layout.Reason, StringComparison.Ordinal);
        var photo = new DesktopPhotoItem().Preview(_h.Context(other), default).Single(a => a.Key == DesktopPhotoItem.PayloadKey);
        Assert.True(photo.Locked);                                                         // shown on the Results page, nothing to run

        var unpaired = new RestoreContext(_h.Backup, NewPc());                           // no pairs
        Assert.True(new DesktopPhotoItem().Preview(unpaired, default).Single(a => a.Key == DesktopPhotoItem.LayoutKey).Locked);
        var compare = DesktopPhotoItem.Compare(_h.Context(NewPc()), ItemJson.Read<DesktopPhotoPayload>(_h.Backup.Payload(DesktopPhotoItem.ItemId, DesktopPhotoItem.PayloadKey)!));
        Assert.Equal([true, false, true], compare.Icons.Select(i => i.OnNewDesktop));
        Assert.Equal("2560x1440", compare.OldResolution);
    }
}
