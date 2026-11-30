using PCPorter.Core.Drives;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Tests.Backup;

public class TargetDriveTests
{
    const long Gb = 1L << 30;
    const long Tb = 1L << 40;

    static VolumeFacts Volume(string fs, long free = 500 * Gb, long cluster = 4096, bool? dirty = false) =>
        new(@"E:\", fs, cluster, free, 2 * Tb, 0x1234ABCD, dirty);

    [Theory]
    [InlineData("NTFS", true, true, true, true)]
    [InlineData("ReFS", true, true, true, true)]
    [InlineData("exFAT", true, false, false, false)]
    [InlineData("FAT32", false, false, false, false)]
    [InlineData("FAT", false, false, false, false)]
    [InlineData("UDF", false, false, false, false)]
    public void The_format_table(string fs, bool allowed, bool privateAcl, bool keepsSparse, bool journal)
    {
        var f = TargetDrive.FormatOf(fs);
        Assert.Equal(allowed, f.Allowed);
        Assert.Equal(privateAcl, f.PrivateAcl);
        Assert.Equal(keepsSparse, f.KeepsSparse);
        Assert.Equal(journal, f.HasJournal);
        Assert.Equal(allowed, f.Refusal is null);
    }

    [Fact]
    public void FAT32_is_refused_with_the_plain_reason()
    {
        var v = TargetDrive.Evaluate(Volume("FAT32"), 10 * Gb);
        Assert.False(v.Allowed);
        Assert.Contains("4 GB", v.Refusal);
        Assert.Contains("NTFS or exFAT", v.Refusal);
    }

    [Fact]
    public void An_unknown_or_unreadable_file_system_is_refused()
    {
        Assert.False(TargetDrive.Evaluate(Volume("CDFS"), 1).Allowed);
        Assert.False(TargetDrive.FormatOf(null).Allowed);
    }

    [Fact]
    public void ExFAT_is_allowed_with_its_notes()
    {
        var v = TargetDrive.Evaluate(Volume("exFAT"), 10 * Gb);
        Assert.True(v.Allowed);
        Assert.Null(v.Refusal);
        Assert.Contains(v.Warnings, w => w.Contains("anyone with the drive", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(v.Warnings, w => w.Contains("full size", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NTFS_has_no_format_warning()
    {
        var v = TargetDrive.Evaluate(Volume("NTFS"), 10 * Gb);
        Assert.True(v.Allowed);
        Assert.Empty(v.Warnings);
    }

    [Theory]
    [InlineData(0, 4096, 0)]
    [InlineData(1, 4096, 4096)]
    [InlineData(4096, 4096, 4096)]
    [InlineData(4097, 4096, 8192)]
    [InlineData(100, 131072, 131072)]
    public void Each_file_takes_whole_clusters(long size, long cluster, long expected) =>
        Assert.Equal(expected, TargetDrive.OnDisk(size, cluster));

    [Fact]
    public void On_128_KB_clusters_100000_small_files_take_12_5_GB()
    {
        var exfat = new SpaceEstimate(TargetDrive.FormatOf("exFAT"), 128 * 1024);
        var ntfs = new SpaceEstimate(TargetDrive.FormatOf("NTFS"), 4096);
        for (int i = 0; i < 100_000; i++) { exfat.Add(2000); ntfs.Add(2000); }
        Assert.Equal(100_000L * 128 * 1024, exfat.Bytes);      // 12.5 GB (12.2 GiB) for 200 MB of data
        Assert.Equal(100_000L * 4096, ntfs.Bytes);
        Assert.Equal(100_000, exfat.Files);
    }

    [Fact]
    public void Sparse_files_stay_small_only_where_the_format_keeps_them_sparse()
    {
        var exfat = new SpaceEstimate(TargetDrive.FormatOf("exFAT"), 4096);
        var ntfs = new SpaceEstimate(TargetDrive.FormatOf("NTFS"), 4096);
        exfat.Add(10 * Gb, sparseAllocated: 1 << 20);
        ntfs.Add(10 * Gb, sparseAllocated: 1 << 20);
        Assert.Equal(10 * Gb, exfat.Bytes);
        Assert.Equal(1 << 20, ntfs.Bytes);
    }

    [Fact]
    public void A_tiny_backup_still_needs_room_for_the_database_and_reports()
    {
        // The smoke run (2026-11-29): 168 KB of files passed the check on a drive with about 200 KB free, then
        // backup.db and the reports filled it and the backup ended with an error instead of being refused.
        var nearlyFull = TargetDrive.Evaluate(Volume("NTFS", free: 200 * 1024), 160 * 1024);
        Assert.False(nearlyFull.Allowed);
        Assert.Contains("PCPorter's own files", nearlyFull.Refusal);
    }

    [Fact]
    public void Free_space_must_exceed_the_estimate_plus_5_percent_and_room_for_PCPorters_own_files()
    {
        long estimate = 100 * Gb, required = 105 * Gb + TargetDrive.OwnFilesBytes;
        Assert.Equal(required, TargetDrive.Required(estimate));
        Assert.True(TargetDrive.Evaluate(Volume("NTFS", free: required + 1), estimate).Allowed);
        var tight = TargetDrive.Evaluate(Volume("NTFS", free: required), estimate);
        Assert.False(tight.Allowed);
        Assert.Contains(SaveDrive.Size(required), tight.Refusal);
        var small = TargetDrive.Evaluate(Volume("NTFS", free: 50 * Gb), estimate);
        Assert.Contains("50 GB", small.Refusal);
        Assert.Contains("105 GB", small.Refusal);
    }

    [Fact]
    public void A_dirty_exFAT_drive_is_allowed_but_its_last_rows_are_verified_again()
    {
        var dirty = TargetDrive.Evaluate(Volume("exFAT", dirty: true), Gb);
        Assert.True(dirty.Allowed);
        Assert.Equal(200, dirty.ReverifyRows);
        Assert.Contains(dirty.Warnings, w => w.Contains("not removed safely", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, TargetDrive.Evaluate(Volume("exFAT", dirty: false), Gb).ReverifyRows);
        Assert.Equal(0, TargetDrive.Evaluate(Volume("exFAT", dirty: null), Gb).ReverifyRows);
        var ntfs = TargetDrive.Evaluate(Volume("NTFS", dirty: true), Gb);
        Assert.Equal(0, ntfs.ReverifyRows);       // the NTFS journal brings it back
        Assert.Contains(ntfs.Warnings, w => w.Contains("not removed safely", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_drive_that_cannot_be_read_is_refused()
    {
        var v = TargetDrive.Check(new FakeProbe(null), @"E:\PCPorter", Gb);
        Assert.False(v.Allowed);
        Assert.Contains("E:", v.Refusal);
    }

    [Fact]
    public void Free_space_is_checked_again_every_gigabyte_written()
    {
        var probe = new FakeProbe(Volume("NTFS", free: 30 * Gb));
        var watch = new FreeSpaceWatch(probe, @"E:\", estimateBytes: 20 * Gb);
        Assert.Null(watch.Written(Gb - 1));
        Assert.Equal(0, probe.Reads);
        Assert.Null(watch.Written(1));                    // 1 GB: re-read, 19 GB left needs 19.95 GB, 30 GB free
        Assert.Equal(1, probe.Reads);
        probe.Facts = Volume("NTFS", free: 5 * Gb);       // something else filled the drive
        Assert.Null(watch.Written(Gb / 2));
        Assert.Equal(1, probe.Reads);
        var refusal = watch.Written(Gb / 2);              // 2 GB written, 18 GB left, 5 GB free
        Assert.Equal(2, probe.Reads);
        Assert.NotNull(refusal);
        Assert.Contains("5 GB", refusal);
    }

    [Fact, Trait("Category", "Live")]   // reads this PC's system drive (read-only)
    public void The_real_probe_reads_the_system_drive()
    {
        var facts = WindowsVolumeProbe.Instance.Read(SaveDrives.SystemRoot);
        Assert.NotNull(facts);
        Assert.Equal("NTFS", facts.FileSystem);
        Assert.True(facts.ClusterBytes >= 512 && (facts.ClusterBytes & (facts.ClusterBytes - 1)) == 0, $"cluster {facts.ClusterBytes}");
        Assert.InRange(facts.FreeBytes, 1, facts.TotalBytes);
        Assert.NotEqual(0u, facts.Serial);
        // The running system drive is clean. Windows answers the dirty-bit question only to administrators (PCPorter runs elevated).
        Assert.Equal(PCPorter.Core.AppInfo.IsElevated ? false : null, facts.Dirty);
        Assert.Equal(facts.ClusterBytes, WindowsVolumeProbe.Instance.Read(Path.Combine(SaveDrives.SystemRoot, "Windows"))?.ClusterBytes);
    }

    sealed class FakeProbe(VolumeFacts? facts) : IVolumeProbe
    {
        public VolumeFacts? Facts { get; set; } = facts;
        public int Reads { get; private set; }
        public VolumeFacts? Read(string path) { Reads++; return Facts; }
    }
}
