using PCPorter.Collectors;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.4h: startup apps and non-Microsoft scheduled tasks only for programs on the new PC, never flagged ones or
/// ones with a masked password, unsigned ones turned off; other users' left for Finish my move; tasks for the
/// signed-in user, removed by undo; the same registry writes whoever runs PCPorter.
/// </summary>
public sealed class StartupRestoreTests : IDisposable
{
    const string Sync = @"C:\Program Files\Sync\sync.exe", Tool = @"C:\Program Files\Tool\tool.exe", Gone = @"C:\Program Files\Gone\gone.exe";
    const string TaskXml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Settings><Enabled>true</Enabled></Settings><Actions><Exec><Command>C:\\Program Files\\Tool\\tool.exe</Command></Exec></Actions></Task>";
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    sealed class FakeTasks : ITaskScheduler
    {
        public Dictionary<string, (string Xml, string User)> Tasks { get; } = [];
        public bool Exists(string name) => Tasks.ContainsKey(name);
        public void Register(string name, string xml, string userSid) => Tasks[name] = (xml, userSid);
        public void Delete(string name) => Tasks.Remove(name);
    }

    static StartupEntry App(string name, string? user, string program, bool unsigned = false, string? flagged = null, string? command = null, bool disabled = false) =>
        new(user, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", name, command ?? $"\"{program}\" /background", program, unsigned ? null : "Maker",
            unsigned ? SignatureStatus.Unsigned : SignatureStatus.Valid, unsigned, disabled, flagged);

    static ScheduledTaskEntry Task(string path, string program, bool unsigned = false, string? definition = TaskXml, string? flagged = null) =>
        new(path, program, program, null, unsigned ? SignatureStatus.Unsigned : SignatureStatus.Valid, unsigned, false, false, definition, flagged);

    void Startup() => _h.Payload("startup", ItemJson.Write(new StartupPayload(
    [
        App("Sync", "bob", Sync),
        App("Tool", "bob", Tool, unsigned: true),
        App("Gone", "bob", Gone),
        App("Miner", "bob", Tool, flagged: "Runs from a temporary folder."),
        App("Secret", "bob", Tool, command: "tool.exe --password ***"),
        App("Everyone", null, Sync),
        App("Anns", "ann", Sync),
    ],
    [
        Task(@"\Maker\Update", Tool),
        Task(@"\Maker\Unsigned", Tool, unsigned: true),
        Task(@"\Gone\Task", Gone),
        Task(@"\Microsoft\Windows\Evil", Tool),
        Task(@"\Maker\Secret", Tool, definition: null),
    ], [])));

    static FakeTargetSystem NewPc(bool callerIsUser = true) => new FakeTargetSystem(Me, callerIsUser).PlantFile(Sync, [1]).PlantFile(Tool, [1]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_installed_unflagged_entries_come_back_unsigned_ones_turned_off_the_same_whoever_runs_PCPorter(bool callerIsUser)
    {
        Startup();
        var fake = NewPc(callerIsUser);
        var tasks = new FakeTasks();
        var before = fake.Snapshot();
        var ran = _h.Run(fake, new SettingsItem(restoreTools: new SettingsRestoreTools(Tasks: tasks)));
        Assert.Equal(0, ran.Result.Failed);

        Assert.Equal($"\"{Sync}\" /background", TextOf(fake, StartupRestore.RunKey, "Sync"));
        Assert.NotNull(fake.GetValue(RegistryRoot.User, StartupRestore.RunKey, "Tool"));
        Assert.Equal(3, fake.GetValue(RegistryRoot.User, StartupRestore.ApprovedKey, "Tool")!.Data[0]);       // turned off until reviewed
        Assert.Null(fake.GetValue(RegistryRoot.User, StartupRestore.ApprovedKey, "Sync"));
        foreach (var missing in new[] { "Gone", "Miner", "Secret", "Anns" }) Assert.Null(fake.GetValue(RegistryRoot.User, StartupRestore.RunKey, missing));
        Assert.NotNull(fake.GetValue(RegistryRoot.User, StartupRestore.RunKey, "Everyone"));
        var note = ran.Action("startup").Note!;
        Assert.Contains("Finish my move", note, StringComparison.Ordinal);
        Assert.Contains("flagged", note, StringComparison.Ordinal);
        Assert.Contains("not on this PC", note, StringComparison.Ordinal);

        Assert.Equal([@"\Maker\Unsigned", @"\Maker\Update"], tasks.Tasks.Keys.Order(StringComparer.Ordinal));
        Assert.All(tasks.Tasks.Values, t => Assert.Equal(Me, t.User));
        Assert.Contains("<Enabled>false</Enabled>", tasks.Tasks[@"\Maker\Unsigned"].Xml, StringComparison.Ordinal);
        Assert.Contains("<Enabled>true</Enabled>", tasks.Tasks[@"\Maker\Update"].Xml, StringComparison.Ordinal);
        Assert.DoesNotContain(fake.Writes, w => w.Target.StartsWith("Machine", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);

        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(tasks.Tasks);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void An_existing_task_or_startup_entry_is_left_as_it_is()
    {
        Startup();
        var fake = NewPc().PlantValue(RegistryRoot.User, StartupRestore.RunKey, "Sync", TargetValue.String("mine"));
        var tasks = new FakeTasks();
        tasks.Register(@"\Maker\Update", "<Task/>", "S-1-5-18");
        var ran = _h.Run(fake, new SettingsItem(restoreTools: new SettingsRestoreTools(Tasks: tasks)));
        Assert.Equal("mine", TextOf(fake, StartupRestore.RunKey, "Sync"));
        Assert.Equal("<Task/>", tasks.Tasks[@"\Maker\Update"].Xml);
        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Equal("<Task/>", tasks.Tasks[@"\Maker\Update"].Xml);                     // undo removes only what the run made
    }

    [Theory]
    [InlineData(@"\Maker\Update", true)]
    [InlineData(@"\Update", true)]
    [InlineData(@"\Microsoft\Windows\Defrag", false)]
    [InlineData(@"\Maker\..\Microsoft\x", false)]
    [InlineData(@"Maker\Update", false)]
    [InlineData(@"\Maker\Up|date", false)]
    public void Only_plain_non_Microsoft_task_names_are_made(string path, bool ok) => Assert.Equal(ok, StartupRestore.IsTaskPath(path));

    [Fact]
    public void On_the_redirected_target_startup_apps_are_restored_and_undone()
    {
        Startup();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        real.WriteFile(Sync, new MemoryStream([1]));
        real.WriteFile(Tool, new MemoryStream([1]));
        var before = real.SnapshotLines();
        var tasks = new FakeTasks();
        var ran = _h.Run(real, new SettingsItem(restoreTools: new SettingsRestoreTools(Tasks: tasks)));
        Assert.Equal($"\"{Sync}\" /background", TextOf(real, StartupRestore.RunKey, "Sync"));
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
