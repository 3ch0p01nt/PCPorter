using System.Security.Cryptography;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 4.1: the files item's restore through the run: the pairing (the main user into the signed-in account's real
/// folders, another old user into a folder, another account's files left for Finish my move), other drives on the same
/// letter when it exists, the old PC's file times, and opted-in quarantined programs only with an allowed verdict.
/// On the fake and on the redirected real target; undo is byte-identical on both.
/// </summary>
public sealed class FilesRestoreTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    const string Bob = "S-1-5-21-9-9-9-1001", Ann = "S-1-5-21-9-9-9-1002";
    static readonly DateTime Created = new(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc), Modified = new(2024, 3, 2, 1, 0, 59, DateTimeKind.Utc);
    static readonly byte[] Tool = [(byte)'M', (byte)'Z', 1, 2, 3, 4];
    static readonly string ToolSha = Convert.ToHexStringLower(SHA256.HashData(Tool));
    const string ToolSource = @"C:\Users\bob\Tools\signed-tool.exe";

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-files-restore");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static QuarantineRow ToolRow => new(ToolSource, Tool.Length, ToolSha, "extension", "valid", "CN=Example Tools", OptedIn: true);

    static FakeBackupReader Backup() => new FakeBackupReader()
        .AddUser(Bob, "bob").AddUser(Ann, "ann")
        .AddFile(@"users\bob\Documents\letter.txt", "dear ann, a long letter"u8.ToArray(), modifiedUtc: Modified)
        .AddFile(@"users\ann\Documents\diary.txt", "ann's"u8.ToArray())
        .AddFile(@"drives\D\Photos\beach.jpg", [1, 2, 3])
        .AddRow(new BackupEntry(MigrationIds.Files, @"users\bob\Tools\signed-tool.exe", ToolSource, EntryKind.File, Tool.Length,
            new FileTimes(Created, Modified, Modified), FileAttributes.Archive) { Status = EntryStatus.Skipped, Error = Copier.QuarantinePrefix + "A program." })
        .AddQuarantine(ToolRow, content: Tool);

    RestoreContext Context(IBackupReader backup, ITargetSystem target, IReadOnlyList<OptInVerdict>? optIns = null) =>
        new(backup, target) { Pairs = UserPairing.Default(backup, [new NewPcAccount(Me, "dennis", @"C:\Users\dennis")], target), OptIns = optIns ?? [] };

    RestoreRunResult Run(RestoreContext context, Func<RestoreAction, bool>? pick = null)
    {
        var files = new FilesItem();
        var selected = files.Preview(context, default).Where(pick ?? (a => a.Selected)).ToList();
        return new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [files], Selected = selected, Paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc")),
            WriterPrivilege = () => new NoPrivilege(),
        }).Run();
    }

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    static OptInVerdict Verdict(bool allowed, string why = "Signed, not revoked, and Defender found nothing.") => new(ToolRow, allowed, why);

    [Fact]
    public void Each_old_user_goes_where_the_pairing_says_and_other_drives_go_to_their_letter_when_it_exists()
    {
        var fake = new FakeTargetSystem(Me).PlantDrive('D');
        var context = Context(Backup(), fake);
        var r = Run(context);

        Assert.Equal(RunState.Done, r.State);
        Assert.Equal(0, r.Failed);
        Assert.NotNull(fake.Content(@"C:\Users\dennis\Documents\letter.txt"));                   // bob: the main user, paired
        Assert.Equal("ann's"u8.ToArray(), fake.Content(@"C:\Users\dennis\From old PC\ann\Documents\diary.txt"));   // ann: into a folder
        Assert.Equal([1, 2, 3], fake.Content(@"D:\Photos\beach.jpg"));
        Assert.Null(fake.Content(@"C:\From old PC\D\Photos\beach.jpg"));
    }

    [Fact]
    public void Another_drive_s_data_goes_under_From_old_PC_when_this_PC_has_no_such_drive()
    {
        var fake = new FakeTargetSystem(Me);
        Run(Context(Backup(), fake));
        Assert.Equal([1, 2, 3], fake.Content(@"C:\From old PC\D\Photos\beach.jpg"));
    }

    [Fact]
    public void A_restored_file_keeps_the_old_PC_s_dates()
    {
        var fake = new FakeTargetSystem(Me);
        Run(Context(Backup(), fake));
        var times = fake.TimesOf(@"C:\Users\dennis\Documents\letter.txt");
        Assert.Equal((Modified, Modified), times);           // AddFile gives a row the same three times
    }

    [Fact]
    public void An_opted_in_program_with_an_allowed_verdict_is_restored_with_its_owner_and_dates()
    {
        var fake = new FakeTargetSystem(Me);
        var context = Context(Backup(), fake, [Verdict(true)]);
        var step = new FilesItem().Preview(context, default).Single(a => a.Key == FilesItem.QuarantineKey + ToolSource);
        Assert.True(step is { Selected: true, Locked: false });

        var r = Run(context);
        Assert.Equal(0, r.Failed);
        Assert.Equal(Tool, fake.Content(@"C:\Users\dennis\Tools\signed-tool.exe"));
        Assert.Equal(Me, fake.OwnerOf(@"C:\Users\dennis\Tools\signed-tool.exe"));
        Assert.Equal((Created, Modified), fake.TimesOf(@"C:\Users\dennis\Tools\signed-tool.exe"));
    }

    [Fact]
    public void An_opted_in_program_without_a_verdict_or_with_a_refused_one_is_never_written()
    {
        foreach (var optIns in new[] { Array.Empty<OptInVerdict>(), [Verdict(false, "Its signature does not hold any more: a certificate in its chain was revoked.")] })
        {
            var fake = new FakeTargetSystem(Me);
            var context = Context(Backup(), fake, optIns);
            var step = new FilesItem().Preview(context, default).Single(a => a.Key.StartsWith(FilesItem.QuarantineKey, StringComparison.Ordinal));
            Assert.True(step is { Selected: false, Locked: true });

            var r = Run(context, a => a.Key == step.Key);                       // even when forced into the run
            var action = Assert.Single(r.Actions);
            Assert.Equal(ActionStatus.Failed, action.Status);
            Assert.Contains(optIns.Length == 0 ? "missing" : "revoked", action.Note, StringComparison.Ordinal);
            Assert.Empty(fake.Writes);
        }
    }

    [Fact]
    public void An_opted_in_program_whose_bytes_changed_since_the_check_is_not_written()
    {
        var backup = new FakeBackupReader().AddUser(Bob, "bob")
            .AddRow(new BackupEntry(MigrationIds.Files, @"users\bob\Tools\signed-tool.exe", ToolSource, EntryKind.File, Tool.Length,
                new FileTimes(Created, Modified, Modified), FileAttributes.Archive) { Status = EntryStatus.Skipped })
            .AddQuarantine(ToolRow, content: [(byte)'M', (byte)'Z', 9, 9, 9, 9]);
        var fake = new FakeTargetSystem(Me);
        var r = Run(Context(backup, fake, [Verdict(true)]));
        Assert.Contains("changed", Assert.Single(r.Actions).Note, StringComparison.Ordinal);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void Undo_takes_back_files_owners_and_dates_byte_for_byte()
    {
        var fake = new FakeTargetSystem(Me).PlantDrive('D').PlantFile(@"C:\Users\dennis\Documents\letter.txt", "the new PC's letter"u8.ToArray());
        var before = fake.Snapshot();
        var context = Context(Backup(), fake, [Verdict(true)]);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
        var r = Run(context);
        Assert.Equal(0, r.Failed);
        Assert.Contains(fake.Snapshot().Lines, l => l.StartsWith("times ", StringComparison.Ordinal));
        Assert.NotNull(fake.Content(@"C:\Users\dennis\Documents\letter (old PC).txt"));

        var undo = RestoreRuns.Undo(paths, r.RunId, fake, new UndoServices { Items = [new FilesItem()], Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    // ---- the redirected real target ----

    [Fact]
    public void On_the_redirected_target_files_land_in_place_with_their_dates_and_undo_leaves_it_as_before()
    {
        var root = Path.Combine(_dir.FullName, "pc");
        using var real = RealTargetSystem.Redirected(root, Me);
        Directory.CreateDirectory(Path.Combine(root, "files", "D"));            // this PC has a D: drive
        var before = real.SnapshotLines();
        var context = Context(Backup(), real, [Verdict(true)]);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
        var r = Run(context);
        Assert.True(r.Failed == 0, string.Join("; ", r.Actions.Select(a => $"{a.Key}: {a.Note}")));

        var letter = Path.Combine(root, "files", "C", @"Users\dennis\Documents\letter.txt");
        Assert.Equal("dear ann, a long letter"u8.ToArray(), File.ReadAllBytes(letter));
        Assert.Equal(Modified, File.GetLastWriteTimeUtc(letter));
        var tool = Path.Combine(root, "files", "C", @"Users\dennis\Tools\signed-tool.exe");
        Assert.Equal((Created, Modified), (File.GetCreationTimeUtc(tool), File.GetLastWriteTimeUtc(tool)));
        Assert.True(File.Exists(Path.Combine(root, "files", "D", @"Photos\beach.jpg")));
        Assert.True(File.Exists(Path.Combine(root, "files", "C", @"Users\dennis\From old PC\ann\Documents\diary.txt")));

        var undo = RestoreRuns.Undo(paths, r.RunId, real, new UndoServices { Items = [new FilesItem()], Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Equal(before, real.SnapshotLines());
    }

    [Fact]
    public void Times_are_set_only_on_files_the_run_wrote_new()
    {
        var fake = new FakeTargetSystem(Me).PlantFile(@"C:\Users\dennis\mine.txt", [1]);
        using var journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "j"));
        var t = new JournalledTarget(fake, journal, new UndoStore(Path.Combine(_dir.FullName, "u")));
        Assert.Throws<TargetRefusedException>(() => t.SetFileTimes(@"C:\Users\dennis\mine.txt", Created, Modified));
        Assert.Throws<TargetRefusedException>(() => fake.SetFileTimes(@"C:\Users\dennis\mine.txt", DateTime.Now, Modified));      // local time
        Assert.Throws<TargetRefusedException>(() => fake.SetFileTimes(@"C:\Users\dennis\mine.txt", Created, new DateTime(1500, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Null(fake.TimesOf(@"C:\Users\dennis\mine.txt"));
    }
}
