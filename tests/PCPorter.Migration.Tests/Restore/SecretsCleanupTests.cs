using System.Text;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 4.9 (plan 7.8, hard rule 11): the secrets folder deletion step. After a real backup of the fixture (whose
/// secrets all hold the canary) and a restore into the redirected target that merges into a secret the new PC already
/// had (so its undo copy is a marked ".secret" one), plus a password export a crashed import left behind: the plan
/// shows what goes, the step deletes it, and a canary scan of the backup folder, the undo store, the temporary
/// folders and the journal finds nothing. Undo still works; the merged secret stays as the restore wrote it, as the
/// plan said.
/// </summary>
public sealed class SecretsCleanupTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    const string SshKey = @"C:\Users\dennis\.ssh\id_rsa";
    const string Phonebook = SecretsItem.AllUsersPhonebookPath;
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-secrets-cleanup");
    string Backup => Path.Combine(_dir.FullName, "backup");
    string ImportRoot => Path.Combine(_dir.FullName, "localappdata", "PCPorter", "import");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    void BackUp()
    {
        using var drive = OldPcDrive.Create();
        drive.AddSecrets();
        using var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\");
        var result = BackupJob.Run(source, new PreflightInput
        {
            BackupFolder = Backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
            Location = CaseLocation.Check(Backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
        }, [new FilesItem(), new SecretsItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
    }

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    static readonly byte[][] Canaries = [Encoding.UTF8.GetBytes(OldPcDrive.Canary), Encoding.Unicode.GetBytes(OldPcDrive.Canary)];

    static IReadOnlyList<string> WithCanary(string root)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => { var b = File.ReadAllBytes(f); return Canaries.Any(c => b.AsSpan().IndexOf(c) >= 0); }).ToList();
    }

    static string Text(ITargetSystem t, string path)
    {
        using var s = t.OpenRead(path);
        return new StreamReader(s).ReadToEnd();
    }

    [Fact]
    public void Nothing_secret_is_left_in_the_backup_the_undo_store_the_temporary_folders_or_the_journal()
    {
        BackUp();
        Assert.NotEmpty(WithCanary(Path.Combine(Backup, MigrationIds.Secrets)));                       // the backup's secrets are there to delete
        using var real = RealTargetSystem.Redirected(Path.Combine(_dir.FullName, "pc"), Me);
        // The new PC's own VPN phonebook (a secret) is merged, so its old version is kept as a marked undo copy.
        real.WriteFile(Phonebook, new MemoryStream(Encoding.UTF8.GetBytes("[Mine]\r\nPhoneNumber=" + OldPcDrive.Canary + ".example\r\n")));
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "programdata"));
        RestoreRunResult run;
        string backupId;
        using (var reader = new FolderBackupReader(Backup))
        {
            backupId = RestoreRuns.BackupIdOf(reader);
            var context = new RestoreContext(reader, real) { Pairs = UserPairing.Default(reader, [new NewPcAccount(Me, "dennis", @"C:\Users\dennis")], real) };
            var secrets = new SecretsItem();
            var selected = secrets.Preview(context, default).Where(a => a.Selected && !a.Locked
                && (a.Key == "vpn:all users" || a.Key.EndsWith(@"\.ssh\id_rsa", StringComparison.OrdinalIgnoreCase))).ToList();
            Assert.Equal(2, selected.Count);
            run = new RestoreRun(new RestoreRunOptions { Context = context, Items = [secrets], Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege() }).Run();
        }
        Assert.All(run.Actions, a => Assert.Equal(ActionStatus.Done, a.Status));
        Assert.Contains("[Office]", Text(real, Phonebook), StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(paths.UndoFolder(run.RunId), "*" + UndoStore.SecretSuffix));
        Assert.NotEmpty(WithCanary(paths.UndoRoot));
        // A crash in the middle of a password import left its file behind.
        var leftover = Path.Combine(ImportRoot, "0123456789abcdef0123456789abcdef", "Edge Passwords.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        File.WriteAllText(leftover, "name,url,username,password\r\nx,https://x.example/,bob," + OldPcDrive.Canary + "\r\n");
        var imports = new PasswordImports(ImportRoot);

        var plan = SecretsCleanup.Plan(Backup, paths, backupId, imports);
        Assert.Contains(plan.BackupFiles, f => f.EndsWith(@"\id_rsa", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.BackupFiles, f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));       // the Wi-Fi profile with its key
        Assert.Single(plan.UndoCopies);
        Assert.Equal(leftover, Assert.Single(plan.TempFiles));
        Assert.Equal(1, plan.UndoLost);
        Assert.True(plan.Bytes > 0);

        var done = SecretsCleanup.Delete(Backup, paths, backupId, imports);
        Assert.Empty(done.Failures);
        Assert.Equal(plan.Count, done.Deleted);

        // The canary scan (hard rule 11): the backup folder, the undo store, the temporary folders and the journal.
        Assert.Empty(WithCanary(Backup));
        Assert.False(Directory.Exists(Path.Combine(Backup, MigrationIds.Secrets)));
        Assert.Empty(WithCanary(paths.UndoRoot));
        Assert.Empty(WithCanary(ImportRoot));
        Assert.Empty(WithCanary(paths.RunsRoot));
        Assert.Empty(WithCanary(Path.Combine(_dir.FullName, "work")));
        Assert.Equal(0, SecretsCleanup.Plan(Backup, paths, backupId, imports).Count);                   // nothing is left to delete

        // backup.db knows they are gone: a later verify does not call the deleted secrets missing.
        using (var store = BackupStore.Open(BackupLayout.Db(Backup)))
        {
            var secretRows = store.Entries(MigrationIds.Secrets).Where(e => e.Kind == EntryKind.File).ToList();
            Assert.NotEmpty(secretRows);
            Assert.All(secretRows, e => Assert.True(e is { Status: EntryStatus.Deleted, Error: SecretsCleanup.DeletedNote }, e.RelPath));
            Assert.NotNull(store.GetMeta(SecretsCleanup.DeletedMeta));
            var verify = BackupVerifier.Verify(store, Backup, VerifyMode.Full);
            Assert.True(verify.Ok, string.Join("; ", verify.Problems.Select(p => p.RelPath + ": " + p.Why)));
            Assert.Equal(secretRows.Count, verify.DeletedAfterRestore);
            Assert.True(verify.Checked > 0);                                                            // the other files are still checked
        }

        // Undo still works: the key it wrote new goes; the merged phonebook stays as the restore wrote it (as the plan said).
        var undo = RestoreRuns.Undo(paths, run.RunId, real, new UndoServices());
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.False(real.FileExists(SshKey));
        Assert.Contains("[Office]", Text(real, Phonebook), StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_to_delete_is_an_empty_plan_and_a_direct_restore_from_the_old_drive_leaves_the_drive_alone()
    {
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "pc"));
        var plan = SecretsCleanup.Plan(null, paths, "olddrive", new PasswordImports(ImportRoot));
        Assert.Equal(0, plan.Count);
        Assert.Empty(SecretsCleanup.Delete(null, paths, "olddrive", null).Failures);
    }
}
