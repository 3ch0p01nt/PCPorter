using System.Text;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>
/// Task 4.7 (plan 7.6): guided browser imports. Bookmarks into the paired profile with the browser's own import page
/// opened unelevated (a caller operation); passwords through a temporary CSV in a private folder of this PC, gone
/// afterwards on every path (done, skipped, failed, cancelled, a crash's leftover); the password-manager option;
/// nothing for another account; never on the backup drive; the old drive's password export never copied as a file.
/// </summary>
public sealed class BrowsersRestoreTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001", Bob = "S-1-5-21-9-9-9-1001", Profile = @"C:\Users\dennis";
    const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    const string Csv = @"secrets\browsers\bob\Chrome Passwords.csv";
    const string Secret = "Canary-Password-5501";
    static readonly byte[] CsvBytes = Encoding.UTF8.GetBytes("name,url,username,password\r\nbank,https://bank.example/,bob," + Secret + "\r\n");
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-browsers-restore");
    readonly FakeBackupReader _backup = new FakeBackupReader().AddUser(Bob, "bob");
    string ImportRoot => Path.Combine(_dir.FullName, "localappdata", "PCPorter", "import");

    public BrowsersRestoreTests()
    {
        var b = new BrowserProfileExport("bob", "Google Chrome", "Default", @"browsers\bob\bookmarks-Google-Chrome-Default.html", 2, [], "chrome://settings/importData");
        _backup.AddStored(b.BookmarksFile!, Encoding.UTF8.GetBytes("<!DOCTYPE NETSCAPE-Bookmark-file-1>\n<DL><p><DT><A HREF=\"https://example.com/\">x</A></DL>"));
        _backup.AddStored(Csv, CsvBytes);
        _backup.AddPayload(BrowsersItem.ItemId, BrowsersItem.PayloadKey, ItemJson.Write(new BrowsersPayload([b], [new PasswordExportFile("bob", "Chrome or Edge", Csv)], [])));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>The owner at the screen: answers each step, and checks the temporary file while the step is open.</summary>
    sealed class Owner(Func<GuidedStep, bool> answer) : IGuidedSteps
    {
        public List<GuidedStep> Steps { get; } = [];
        public List<(bool Exists, string? Content, bool Private)> Seen { get; } = [];
        public bool WaitUntilDone(GuidedStep step, CancellationToken ct)
        {
            Steps.Add(step);
            if (step.File is { } f && f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                Seen.Add((File.Exists(f), File.Exists(f) ? File.ReadAllText(f) : null, PasswordImports.IsPrivate(Path.GetDirectoryName(f)!)));
            return answer(step);
        }
    }

    FakeTargetSystem NewPc(bool callerIsUser = true) => new FakeTargetSystem(Me, callerIsUser)
        .PlantValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe", "", TargetValue.String(Chrome))
        .PlantFile(Chrome, [0x4D, 0x5A]);

    RestoreContext Context(ITargetSystem target) =>
        new(_backup, target) { Pairs = UserPairing.Default(_backup, [new NewPcAccount(Me, "dennis", Profile)], target) };

    BrowsersItem Item(IGuidedSteps owner, string? root = null) => new() { Guide = owner, Imports = new PasswordImports(root ?? ImportRoot) };

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    RestoreRunResult Run(ITargetSystem target, BrowsersItem item, Func<RestoreAction, bool> pick, out RestorePaths paths, CancellationToken ct = default)
    {
        paths = RestorePaths.Under(Path.Combine(_dir.FullName, "pc" + Guid.NewGuid().ToString("N")[..6]));
        var context = Context(target);
        return new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [item], Selected = item.Preview(context, default).Where(pick).ToList(), Paths = paths, WriterPrivilege = () => new NoPrivilege(),
        }).Run(ct);
    }

    static bool Passwords(RestoreAction a) => a.Key.StartsWith("passwords:", StringComparison.Ordinal);

    IReadOnlyList<string> LeftInImportRoot() => Directory.Exists(ImportRoot) ? Directory.GetFiles(ImportRoot, "*", SearchOption.AllDirectories) : [];

    static string Ops(FakeTargetSystem t) => string.Join("; ", t.CallerOperations.Select(o => o.Name + " " + string.Join(" ", o.Args)));

    [Fact]
    public void Bookmarks_go_into_the_profile_the_import_page_opens_unelevated_and_undo_removes_the_file()
    {
        var target = NewPc();
        var before = target.Snapshot();
        var owner = new Owner(_ => true);
        var r = Run(target, Item(owner), a => a.Key.StartsWith("bookmarks:", StringComparison.Ordinal), out var paths);

        Assert.Equal(ActionStatus.Done, r.Actions.Single().Status);
        var file = Profile + @"\" + BrowsersItem.BookmarksFolder + @"\bookmarks-Google-Chrome-Default.html";
        Assert.StartsWith("<!DOCTYPE NETSCAPE", Encoding.UTF8.GetString(target.Content(file)!), StringComparison.Ordinal);
        Assert.Equal($"open-browser {Chrome} chrome://settings/importData", Ops(target));
        Assert.Equal(file, Assert.Single(owner.Steps).File);

        var undo = RestoreRuns.Undo(paths, r.RunId, target, new UndoServices());
        Assert.True(undo.Complete);
        Assert.Empty(target.Snapshot().Diff(before));
    }

    [Fact]
    public void A_password_export_lives_only_in_a_private_temporary_folder_while_the_owner_imports_it()
    {
        var target = NewPc();
        var owner = new Owner(_ => true);
        var r = Run(target, Item(owner), Passwords, out var paths);

        Assert.Equal(ActionStatus.Done, r.Actions.Single().Status);
        var (exists, content, isPrivate) = Assert.Single(owner.Seen);
        Assert.True(exists);
        Assert.Contains(Secret, content, StringComparison.Ordinal);
        Assert.True(isPrivate);
        Assert.StartsWith(ImportRoot, owner.Steps.Single().File, StringComparison.OrdinalIgnoreCase);
        Assert.Equal($"open-browser {Chrome} chrome://password-manager/settings", Ops(target));
        Assert.Empty(LeftInImportRoot());
        // Never on the new PC's target, in the journal or in the undo store.
        Assert.DoesNotContain(target.Snapshot().Lines, l => l.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes(Secret)), StringComparison.Ordinal));
        foreach (var f in Directory.GetFiles(paths.RunsRoot, "*", SearchOption.AllDirectories).Concat(Directory.Exists(paths.UndoRoot) ? Directory.GetFiles(paths.UndoRoot, "*", SearchOption.AllDirectories) : []))
            Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(File.ReadAllBytes(f)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_temporary_file_is_gone_when_the_owner_skips_when_the_page_fails_and_when_the_run_is_cancelled()
    {
        // Skipped: the step fails (so Retry offers it again), the file is gone.
        var skipped = Run(NewPc(), Item(new Owner(_ => false)), Passwords, out _);
        Assert.Equal(ActionStatus.Failed, skipped.Actions.Single().Status);
        Assert.Contains("deleted", skipped.Actions.Single().Note, StringComparison.Ordinal);
        Assert.Empty(LeftInImportRoot());

        // The owner's side fails (an I/O error while the step is open).
        var failing = Run(NewPc(), Item(new Owner(_ => throw new IOException("the screen went away"))), Passwords, out _);
        Assert.Equal(ActionStatus.Failed, failing.Actions.Single().Status);
        Assert.Empty(LeftInImportRoot());

        // Cancelled while the owner looks at the page: the run stays pending, the file is gone.
        using var cts = new CancellationTokenSource();
        var cancelled = Run(NewPc(), Item(new Owner(_ => { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); return true; })), Passwords, out _, cts.Token);
        Assert.True(cancelled.Stopped);
        Assert.Empty(LeftInImportRoot());

        // A crash or power cut left one behind: the next import sweeps it first.
        var leftover = Path.Combine(ImportRoot, "0123456789abcdef0123456789abcdef", "Chrome Passwords.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        File.WriteAllBytes(leftover, CsvBytes);
        var owner = new Owner(_ => true);
        Run(NewPc(), Item(owner), Passwords, out _);
        Assert.False(File.Exists(leftover));
        Assert.Empty(LeftInImportRoot());
    }

    [Theory]
    [InlineData(PasswordTargets.Bitwarden, "open-web-page https://vault.bitwarden.com/#/tools/import")]
    [InlineData(PasswordTargets.KeePassXC, "")]
    [InlineData(PasswordTargets.OnePassword, "")]
    public void The_password_manager_option_opens_its_page_or_says_where_to_import(string into, string ops)
    {
        var target = NewPc();
        var owner = new Owner(_ => true);
        var item = Item(owner);
        var context = Context(target);
        var step = item.Preview(context, default).Single(Passwords);
        var chosen = step with { Json = ItemJson.Write(ItemJson.Read<PasswordStep>(step.Json) with { Into = into }) };
        var result = item.Restore(context, chosen, default);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(ops, Ops(target));
        Assert.Contains(owner.Steps.Single().File!, owner.Steps.Single().Instructions, StringComparison.Ordinal);
        Assert.Empty(LeftInImportRoot());
    }

    [Fact]
    public void Another_account_s_browsers_wait_for_Finish_my_move_and_nothing_is_written()
    {
        var target = NewPc(callerIsUser: false);
        var item = Item(new Owner(_ => true));
        var steps = item.Preview(Context(target), default).Where(a => !a.Key.StartsWith("extensions:", StringComparison.Ordinal)).ToList();
        Assert.All(steps, a => Assert.True(a.Locked && a.Reason!.Contains("Finish my move", StringComparison.Ordinal), a.Key));
        foreach (var a in steps) Assert.False(item.Restore(Context(target), a, default).Ok);
        Assert.Empty(target.Writes);
        Assert.Empty(LeftInImportRoot());
    }

    [Fact]
    public void The_temporary_folder_is_never_on_the_backup_drive()
    {
        var onBackup = new FakeBackupReader(_dir.FullName).AddUser(Bob, "bob");
        onBackup.AddStored(Csv, CsvBytes);
        onBackup.AddPayload(BrowsersItem.ItemId, BrowsersItem.PayloadKey, _backup.Payload(BrowsersItem.ItemId, BrowsersItem.PayloadKey)!);
        var target = NewPc();
        var context = new RestoreContext(onBackup, target) { Pairs = UserPairing.Default(onBackup, [new NewPcAccount(Me, "dennis", Profile)], target) };
        var item = Item(new Owner(_ => true), Path.Combine(_dir.FullName, "import"));
        var r = item.Restore(context, item.Preview(context, default).Single(Passwords), default);
        Assert.False(r.Ok);
        Assert.Contains("backup drive", r.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir.FullName, "import")));
    }

    [Fact]
    public void A_password_export_found_on_an_old_drive_is_imported_never_copied_as_a_file()
    {
        var drive = new FakeBackupReader().AddUser(Bob, "bob");
        drive.AddFile(@"users\bob\Downloads\Edge Passwords.csv", CsvBytes, itemId: MigrationIds.Secrets);
        drive.AddPayload(MigrationIds.Secrets, SecretsItem.PayloadKey, ItemJson.Write(new SecretsPayload(true, [], [], [], [], [], [])));
        var target = NewPc();
        var context = new RestoreContext(drive, target) { Pairs = UserPairing.Default(drive, [new NewPcAccount(Me, "dennis", Profile)], target) };

        var asFile = new SecretsItem().Preview(context, default).Single(a => a.Key.EndsWith("Edge Passwords.csv", StringComparison.Ordinal));
        Assert.True(asFile.Locked);
        Assert.False(new SecretsItem().Restore(context, asFile with { Locked = false }, default).Ok);                // not even when forced

        var owner = new Owner(_ => true);
        var item = Item(owner);
        var step = item.Preview(context, default).Single(Passwords);
        Assert.Contains("Chrome or Edge", step.Label, StringComparison.Ordinal);
        Assert.True(item.Restore(context, step, default).Ok);
        Assert.Contains(Secret, owner.Seen.Single().Content, StringComparison.Ordinal);
        Assert.DoesNotContain(target.Writes, w => w.Kind == TargetOpKind.File);
        Assert.Empty(LeftInImportRoot());
    }
}
