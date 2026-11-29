using PCPorter.App.Move;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Reports;
using PCPorter.TestKit;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.2: the backup wizard's steps without the window (what the CLI of task 6.4 runs too): pre-flight, the move
/// plan preview, the run with progress into a new private case folder, a top-up of it, and the refusals. The test
/// mode's tools (fakes, everything in a temp folder) back up the fake old PC drive.
/// </summary>
public sealed class BackupSessionTests : IDisposable
{
    readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pcporter-backupsession");
    readonly OldPcDrive _drive = OldPcDrive.Create();

    public BackupSessionTests()
    {
        _drive.AddSettings();
        _drive.AddSecrets();
        _drive.AddAppData();
    }

    public void Dispose()
    {
        _drive.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TestKitTemp.Remove(_root.FullName);
    }

    string Usb => Directory.CreateDirectory(Path.Combine(_root.FullName, "usb")).FullName;

    sealed class Collect : IProgress<BackupProgress>
    {
        public List<BackupProgress> Seen { get; } = [];
        public void Report(BackupProgress value) { lock (Seen) Seen.Add(value); }
    }

    internal static BackupJobResult BackUp(MoveTools tools, string driveRoot, string usb, out string folder)
    {
        using var s = new BackupSession(tools, new BackupChoice(BackupFrom.OtherDrive, usb) { DriveRoot = driveRoot, Verify = VerifyMode.Quick });
        var r = s.Run(new BackupControl(), null, default);
        folder = s.BackupFolder!;
        return r;
    }

    [Fact]
    public void An_old_drive_is_checked_previewed_and_backed_up_into_a_new_private_case_folder_then_topped_up()
    {
        var tools = MoveFixture.Tools(_root.FullName);
        string folder;
        using (var s = new BackupSession(tools, new BackupChoice(BackupFrom.OtherDrive, Usb) { DriveRoot = _drive.Root, Verify = VerifyMode.Quick }))
        {
            var check = s.Check();
            Assert.True(check.CanStart, string.Join("; ", check.Findings.Select(f => f.Message)));
            var preview = s.MakePreview(default);
            Assert.Contains(preview.Users, u => u.Name == "bob");
            Assert.True(preview.Bytes > 0);
            Assert.True(s.EstimateBytes > 0);
            Assert.True(s.Check(s.EstimateBytes).CanStart);
            Assert.Empty(Directory.GetFileSystemEntries(Usb));                                         // nothing is written before the run

            var progress = new Collect();
            var r = s.Run(new BackupControl(), progress, default);
            folder = s.BackupFolder!;
            Assert.NotNull(r.Run);
            Assert.True(r.Run!.Copied > 10);
            Assert.False(r.Run.Cancelled);
            Assert.Null(r.Run.Pause);
            Assert.All(r.Items, i => Assert.True(i.Ok, $"{i.Id}: {i.Error}"));
            Assert.Contains(progress.Seen, p => p.Phase == BackupPhase.Copying);
            Assert.Equal(BackupPhase.Done, progress.Seen[^1].Phase);
        }
        Assert.True(Infrastructure.CaseLinks.IsCaseFolder(folder));                                      // <usb>\PCPorter\OldPC_<time>_<hex>
        Assert.StartsWith(Path.Combine(Usb, "PCPorter"), folder, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(folder, MoveFiles.Backup)));
        Assert.True(File.Exists(Path.Combine(folder, MoveFiles.HowTo)));
        Assert.False(Directory.Exists(tools.WorkFolderFor(folder)));                                    // the work folder went with the run

        // A top-up: the backup folder picked again is reopened, nothing changed is copied again.
        Assert.True(BackupSession.IsBackupFolder(folder));
        using (var again = new BackupSession(tools, new BackupChoice(BackupFrom.OtherDrive, folder) { DriveRoot = _drive.Root, Verify = VerifyMode.Quick }))
        {
            var r = again.Run(new BackupControl(), null, default);
            Assert.Equal(folder, again.BackupFolder);
            Assert.Equal(0, r.Run!.Copied);
        }
        Assert.Single(Directory.GetDirectories(Path.Combine(Usb, "PCPorter")));
    }

    [Fact]
    public void A_backup_onto_the_old_drive_is_refused_and_leaves_nothing_behind()
    {
        var tools = MoveFixture.Tools(_root.FullName);
        var onOld = Path.Combine(_drive.Root, "backup");
        using var s = new BackupSession(tools, new BackupChoice(BackupFrom.OtherDrive, onOld) { DriveRoot = _drive.Root });
        Assert.False(s.Check().CanStart);
        Assert.Throws<CaseLocationRejectedException>(() => s.Run(new BackupControl(), null, default));
        Assert.False(Directory.Exists(onOld));
    }

    [Fact]
    public void The_test_mode_refuses_to_back_up_this_PC()
    {
        var tools = MoveFixture.Tools(_root.FullName);
        using var s = new BackupSession(tools, new BackupChoice(BackupFrom.ThisPc, Usb));
        var e = Assert.Throws<InvalidOperationException>(() => s.MakePreview(default));
        Assert.Contains("never backs up this PC", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Cancel_before_anything_is_copied_removes_the_new_case_folder()
    {
        var tools = MoveFixture.Tools(_root.FullName);
        using var s = new BackupSession(tools, new BackupChoice(BackupFrom.OtherDrive, Usb) { DriveRoot = _drive.Root });
        s.MakePreview(default);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(new BackupControl(), null, cts.Token));
        Assert.Empty(Directory.Exists(Path.Combine(Usb, "PCPorter")) ? Directory.GetDirectories(Path.Combine(Usb, "PCPorter")) : []);
    }
}
