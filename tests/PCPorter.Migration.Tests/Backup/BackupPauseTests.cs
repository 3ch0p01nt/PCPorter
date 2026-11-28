using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>Plan 5.4: unplug, disk full and the owner's Pause, with fakes for the drive (the real VHD dismount is a smoke check, task 7.1).</summary>
public sealed class BackupPauseTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-pause");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public BackupPauseTests()
    {
        for (int i = 0; i < 40; i++)
        {
            var p = Path.Combine(Old, "Documents", $"doc{i:D2}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, $"document number {i}");
        }
    }

    public void Dispose() => TempTree.Remove(_dir.FullName);

    BackupRunOptions Options(IFileWriter writer, FakeProbe probe, IBackupControl control) => new()
    {
        BackupFolder = Backup,
        Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
        Source = new NoRecallSource(),
        Writer = writer,
        Probe = probe,
        Control = control,
        RetryWait = (_, _) => { },
        Tuning = CopyTuning.Default with { Readers = 2, SmallWriters = 1 },
    };

    string Stored(int i) => Path.Combine(Backup, MigrationIds.Files, "users", "bob", "Documents", $"doc{i:D2}.txt");

    static void AllCopied(string backup)
    {
        using var store = BackupStore.Open(BackupLayout.Db(backup));
        Assert.Empty(store.Entries(status: EntryStatus.Planned));
        Assert.Empty(store.Entries(status: EntryStatus.Failed));
    }

    [Fact]
    public void Unplugging_pauses_and_the_same_drive_plugged_back_in_continues()
    {
        bool plugged = true;
        var probe = new FakeProbe(() => plugged ? FakeProbe.Ntfs : null);
        var writer = new FailingWriter { FailCreate = (n, _) => n == 15 ? Unplug() : !plugged ? 21 : null };
        int? Unplug() { plugged = false; return 1167; }
        var control = new ScriptedControl((n, _) =>
        {
            if (n == 2) plugged = true;      // the first Continue finds no drive; plugged in before the second
            return true;
        });

        var r = new BackupRun(Options(writer, probe, control)).Run();

        Assert.Null(r.Pause);
        Assert.Equal(PauseKind.TargetGone, control.Pauses[0].Kind);
        Assert.Contains("still not there", control.Pauses[1].Message);
        Assert.Equal(40, r.Copied);
        Assert.Equal(0, r.Reverified);                            // NTFS has a journal: nothing to check again
        AllCopied(Backup);
    }

    [Fact]
    public void A_different_drive_is_refused_until_the_first_one_is_back()
    {
        uint serial = 0x1111;
        var probe = new FakeProbe(() => FakeProbe.Ntfs with { Serial = serial });
        var writer = new FailingWriter { FailCreate = (n, _) => n == 5 ? 1167 : null };
        var control = new ScriptedControl((n, _) =>
        {
            serial = n == 1 ? 0x2222u : 0x1111u;      // another USB drive first, then the right one
            return true;
        });

        var r = new BackupRun(Options(writer, probe, control)).Run();

        Assert.Null(r.Pause);
        Assert.Contains("different drive", control.Pauses[1].Message);
        Assert.Equal(2, control.Pauses.Count);
        AllCopied(Backup);
    }

    [Fact]
    public void After_an_unplug_of_an_exfat_drive_the_last_copies_are_checked_and_a_bad_one_is_copied_again()
    {
        var probe = new FakeProbe(() => FakeProbe.Exfat with { Dirty = true });
        var writer = new FailingWriter { FailCreate = (n, _) => n == 20 ? 1167 : null };
        var control = new ScriptedControl((_, _) =>
        {
            // The unplug damaged a file that was already committed.
            var victim = Enumerable.Range(0, 40).Select(Stored).First(File.Exists);
            var bytes = File.ReadAllBytes(victim);
            bytes[0] ^= 0xFF;
            File.WriteAllBytes(victim, bytes);
            return true;
        });

        var r = new BackupRun(Options(writer, probe, control)).Run();

        Assert.Null(r.Pause);
        Assert.True(r.Reverified > 0);
        Assert.Equal(1, r.ReverifyMismatches);
        for (int i = 0; i < 40; i++) Assert.Equal($"document number {i}", File.ReadAllText(Stored(i)));
        AllCopied(Backup);
    }

    [Fact]
    public void A_full_drive_pauses_until_there_is_room_and_continues_on_the_same_drive()
    {
        long free = 10;                                            // bytes
        var probe = new FakeProbe(() => FakeProbe.Ntfs with { FreeBytes = free });
        bool full = true;
        var writer = new FailingWriter { FailCreate = (n, _) => n >= 8 && full ? 112 : null };
        var control = new ScriptedControl((n, _) =>
        {
            if (n == 2) { free = 1L << 40; full = false; }     // the owner deleted something
            return true;
        });

        var r = new BackupRun(Options(writer, probe, control)).Run();

        Assert.Null(r.Pause);
        Assert.Equal(PauseKind.DiskFull, control.Pauses[0].Kind);
        Assert.Equal(PauseKind.DiskFull, control.Pauses[1].Kind);            // Continue while still full: asked again
        Assert.Contains("free", control.Pauses[1].Message);
        AllCopied(Backup);
    }

    [Fact]
    public void Stopping_at_a_pause_ends_the_run_and_the_next_run_resumes()
    {
        var probe = new FakeProbe(() => FakeProbe.Ntfs);
        var r = new BackupRun(Options(new FailingWriter { FailCreate = (n, _) => n == 10 ? 112 : null }, probe, StopOnPause.Instance)).Run();
        Assert.Equal(PauseKind.DiskFull, r.Pause?.Kind);
        using (var store = BackupStore.Open(BackupLayout.Db(Backup))) Assert.NotEmpty(store.Entries(status: EntryStatus.Planned));

        var again = new BackupRun(Options(new FailingWriter(), probe, StopOnPause.Instance)).Run();
        Assert.Null(again.Pause);
        Assert.Equal(40 - r.Copied, again.Copied);
        AllCopied(Backup);
    }

    [Fact]
    public void The_owners_pause_waits_for_continue()
    {
        var control = new BackupControl();
        var pauses = new List<BackupPause>();
        control.Paused += p => { pauses.Add(p); ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(50); control.Continue(); }); };
        var writer = new FailingWriter { FailCreate = (n, _) => { if (n == 6) control.RequestPause(); return null; } };

        var r = new BackupRun(Options(writer, new FakeProbe(() => FakeProbe.Ntfs), control)).Run();

        Assert.Equal(PauseKind.Owner, Assert.Single(pauses).Kind);
        Assert.Null(r.Pause);
        Assert.Equal(40, r.Copied);
        AllCopied(Backup);
    }

    [Fact]
    public void Cancelling_while_paused_ends_the_run()
    {
        using var cts = new CancellationTokenSource();
        var control = new BackupControl();
        control.Paused += _ => cts.CancelAfter(50);
        var r = new BackupRun(Options(new FailingWriter { FailCreate = (n, _) => n == 3 ? 112 : null }, new FakeProbe(() => FakeProbe.Ntfs), control)).Run(cts.Token);
        Assert.Equal(PauseKind.DiskFull, r.Pause?.Kind);
    }

    sealed class FakeProbe(Func<VolumeFacts?> read) : IVolumeProbe
    {
        public static readonly VolumeFacts Ntfs = new(@"T:\", "NTFS", 4096, 1L << 40, 2L << 40, 0x1111, false);
        public static readonly VolumeFacts Exfat = new(@"T:\", "exFAT", 128 * 1024, 1L << 40, 2L << 40, 0x1111, false);
        public VolumeFacts? Read(string path) => read();
    }

    /// <summary>Answers each pause (numbered from 1): what the owner does before pressing Continue, and whether they do.</summary>
    sealed class ScriptedControl(Func<int, BackupPause, bool> answer) : IBackupControl
    {
        public List<BackupPause> Pauses { get; } = [];
        public bool PauseRequested => false;
        public bool WaitToContinue(BackupPause pause, CancellationToken ct)
        {
            Pauses.Add(pause);
            return Pauses.Count < 20 && answer(Pauses.Count, pause);
        }
    }
}
