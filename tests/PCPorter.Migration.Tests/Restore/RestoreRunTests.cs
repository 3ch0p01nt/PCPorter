using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.7: the run in the order of plan 8, pause and cancel, retry failed, a later run that skips what is done, and a
/// run left pending by a crash that the next start continues or undoes. Test items stand in for phase 4's restore halves.
/// </summary>
public sealed class RestoreRunTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-run");
    readonly List<string> _log = [];
    RestorePaths Paths => RestorePaths.Under(_dir.FullName);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Writes one file per action (C:\Users\bob\&lt;item&gt;\&lt;key&gt;.txt) and logs it; can fail or crash on a key.</summary>
    sealed class StepItem(string id, RestorePhase phase, List<string> log) : IRestoreItem
    {
        public string Id => id;
        public RestorePhase Phase => phase;
        public Func<string, bool> Fail { get; set; } = _ => false;
        /// <summary>Writes, then throws as if the PC went down halfway through the action.</summary>
        public Func<string, bool> Crash { get; set; } = _ => false;
        public Action<string>? During { get; set; }
        public bool CallerStep { get; set; }
        /// <summary>Also writes a value under <see cref="Key"/> (a key the first such action makes).</summary>
        public bool WritesValue { get; set; }
        public const string Key = @"Software\Contoso\Moved";

        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct) => [];

        public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
        {
            log.Add($"{id}:{action.Key}");
            context.Target.WriteFile($@"C:\Users\bob\{id}\{action.Key}.txt", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(action.Json)));
            if (WritesValue) context.Target.SetValue(RegistryRoot.User, Key, $"{id}:{action.Key}", TargetValue.DWord(1));
            During?.Invoke(action.Key);
            if (Crash(action.Key) || Fail(action.Key))                     // a half-done attempt leaves something a good one does not
                context.Target.WriteFile(Half(action.Key), new MemoryStream([0]));
            if (Crash(action.Key)) throw new PowerLoss();
            if (Fail(action.Key)) return ActionResult.Failed("the vendor's server did not answer");
            if (!CallerStep) return new ActionResult(true, null, null);
            context.Target.ActAsCaller(new CallerOperation("Add-Printer", [action.Key]));
            return ActionResult.Done(new UndoRecord(id, action.Key, action.Key));
        }

        public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) => log.Add($"undo {id}:{undo.Json}");

        public string Half(string key) => $@"C:\Users\bob\{id}\{key}.half";
    }

    sealed class PowerLoss : Exception;

    sealed class Points(List<string> log) : IRestorePoints
    {
        long _seq = 10;
        public bool ProtectionOn() => true;
        public void TurnOnProtection() { }
        public long? LatestSequence() => _seq;
        public void Create(string description) { log.Add("restore point"); _seq++; }
    }

    sealed class PauseAfter(int actions, bool continueAfter) : IRestoreControl
    {
        public int Seen;
        public bool PauseRequested => ++Seen > actions;
        public bool WaitToContinue(CancellationToken ct) => continueAfter;
    }

    static readonly FakeBackupReader Backup = new();

    RestoreRunOptions Options(FakeTargetSystem target, IReadOnlyList<IRestoreItem> items, IReadOnlyList<RestoreAction>? selected) => new()
    {
        Context = new RestoreContext(Backup, target),
        Items = items,
        Paths = Paths,
        Selected = selected,
        RestorePoints = new Points(_log),
        WriterPrivilege = () => new Held(_held),
    };

    readonly List<string> _held = [];

    [Fact]
    public void The_files_phase_runs_on_the_dedicated_writer_thread_that_holds_the_privilege_and_nothing_else_does()
    {
        var items = AllPhases();
        var threads = new Dictionary<string, string?>();
        foreach (var item in items.Cast<StepItem>()) item.During = _ => threads[item.Id] = Thread.CurrentThread.Name;
        new RestoreRun(Options(new FakeTargetSystem(), items, Scrambled)).Run();

        Assert.Equal(["privilege on PCPorter restore writer", "privilege off PCPorter restore writer"], _held);
        Assert.Equal("PCPorter restore writer", threads["files"]);
        Assert.All(threads.Where(t => t.Key != "files"), t => Assert.NotEqual("PCPorter restore writer", t.Value));
    }

    /// <summary>Stands in for SeRestorePrivilege (never enabled on this process by these tests): logs where it is held.</summary>
    sealed class Held : IDisposable
    {
        readonly List<string> _log;
        public Held(List<string> log) { _log = log; log.Add($"privilege on {Thread.CurrentThread.Name}"); }
        public void Dispose() => _log.Add($"privilege off {Thread.CurrentThread.Name}");
    }

    static RestoreAction A(string item, string key) => new(item, key, $"{item} {key}", $"{item}/{key}");

    List<IRestoreItem> AllPhases() =>
    [
        new StepItem("checklist", RestorePhase.Checklist, _log), new StepItem("settings", RestorePhase.Settings, _log),
        new StepItem("files", RestorePhase.Files, _log), new StepItem("apps", RestorePhase.Apps, _log),
        new StepItem("besteffort", RestorePhase.BestEffort, _log), new StepItem("appdata", RestorePhase.AppData, _log),
        new StepItem("shortcuts", RestorePhase.Shortcuts, _log),
    ];

    static readonly RestoreAction[] Scrambled =
    [
        A("files", "doc"), A("checklist", "wipe"), A("settings", "wallpaper"), A("apps", "vlc"), A("shortcuts", "vlc"),
        A("appdata", "vlc"), A("besteffort", "pins"), A("apps", "7zip"), A("settings", "mouse"),
    ];

    [Fact]
    public void A_run_goes_in_the_plan_s_order_and_ends_done()
    {
        var target = new FakeTargetSystem();
        var r = new RestoreRun(Options(target, AllPhases(), Scrambled)).Run();

        Assert.Equal(
            ["restore point", "apps:vlc", "apps:7zip", "appdata:vlc", "files:doc", "settings:wallpaper", "settings:mouse", "shortcuts:vlc", "besteffort:pins", "checklist:wipe"],
            _log);
        Assert.Equal((RunState.Done, 9, false), (r.State, r.Done, r.Stopped));
        Assert.True(r.RestorePoint!.Made);
        Assert.Empty(RestoreRuns.Unfinished(Paths));
    }

    [Fact]
    public void Pause_then_stop_leaves_the_run_pending_and_continue_finishes_it_without_redoing_anything()
    {
        var target = new FakeTargetSystem();
        var first = new RestoreRun(Options(target, AllPhases(), Scrambled) with { Control = new PauseAfter(3, continueAfter: false) }).Run();
        Assert.Equal((RunState.Pending, true, 3), (first.State, first.Stopped, first.Done));
        var pending = Assert.Single(RestoreRuns.Unfinished(Paths));
        Assert.Equal(first.RunId, pending.RunId);

        _log.Clear();
        var again = new RestoreRun(Options(target, AllPhases(), selected: null) with { RunId = pending.RunId }).Run();

        Assert.Equal(RunState.Done, again.State);
        Assert.Equal(9, again.Done);
        Assert.Equal(["files:doc", "settings:wallpaper", "settings:mouse", "shortcuts:vlc", "besteffort:pins", "checklist:wipe"], _log);   // no second restore point
        Assert.Empty(RestoreRuns.Unfinished(Paths));
    }

    [Fact]
    public void Pause_then_continue_goes_on()
    {
        var r = new RestoreRun(Options(new FakeTargetSystem(), AllPhases(), Scrambled) with { Control = new PauseAfter(2, continueAfter: true) }).Run();
        Assert.Equal((RunState.Done, 9), (r.State, r.Done));
    }

    [Fact]
    public void Cancel_leaves_the_run_pending_and_undo_returns_the_PC_as_it_was()
    {
        var target = new FakeTargetSystem().PlantFile(@"C:\Users\bob\letter.txt", [1]);
        var before = target.Snapshot();
        using var cts = new CancellationTokenSource();
        var items = AllPhases();
        ((StepItem)items.Single(i => i.Id == "files")).During = _ => cts.Cancel();
        var r = new RestoreRun(Options(target, items, Scrambled)).Run(cts.Token);
        Assert.Equal((RunState.Pending, true), (r.State, r.Stopped));
        Assert.False(before.Same(target.Snapshot()));

        var undo = RestoreRuns.Undo(Paths, r.RunId, target, new UndoServices());

        Assert.True(undo.Complete);
        Assert.Empty(before.Diff(target.Snapshot()));
        Assert.Empty(RestoreRuns.Unfinished(Paths));
        Assert.Equal(RunState.Undone, Assert.Single(RestoreRuns.All(Paths)).State);
        Assert.False(Directory.Exists(Paths.UndoFolder(r.RunId)));
    }

    [Fact]
    public void A_crash_mid_action_leaves_the_run_pending_and_continue_rolls_the_half_action_back_first()
    {
        var target = new FakeTargetSystem();
        var items = AllPhases();
        var files = (StepItem)items.Single(i => i.Id == "files");
        files.Crash = _ => true;
        Assert.Throws<PowerLoss>(() => new RestoreRun(Options(target, items, Scrambled)).Run());
        var pending = Assert.Single(RestoreRuns.Unfinished(Paths));

        files.Crash = _ => false;
        var r = new RestoreRun(Options(target, items, null) with { RunId = pending.RunId }).Run();

        Assert.Equal((RunState.Done, 9), (r.State, r.Done));
        Assert.False(target.FileExists(files.Half("doc")));                       // the half-done attempt was taken back
        var clean = new FakeTargetSystem();
        _log.Clear();
        new RestoreRun(Options(clean, AllPhases(), Scrambled) with { Paths = RestorePaths.Under(Path.Combine(_dir.FullName, "clean")) }).Run();
        Assert.Empty(clean.Snapshot().Diff(target.Snapshot()));                  // the same PC as a run that never crashed
    }

    [Fact]
    public void Retry_failed_runs_only_the_failed_actions_again()
    {
        var target = new FakeTargetSystem();
        var apps = new StepItem("apps", RestorePhase.Apps, _log) { Fail = k => k == "vlc" };
        var settings = new StepItem("settings", RestorePhase.Settings, _log);
        var first = new RestoreRun(Options(target, [apps, settings], [A("apps", "vlc"), A("apps", "7zip"), A("settings", "mouse")])).Run();
        Assert.Equal((RunState.Done, 2, 1), (first.State, first.Done, first.Failed));
        Assert.Equal("the vendor's server did not answer", first.Actions.Single(a => a.Key == "vlc").Note);

        _log.Clear();
        apps.Fail = _ => false;
        var retry = new RestoreRun(Options(target, [apps, settings], null) with { RunId = first.RunId, RetryFailed = true }).Run();

        Assert.Equal(["apps:vlc"], _log);
        Assert.Equal((3, 0), (retry.Done, retry.Failed));
        Assert.False(target.FileExists(apps.Half("vlc")));                        // the failed attempt was taken back first
        var undo = RestoreRuns.Undo(Paths, first.RunId, target, new UndoServices());
        Assert.True(undo.Complete);
        Assert.Empty(new FakeTargetSystem().Snapshot().Diff(target.Snapshot()));
    }

    [Fact]
    public void A_later_run_on_the_same_backup_skips_what_is_done_unless_that_run_was_undone()
    {
        var target = new FakeTargetSystem();
        var apps = new StepItem("apps", RestorePhase.Apps, _log);
        var first = new RestoreRun(Options(target, [apps], [A("apps", "vlc")])).Run();
        _log.Clear();

        var second = new RestoreRun(Options(target, [apps], [A("apps", "vlc"), A("apps", "7zip")]) with { RestorePoints = null }).Run();
        Assert.Contains("journal only", second.RestorePoint!.Message, StringComparison.Ordinal);
        Assert.Equal(["apps:7zip"], _log);
        Assert.Equal(RestoreRun.DoneEarlier, second.Actions.Single(a => a.Key == "vlc").Note);

        RestoreRuns.Undo(Paths, first.RunId, target, new UndoServices());
        _log.Clear();
        new RestoreRun(Options(target, [apps], [A("apps", "vlc")]) with { RestorePoints = null }).Run();
        Assert.Equal(["apps:vlc"], _log);
    }

    [Fact]
    public void Retrying_an_action_keeps_what_later_actions_wrote_into_the_key_and_folder_it_made()
    {
        var target = new FakeTargetSystem();
        var first = new StepItem("contoso", RestorePhase.Apps, _log) { WritesValue = true, Fail = _ => true };
        var later = new StepItem("contoso-settings", RestorePhase.Settings, _log) { WritesValue = true };
        var r = new RestoreRun(Options(target, [first, later], [A("contoso", "app"), A("contoso-settings", "colours")])).Run();
        Assert.Equal((1, 1), (r.Done, r.Failed));

        first.Fail = _ => false;
        new RestoreRun(Options(target, [first, later], null) with { RunId = r.RunId, RetryFailed = true }).Run();

        Assert.NotNull(target.GetValue(RegistryRoot.User, StepItem.Key, "contoso-settings:colours"));     // not lost with the retried action's key
        Assert.NotNull(target.GetValue(RegistryRoot.User, StepItem.Key, "contoso:app"));
        Assert.True(RestoreRuns.Undo(Paths, r.RunId, target, new UndoServices()).Complete);
        Assert.Empty(new FakeTargetSystem().Snapshot().Diff(target.Snapshot()));
    }

    [Fact]
    public void Pre_scan_findings_are_applied_before_any_item_and_never_restored()
    {
        var backup = new FakeBackupReader().AddFile(@"users\bob\Downloads\eicar.txt", "X5O!P"u8.ToArray());
        var scan = new PreScanResult(PreScanState.Findings,
            [new DefenderFinding("Virus:DOS/EICAR_Test_File", Path.Combine(backup.ScanRoot, @"files\users\bob\Downloads\eicar.txt"))], "found");
        var files = new StepItem("files", RestorePhase.Files, _log);
        var r = new RestoreRun(Options(new FakeTargetSystem(), [files], [A("files", @"users\bob\Downloads\eicar.txt"), A("files", "doc")])
            with { Context = new RestoreContext(backup, new FakeTargetSystem()), Scan = scan }).Run();
        Assert.Equal(["restore point", "files:doc"], _log);
        Assert.Equal(RestoreRun.BlockedByDefender, r.Actions.Single(a => a.Key.EndsWith("eicar.txt", StringComparison.Ordinal)).Note);
    }

    sealed class AdminOnly : IAdminOwnership
    {
        public bool IsAdminOnly(string path) => true;
    }

    [Fact]
    public void The_sign_in_task_is_made_before_any_item_kept_while_the_run_is_pending_and_removed_when_it_is_done()
    {
        var tasks = new SignInTaskTests.FakeTasks();
        var exe = Path.Combine(_dir.FullName, "usb", SignInTask.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        Directory.CreateDirectory(Paths.BinFolder);
        var signIn = new SignInOptions(tasks, exe, PairedIsAdmin: true) { Ownership = new AdminOnly() };
        var items = AllPhases();
        bool taskBeforeApps = false;
        ((StepItem)items.Single(i => i.Id == "apps")).During = _ => taskBeforeApps |= tasks.Exists(SignInTask.TaskName);

        var first = new RestoreRun(Options(new FakeTargetSystem(), items, Scrambled) with { SignIn = signIn, Control = new PauseAfter(1, continueAfter: false) }).Run();
        Assert.True(first.SignIn!.Made, first.SignIn.Why);
        Assert.True(taskBeforeApps);
        Assert.Equal(RunState.Pending, first.State);                                // a restart now: the task reopens PCPorter
        Assert.Contains($"--resume {first.RunId}", tasks.Tasks[SignInTask.TaskName].Xml, StringComparison.Ordinal);

        var again = new RestoreRun(Options(new FakeTargetSystem(), items, null) with { RunId = first.RunId, SignIn = signIn }).Run();
        Assert.Null(again.SignIn);                                                  // not made twice
        Assert.Equal(RunState.Done, again.State);
        Assert.Empty(tasks.Tasks);
        Assert.Empty(Directory.GetFiles(Paths.BinFolder));
    }

    [Fact]
    public void Undo_of_a_run_hands_each_item_its_own_record_after_its_changes_are_taken_back()
    {
        var target = new FakeTargetSystem();
        var before = target.Snapshot();
        var printers = new StepItem("printers", RestorePhase.Settings, _log) { CallerStep = true };
        var r = new RestoreRun(Options(target, [printers], [A("printers", "hp"), A("printers", "canon")])).Run();
        _log.Clear();

        var undo = RestoreRuns.Undo(Paths, r.RunId, target, new UndoServices { Items = [printers], Context = new RestoreContext(Backup, target) });

        Assert.True(undo.Complete);
        Assert.Equal(["undo printers:canon", "undo printers:hp"], _log);           // reverse order
        Assert.Empty(before.Diff(target.Snapshot()));
    }
}
