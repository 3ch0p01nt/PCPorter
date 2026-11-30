using System.Security.AccessControl;
using System.Security.Principal;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.9: the file writer: owner = the paired account, the folder's own permissions, the Mark of the Web put back
/// (zone 3 or higher), conflicts (the same file: nothing; a different one: both kept as "name (old PC).ext"), all
/// journalled and undone.
/// </summary>
public sealed class RestoreFileWriterTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    const string Bob = "S-1-5-21-9-9-9-1001";
    static readonly byte[] Internet = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/tax.pdf\r\n"u8.ToArray();
    static readonly byte[] Intranet = "[ZoneTransfer]\r\nZoneId=1\r\n"u8.ToArray();

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-writer");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static FakeBackupReader Backup() => new FakeBackupReader()
        .AddUser(Bob, "bob")
        .AddFile(@"users\bob\Documents\letter.txt", "dear ann"u8.ToArray())
        .AddFile(@"users\bob\Downloads\tax.pdf", "%PDF"u8.ToArray(), sidecar: new FileMetadata("O:S-1-5-21-9-9-9-1001D:P(A;;FA;;;S-1-5-21-9-9-9-1001)", [new AltStream("Zone.Identifier", Internet.Length, Internet)]))
        .AddFile(@"users\bob\Downloads\intranet.pdf", "%PDF2"u8.ToArray(), sidecar: new FileMetadata(null, [new AltStream("Zone.Identifier", Intranet.Length, Intranet)]))
        .AddFile(@"drives\D\Photos\beach.jpg", [1, 2, 3]);

    sealed record Run(FakeTargetSystem Fake, JournalledTarget Target, RestoreContext Context, RestoreJournal Journal) : IDisposable
    {
        public void Dispose() => Journal.Dispose();
    }

    Run Start(FakeTargetSystem fake, IBackupReader? backup = null)
    {
        backup ??= Backup();
        var pairs = UserPairing.Default(backup, [new NewPcAccount(Me, "dennis", @"C:\Users\dennis")], fake);
        var journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run", Guid.NewGuid().ToString("N")));
        var target = new JournalledTarget(fake, journal, new UndoStore(Path.Combine(_dir.FullName, "undo")));
        return new Run(fake, target, new RestoreContext(backup, target) { Pairs = pairs }, journal);
    }

    static RestoreAction Step(RestoreContext context, string relPath) =>
        new FilesItem().Preview(context, default).Single(a => a.Key == relPath);

    [Fact]
    public void A_new_file_is_written_where_the_review_said_and_owned_by_the_paired_account()
    {
        using var run = Start(new FakeTargetSystem(Me));
        var r = RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Documents\letter.txt"), default);

        Assert.True(r.Ok, r.Error);
        Assert.Empty(r.Notes);
        Assert.Equal("dear ann"u8.ToArray(), run.Fake.Content(@"C:\Users\dennis\Documents\letter.txt"));
        Assert.Equal(Me, run.Fake.OwnerOf(@"C:\Users\dennis\Documents\letter.txt"));
    }

    [Fact]
    public void The_same_file_already_there_is_left_alone()
    {
        using var run = Start(new FakeTargetSystem(Me).PlantFile(@"C:\Users\dennis\Documents\letter.txt", "dear ann"u8.ToArray()));
        var action = Step(run.Context, @"users\bob\Documents\letter.txt");
        var r = RestoreFileWriter.Write(run.Context, action, default);
        Assert.True(r.Ok);
        Assert.Contains("Already on this PC", Assert.Single(r.Notes), StringComparison.Ordinal);
        Assert.Empty(run.Fake.Writes);
    }

    [Fact]
    public void A_different_file_already_there_is_kept_and_the_old_PC_s_copy_gets_its_own_name()
    {
        using var run = Start(new FakeTargetSystem(Me)
            .PlantFile(@"C:\Users\dennis\Documents\letter.txt", "dear bob"u8.ToArray())
            .PlantFile(@"C:\Users\dennis\Documents\letter (old PC).txt", "an older move"u8.ToArray()));
        var r = RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Documents\letter.txt"), default);

        Assert.True(r.Ok);
        Assert.Equal("dear bob"u8.ToArray(), run.Fake.Content(@"C:\Users\dennis\Documents\letter.txt"));
        Assert.Equal("an older move"u8.ToArray(), run.Fake.Content(@"C:\Users\dennis\Documents\letter (old PC).txt"));
        Assert.Equal("dear ann"u8.ToArray(), run.Fake.Content(@"C:\Users\dennis\Documents\letter (old PC 2).txt"));
        Assert.Contains("letter (old PC 2).txt", Assert.Single(r.Notes), StringComparison.Ordinal);
        Assert.Equal(["write", "set-owner", "set-times"], run.Fake.Writes.Select(w => w.Verb));
    }

    [Fact]
    public void The_mark_of_the_web_comes_back_for_internet_files_only_and_old_permissions_are_only_noted()
    {
        using var run = Start(new FakeTargetSystem(Me));
        var tax = RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Downloads\tax.pdf"), default);
        RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Downloads\intranet.pdf"), default);

        Assert.Equal(Internet, run.Fake.ZoneOf(@"C:\Users\dennis\Downloads\tax.pdf"));
        Assert.Null(run.Fake.ZoneOf(@"C:\Users\dennis\Downloads\intranet.pdf"));
        Assert.Contains(tax.Notes, n => n.Contains("own permissions", StringComparison.Ordinal));
    }

    [Fact]
    public void A_backup_made_before_format_3_still_gives_back_its_mark_of_the_web_from_its_meta_file()
    {
        // Backup speed F4 moved the sidecars into backup.db; backups made before keep them as meta\...\.json files.
        var old = new FakeBackupReader().AddUser(Bob, "bob")
            .AddFile(@"users\bob\Downloads\tax.pdf", "%PDF"u8.ToArray(), sidecar: new FileMetadata(null, [new AltStream("Zone.Identifier", Internet.Length, Internet)]), sidecarAsFile: true);
        using var run = Start(new FakeTargetSystem(Me), old);
        RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Downloads\tax.pdf"), default);
        Assert.Equal(Internet, run.Fake.ZoneOf(@"C:\Users\dennis\Downloads\tax.pdf"));
    }

    [Fact]
    public void A_damaged_sidecar_in_backup_db_is_left_out_and_the_file_is_still_restored()
    {
        var backup = new FakeBackupReader().AddUser(Bob, "bob")
            .AddFile(@"users\bob\Downloads\tax.pdf", "%PDF"u8.ToArray(), sidecar: new FileMetadata(null, [new AltStream("Zone.Identifier", Internet.Length, Internet)]));
        backup.SetSidecarBytes(backup.Entries().Single().Id, "{\"version\": 1, \"streams\": [null]}"u8.ToArray());
        using var run = Start(new FakeTargetSystem(Me), backup);
        var r = RestoreFileWriter.Write(run.Context, Step(run.Context, @"users\bob\Downloads\tax.pdf"), default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal("%PDF"u8.ToArray(), run.Fake.Content(@"C:\Users\dennis\Downloads\tax.pdf"));
        Assert.Null(run.Fake.ZoneOf(@"C:\Users\dennis\Downloads\tax.pdf"));
    }

    [Fact]
    public void Files_outside_a_user_s_profile_are_owned_by_the_signed_in_user()
    {
        using var run = Start(new FakeTargetSystem(Me));
        RestoreFileWriter.Write(run.Context, Step(run.Context, @"drives\D\Photos\beach.jpg"), default);
        Assert.Equal(Me, run.Fake.OwnerOf(@"C:\From old PC\D\Photos\beach.jpg"));
    }

    [Fact]
    public void A_destination_that_changed_since_the_review_is_not_written()
    {
        using var run = Start(new FakeTargetSystem(Me));
        var action = Step(run.Context, @"users\bob\Documents\letter.txt");
        var moved = action with { Json = action.Json.Replace(@"C:\\Users\\dennis", @"C:\\Windows", StringComparison.Ordinal) };
        var r = RestoreFileWriter.Write(run.Context, moved, default);
        Assert.False(r.Ok);
        Assert.Empty(run.Fake.Writes);
    }

    [Fact]
    public void Owner_and_mark_are_only_set_on_files_the_run_wrote()
    {
        using var run = Start(new FakeTargetSystem(Me).PlantFile(@"C:\Users\dennis\Documents\mine.txt", [1]));
        Assert.Throws<TargetRefusedException>(() => run.Target.SetOwner(@"C:\Users\dennis\Documents\mine.txt", Bob));
        Assert.Throws<TargetRefusedException>(() => run.Target.SetZoneIdentifier(@"C:\Users\dennis\Documents\mine.txt", Internet));
        Assert.Empty(run.Fake.Writes);
    }

    [Fact]
    public void Undo_takes_the_files_their_owners_and_marks_back()
    {
        var fake = new FakeTargetSystem(Me).PlantFile(@"C:\Users\dennis\Documents\letter.txt", "dear bob"u8.ToArray());
        var before = fake.Snapshot();
        using var run = Start(fake);
        foreach (var a in new FilesItem().Preview(run.Context, default).Where(a => a.Selected))
            Assert.True(RestoreFileWriter.Write(run.Context, a, default).Ok);
        Assert.Contains(fake.Snapshot().Lines, l => l.StartsWith("owner ", StringComparison.Ordinal));
        Assert.Contains(fake.Snapshot().Lines, l => l.StartsWith("zone ", StringComparison.Ordinal));

        Assert.True(RestoreUndo.Apply(run.Journal, run.Target.Undo, fake, new UndoServices()).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    // ---- the redirected real target: real files, owners and streams on NTFS ----

    static string MySid => WindowsIdentity.GetCurrent().User!.Value;

    [Fact]
    public void On_NTFS_the_owner_is_the_paired_account_the_permissions_are_inherited_and_the_mark_is_a_real_stream()
    {
        var root = Path.Combine(_dir.FullName, "pc");
        using var real = RealTargetSystem.Redirected(root, MySid);           // the paired account is this user: no privilege needed
        var backup = Backup();
        var pairs = UserPairing.Default(backup, [new NewPcAccount(MySid, "dennis", @"C:\Users\dennis")], real);
        using var journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run", "real"));
        var target = new JournalledTarget(real, journal, new UndoStore(Path.Combine(_dir.FullName, "undo")));
        var context = new RestoreContext(backup, target) { Pairs = pairs };

        var r = RestorePrivilege.OnWriterThread(RestorePrivilege.EnableOnThisThread,
            () => RestoreFileWriter.Write(context, Step(context, @"users\bob\Downloads\tax.pdf"), default));

        Assert.True(r.Ok, r.Error);
        Assert.DoesNotContain(r.Notes, n => n.StartsWith(RestoreFileWriter.OwnerNotSet, StringComparison.Ordinal));
        var file = new FileInfo(Path.Combine(root, "files", "C", @"Users\dennis\Downloads\tax.pdf"));
        var acl = file.GetAccessControl();
        Assert.Equal(MySid, acl.GetOwner(typeof(SecurityIdentifier))!.Value);
        Assert.All(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), rule => Assert.True(rule.IsInherited));
        Assert.Equal(Internet, File.ReadAllBytes(file.FullName + ":Zone.Identifier"));
    }

    [Fact]
    public void On_NTFS_without_SeRestorePrivilege_another_owner_is_refused_with_1307_and_the_file_is_still_restored()
    {
        var root = Path.Combine(_dir.FullName, "pc");
        using var real = RealTargetSystem.Redirected(root, "S-1-5-18");      // the paired account: one this user may not make an owner
        real.WriteFile(@"C:\Users\dennis\x.txt", new MemoryStream([1]));
        var e = Assert.Throws<InvalidOperationException>(() => real.SetOwner(@"C:\Users\dennis\x.txt", "S-1-5-18"));
        Assert.Contains("1307", e.Message, StringComparison.Ordinal);

        var backup = Backup();
        var pairs = UserPairing.Default(backup, [new NewPcAccount("S-1-5-18", "dennis", @"C:\Users\dennis")], real);
        using var journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run", "real"));
        var context = new RestoreContext(backup, new JournalledTarget(real, journal, new UndoStore(Path.Combine(_dir.FullName, "undo")))) { Pairs = pairs };
        var r = RestorePrivilege.OnWriterThread(RestorePrivilege.EnableOnThisThread,
            () => RestoreFileWriter.Write(context, Step(context, @"users\bob\Documents\letter.txt"), default));
        Assert.True(r.Ok);
        Assert.Contains(r.Notes, n => n.StartsWith(RestoreFileWriter.OwnerNotSet, StringComparison.Ordinal));
        Assert.Equal("dear ann"u8.ToArray(), File.ReadAllBytes(Path.Combine(root, "files", "C", @"Users\dennis\Documents\letter.txt")));
    }

    [Fact]
    public void The_privilege_lives_on_the_writer_thread_only_and_is_not_held_without_elevation()
    {
        var caller = Environment.CurrentManagedThreadId;
        var (thread, hasToken, held) = RestorePrivilege.OnWriterThread(() => new Nothing(), () =>
        {
            using var p = RestorePrivilege.EnableOnThisThread();
            return (Environment.CurrentManagedThreadId, RestorePrivilege.ThreadHasToken(), p.Held);
        });
        Assert.NotEqual(caller, thread);
        Assert.True(hasToken);                                                      // impersonating on that thread
        Assert.False(held);                                                         // 1300: a non-elevated token has no SeRestorePrivilege
        Assert.False(RestorePrivilege.ThreadHasToken());                            // never on the caller's thread

        bool after = true;
        RestorePrivilege.OnWriterThread(() => new Nothing(), () =>
        {
            using (RestorePrivilege.EnableOnThisThread()) { }
            after = RestorePrivilege.ThreadHasToken();
            return 0;
        });
        Assert.False(after);                                                        // reverted when disposed
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }
}
