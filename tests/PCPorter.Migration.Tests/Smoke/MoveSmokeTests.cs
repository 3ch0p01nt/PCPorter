using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using PCPorter.Core.Case;
using PCPorter.Core.Snapshots;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Smoke;

/// <summary>
/// Runs only inside scripts/regress/smoke-move.ps1 (elevated, by hand): that script makes the virtual drives and names
/// them in the JSON file PCPORTER_MOVE_SMOKE points to. Skipped everywhere else (and Category=Admin keeps them out of
/// every regress level).
/// </summary>
public sealed class MoveSmokeFactAttribute : FactAttribute
{
    public MoveSmokeFactAttribute()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Requires an elevated run of scripts/regress/smoke-move.ps1.";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(MoveSmokeConfig.Variable)))
            Skip = $"Only run by scripts/regress/smoke-move.ps1 ({MoveSmokeConfig.Variable} is not set).";
    }
}

/// <summary>What smoke-move.ps1 made: the source volume (NTFS, VSS) and the save drives by name.</summary>
public sealed record MoveSmokeConfig(string Source, Dictionary<string, MoveSmokeDrive> Drives, string? Image)
{
    public const string Variable = "PCPORTER_MOVE_SMOKE";

    public static MoveSmokeConfig Load() =>
        JsonSerializer.Deserialize<MoveSmokeConfig>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    public MoveSmokeDrive Drive(string name) => Drives.TryGetValue(name, out var d) && d.Root is not null
        ? d : throw new InvalidOperationException($"smoke-move.ps1 did not make the {name} drive.");
}

public sealed record MoveSmokeDrive(string? Root, string Vhd);

/// <summary>
/// Plan section 13, smoke row: a live backup of a planted test folder (VSS on the NTFS source volume, a file held
/// open by another program read from the snapshot) to real NTFS, exFAT, FAT32 (refused), full and read-only volumes;
/// an unplug mid-copy (the VHD is detached and attached again) resumes after the dirty-bit check; verify finds a
/// flipped byte; a top-up copies only the changes; a VHD image is attached read-only as an old PC and left unchanged.
/// Never touches the owner's own files: only the planted folder and the test drives.
/// </summary>
[Trait("Category", "Admin")]
public sealed class MoveSmokeTests
{
    const int Files = 300, FileBytes = 256 * 1024;       // about 75 MB: fits the 256 MB test drives

    static MoveSmokeConfig Config => MoveSmokeConfig.Load();

    /// <summary>The planted folder (re-made by each test that needs it): Documents with many files and one kept open.</summary>
    static string Plant(string name, int files = Files, int bytes = FileBytes)
    {
        var root = Path.Combine(Config.Source, "smoke-" + name);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var docs = Directory.CreateDirectory(Path.Combine(root, "Documents", "planted"));
        var rng = new Random(7);
        var buf = new byte[bytes];
        for (int i = 0; i < files; i++)
        {
            rng.NextBytes(buf);
            File.WriteAllBytes(Path.Combine(docs.FullName, $"file{i:D4}.bin"), buf);
        }
        File.WriteAllText(Path.Combine(root, "Documents", "locked.txt"), "read from the snapshot");
        return root;
    }

    static string BackupFolderOn(string driveName, string run)
    {
        var folder = Path.Combine(Config.Drive(driveName).Root!, "PCPorter", "smoke-" + run);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        return folder;
    }

    static BackupSource LiveSource(string planted) =>
        BackupSource.Live([new SelectedFolder(planted, @"users\smoke", RootKind.Profile)], WindowsVolumeProbe.Instance, new VssSnapshotProvider());

    static PreflightInput Input(string folder, long estimate = 0) => new()
    {
        BackupFolder = folder,
        EstimateBytes = estimate,
        Kind = SourceKind.Live,
        LiveSystemDrive = Path.GetPathRoot(Environment.SystemDirectory),
        Location = CaseLocation.Check(Path.GetPathRoot(folder)!),
    };

    static BackupRunOptions Options(BackupSource source, string folder) => new()
    {
        BackupFolder = folder, Roots = source.Roots, Source = source.Reader, Excludes = new PCPorter.Migration.Files.ExcludeRules(RuleSet.BuiltIn()),
    };

    [MoveSmokeFact]
    public void A_live_backup_reads_an_open_file_from_the_snapshot_and_checks_out_on_NTFS_and_exFAT()
    {
        var planted = Plant("live");
        // Backup speed F2 sets the times on the open copy: they must survive its close, on exFAT too. Old fixed times,
        // so a copy stamped "now" cannot pass by being close.
        var dated = Path.Combine(planted, "Documents", "planted", "file0001.bin");
        var (created, modified) = (new DateTime(2019, 3, 4, 5, 6, 7, DateTimeKind.Utc), new DateTime(2021, 8, 9, 10, 11, 12, DateTimeKind.Utc));
        File.SetCreationTimeUtc(dated, created);
        File.SetLastWriteTimeUtc(dated, modified);
        foreach (var fs in new[] { "NTFS", "exFAT" })
        {
            // Backup speed F1: an elevated run on a drive with a letter flushes the drive per batch, not each file.
            Assert.NotNull(VolumeFlusher.TryFor(Config.Drive(fs).Root!));
            var folder = BackupFolderOn(fs, "live");
            using var locker = new FileStream(Path.Combine(planted, "Documents", "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var source = LiveSource(planted);
            Assert.DoesNotContain(source.Notes, n => n.Contains("snapshot", StringComparison.OrdinalIgnoreCase));
            var job = BackupJob.Run(source, Input(folder), rules: RuleSet.BuiltIn());
            Assert.True(job.Preflight.CanStart, fs + ": " + string.Join("; ", job.Preflight.Findings.Select(f => f.Message)));
            Assert.NotNull(job.Run);
            Assert.Null(job.Run!.Pause);
            Assert.Equal(0, job.Run.Failed);
            Assert.True(job.Run.Verify!.Ok, fs + ": " + string.Join("; ", job.Run.Verify.Problems.Select(p => p.RelPath + ": " + p.Why)));
            Assert.Equal(Files + 1, job.Run.Copied);
            Assert.Equal("read from the snapshot", File.ReadAllText(Path.Combine(folder, MigrationIds.Files, "users", "smoke", "Documents", "locked.txt")));
            var copy = Path.Combine(folder, MigrationIds.Files, "users", "smoke", "Documents", "planted", "file0001.bin");
            Assert.InRange(File.GetCreationTimeUtc(copy), created.AddSeconds(-2), created.AddSeconds(2));         // exFAT keeps 10 ms
            Assert.InRange(File.GetLastWriteTimeUtc(copy), modified.AddSeconds(-2), modified.AddSeconds(2));
        }
    }

    [MoveSmokeFact]
    public void A_FAT32_drive_is_refused_before_anything_is_copied()
    {
        var folder = BackupFolderOn("FAT32", "refused");
        var check = PCPorter.Migration.Backup.Preflight.Check(Input(folder, estimate: 1 << 20));
        Assert.False(check.CanStart);
        Assert.Contains(check.Findings, f => f.Id == "target-drive" && f.Level == PreflightLevel.Refuse);
        Assert.False(Directory.Exists(folder));
    }

    [MoveSmokeFact]
    public void A_read_only_drive_is_refused_with_a_plain_message()
    {
        var root = Config.Drive("ReadOnly").Root!;
        var check = PCPorter.Migration.Backup.Preflight.Check(Input(Path.Combine(root, "PCPorter", "smoke-readonly"), estimate: 1 << 20));
        Assert.False(check.CanStart);
        Assert.Contains(check.Findings, f => f.Level == PreflightLevel.Refuse && f.Message.Contains("write-protected", StringComparison.Ordinal));
    }

    [MoveSmokeFact]
    public void A_drive_that_fills_up_pauses_the_run_and_the_next_run_finishes_once_there_is_room()
    {
        // Sized from the room the drive really has (a 16 MB NTFS drive keeps only a few MB for files: its log and MFT
        // take the rest): the files take half of it, and the filler leaves room for about a third of them.
        var root = Config.Drive("Full").Root!;
        var filler = Path.Combine(root, "filler.bin");
        var folder = BackupFolderOn("Full", "full");
        if (File.Exists(filler)) File.Delete(filler);
        const int Bytes = 128 * 1024;
        long room = new DriveInfo(root).AvailableFreeSpace;
        int files = (int)Math.Clamp(room / 2 / Bytes, 6, 40);
        var planted = Plant("full", files, Bytes);
        using (var source = LiveSource(planted))
        {
            var drive = new DriveInfo(root);
            using (var f = new FileStream(filler, FileMode.CreateNew)) f.SetLength(Math.Max(0, drive.AvailableFreeSpace - files * Bytes / 3));
            var first = new BackupRun(Options(source, folder)).Run();
            Assert.NotNull(first.Pause);
            Assert.Equal(PauseKind.DiskFull, first.Pause!.Kind);
            Assert.DoesNotContain("Exception", first.Pause.Message, StringComparison.Ordinal);
        }
        long fillerBytes = new FileInfo(filler).Length, freeWithFiller = new DriveInfo(root).AvailableFreeSpace;
        File.Delete(filler);
        WaitForFreeSpace(root, freeWithFiller + fillerBytes - (1 << 20));
        using (var source = LiveSource(planted))
        {
            long freeBefore = new DriveInfo(root).AvailableFreeSpace;
            var second = new BackupRun(Options(source, folder)).Run();
            Assert.True(second.Pause is null, $"the second run paused: {second.Pause?.Message} ({freeBefore:N0} bytes were free at its start, {new DriveInfo(root).AvailableFreeSpace:N0} at its end)");
            Assert.True(second.Verify!.Ok);
        }
    }

    [MoveSmokeFact]
    public void An_exFAT_drive_unplugged_mid_copy_resumes_on_the_same_drive_after_the_last_copies_are_checked_again()
    {
        var planted = Plant("unplug");
        var drive = Config.Drive("exFAT");
        var folder = BackupFolderOn("exFAT", "unplug");
        int unplugged = 0, doneAtUnplug = 0;
        var control = new ReplugControl(drive);
        using var source = LiveSource(planted);
        var options = Options(source, folder) with
        {
            Control = control,
            // One writer, so the unplug below (which takes a second or two) holds back every copy: with the default
            // writers the others finished all files meanwhile, and the drive went in the finishing step instead.
            Tuning = CopyTuning.Serial,
            Progress = new SyncProgress(p =>
            {
                if (p.Phase == BackupPhase.Copying && p.FilesDone >= Files / 3 && Interlocked.Exchange(ref unplugged, 1) == 0)
                {
                    doneAtUnplug = p.FilesDone;
                    Vhd.Detach(drive.Vhd);
                }
            }),
        };
        BackupRunResult r;
        try { r = new BackupRun(options).Run(); }
        finally { if (!Directory.Exists(drive.Root!)) Vhd.Attach(drive.Vhd, drive.Root!); }     // the later checks need the drive
        Assert.Equal(1, unplugged);
        Assert.True(doneAtUnplug < Files, $"the drive was unplugged after the copying ({doneAtUnplug} of {Files} files)");
        Assert.True(control.Replugged, "the run never paused for the unplugged drive");
        Assert.Null(r.Pause);
        Assert.False(r.Cancelled);
        Assert.True(r.Reverified > 0, "exFAT has no journal: the last copies must be checked again after the unplug");
        Assert.True(r.Verify!.Ok, string.Join("; ", r.Verify.Problems.Select(p => p.RelPath + ": " + p.Why)));
    }

    [MoveSmokeFact]
    public void Verify_finds_a_flipped_byte_and_a_top_up_copies_only_what_changed()
    {
        var planted = Plant("topup", files: 50);
        var folder = BackupFolderOn("NTFS", "topup");
        using (var source = LiveSource(planted))
            Assert.True(new BackupRun(Options(source, folder)).Run().Verify!.Ok);

        // A flipped byte in one copy: the size is the same, so only the full check sees it.
        var copy = Path.Combine(folder, MigrationIds.Files, "users", "smoke", "Documents", "planted", "file0007.bin");
        using (var f = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite))
        {
            f.Position = 1000;
            int b = f.ReadByte();
            f.Position = 1000;
            f.WriteByte((byte)(b ^ 0xFF));
        }
        using (var store = BackupStore.Open(BackupLayout.Db(folder)))
        {
            var full = BackupVerifier.Verify(store, folder, VerifyMode.Full);
            var problem = Assert.Single(full.Problems);
            Assert.EndsWith("file0007.bin", problem.RelPath, StringComparison.Ordinal);
        }

        // Top-up: one file changed and one new; the flipped copy was marked to copy again by the verify.
        File.AppendAllText(Path.Combine(planted, "Documents", "planted", "file0001.bin"), "changed");
        File.WriteAllText(Path.Combine(planted, "Documents", "new.txt"), "new since the last backup");
        using (var source = LiveSource(planted))
        {
            var topUp = new BackupRun(Options(source, folder)).Run();
            Assert.Null(topUp.Pause);
            Assert.True(topUp.Verify!.Ok);
            Assert.InRange(topUp.Copied, 2, 3);
        }
    }

    [MoveSmokeFact]
    public void A_VHD_image_of_an_old_PC_is_attached_read_only_backed_up_and_left_unchanged()
    {
        var image = Config.Image ?? throw new InvalidOperationException("smoke-move.ps1 did not make the image.");
        var before = Sha256(image);
        var folder = BackupFolderOn("NTFS", "image");
        using (var source = BackupSource.Image(image, VirtDiskMounter.Instance, BackupSelection.Default))
        {
            Assert.Equal(SourceKind.Image, source.Kind);
            Assert.NotEmpty(source.Roots);
            var run = new BackupRun(Options(source, folder)).Run();
            Assert.Null(run.Pause);
            Assert.True(run.Copied > 0);
            Assert.True(run.Verify!.Ok);
        }
        Assert.Equal(before, Sha256(image));
    }

    /// <summary>
    /// A deleted file's space comes back only when the last handle on it closes, and the antivirus or the search indexer
    /// may still be reading the new filler: wait (up to 30 s) until <paramref name="bytes"/> are free.
    /// </summary>
    static void WaitForFreeSpace(string root, long bytes)
    {
        var drive = new DriveInfo(root);
        for (int i = 0; i < 150 && drive.AvailableFreeSpace < bytes; i++) Thread.Sleep(200);
        Assert.True(drive.AvailableFreeSpace >= bytes, $"the space of the deleted filler did not come back ({drive.AvailableFreeSpace:N0} of {bytes:N0} bytes free)");
    }

    static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s));
    }

    /// <summary>Progress straight on the copy thread (Progress&lt;T&gt; would post it to the thread pool, too late).</summary>
    sealed class SyncProgress(Action<BackupProgress> on) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => on(value);
    }

    /// <summary>The owner plugs the same drive back in at the first pause and presses Continue.</summary>
    sealed class ReplugControl(MoveSmokeDrive drive) : IBackupControl
    {
        public bool Replugged { get; private set; }
        public bool PauseRequested => false;
        public bool WaitToContinue(BackupPause pause, CancellationToken ct)
        {
            if (pause.Kind != PauseKind.TargetGone || Replugged) return !Replugged || Directory.Exists(drive.Root!);
            Vhd.Attach(drive.Vhd, drive.Root!);
            Replugged = true;
            return true;
        }
    }

    static class Vhd
    {
        public static void Detach(string vhd) => Ps($"Dismount-DiskImage -ImagePath '{vhd}' | Out-Null");

        /// <summary>Attaches again and gives the volume its old letter back (a new attach may pick another one).</summary>
        public static void Attach(string vhd, string root)
        {
            var letter = root[0];
            Ps($"$d = Mount-DiskImage -ImagePath '{vhd}' -NoDriveLetter -PassThru | Get-Disk; " +
               $"$p = Get-Partition -DiskNumber $d.Number | Where-Object Type -ne 'Reserved' | Select-Object -First 1; " +
               $"if ($p.DriveLetter -ne '{letter}') {{ $p | Set-Partition -NewDriveLetter '{letter}' }}");
            for (int i = 0; i < 50 && !Directory.Exists(root); i++) Thread.Sleep(200);
        }

        static void Ps(string script)
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script])
                { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
            var err = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(60_000)) { p.Kill(); throw new TimeoutException(script); }
            if (p.ExitCode != 0) throw new InvalidOperationException($"{script}: {err}");
        }
    }
}
