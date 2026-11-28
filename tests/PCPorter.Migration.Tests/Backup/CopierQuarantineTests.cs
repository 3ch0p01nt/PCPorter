using PCPorter.Migration.Backup;
using PCPorter.Migration.Quarantine;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class CopierQuarantineTests : IDisposable
{
    static readonly FileTimes T = new(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2024, 1, 3, 0, 0, 0, DateTimeKind.Utc));
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-quarantine-copy");
    public void Dispose() => TempTree.Remove(_dir.FullName);

    static BackupEntry Entry(string rel, long size, FileAttributes attrs = FileAttributes.Archive) => new(MigrationIds.Files, rel, @"C:\old\" + rel, EntryKind.File, size, T, attrs);

    [Fact]
    public void A_program_by_name_is_quarantined_without_being_opened()
    {
        var source = new MemorySource { [@"C:\old\setup.exe"] = [0x4D, 0x5A] };
        var r = new Copier(source, new FileSystemWriter(), quarantine: true).Copy(Entry("setup.exe", 2), Path.Combine(_dir.FullName, "setup.exe"), default);
        Assert.Equal((CopyOutcome.Quarantined, QuarantineReason.Extension), (r.Outcome, r.Quarantine));
        Assert.Empty(source.Opened);
        Assert.False(Copier.Opens(Entry("setup.exe", 2), quarantine: true));
    }

    [Fact]
    public void A_file_that_starts_like_a_program_is_quarantined_after_its_first_bytes_and_leaves_nothing()
    {
        var source = new MemorySource { [@"C:\old\holiday.jpg"] = [0x4D, 0x5A, 1, 2, 3] };
        var target = Path.Combine(_dir.FullName, "holiday.jpg");
        var r = new Copier(source, new FileSystemWriter(), quarantine: true).Copy(Entry("holiday.jpg", 5), target, default);
        Assert.Equal((CopyOutcome.Quarantined, QuarantineReason.MzHeader), (r.Outcome, r.Quarantine));
        Assert.StartsWith(Copier.QuarantinePrefix, r.Reason);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + Copier.PartialSuffix));
    }

    [Fact]
    public void Without_quarantine_the_same_files_are_copied()
    {
        var source = new MemorySource { [@"C:\old\holiday.jpg"] = [0x4D, 0x5A, 1, 2, 3] };
        var r = new Copier(source, new FileSystemWriter()).Copy(Entry("holiday.jpg", 5), Path.Combine(_dir.FullName, "holiday.jpg"), default);
        Assert.Equal(CopyOutcome.Copied, r.Outcome);
    }

    [Fact]
    public void A_sparse_file_stays_sparse_and_hashes_like_its_full_content()
    {
        var data = new byte[8 << 20];
        data[0] = 1;
        data[^1] = 2;                                                         // zeros between: holes
        var source = new MemorySource { [@"C:\old\disk.raw"] = data };
        var target = Path.Combine(_dir.FullName, "disk.raw");
        var r = new Copier(source, new FileSystemWriter()).Copy(Entry("disk.raw", data.Length, FileAttributes.Archive | FileAttributes.SparseFile), target, default);

        Assert.Equal(CopyOutcome.Copied, r.Outcome);
        Assert.Equal(FileHasher.Hash(new MemoryStream(data)), r.HashXx3);
        Assert.Equal(data, File.ReadAllBytes(target));
        Assert.True(Win32FileTree.Instance.Allocated(target) < data.Length / 2, "the copy was written full");
    }
}
