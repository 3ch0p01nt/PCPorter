using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class BackupVerifierTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-verify");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public BackupVerifierTests()
    {
        Directory.CreateDirectory(Old);
        for (int i = 0; i < 5; i++) File.WriteAllBytes(Path.Combine(Old, $"f{i}.bin"), MemorySource.Bytes(70_000 + i, i));
    }

    public void Dispose() => TempTree.Remove(_dir.FullName);

    BackupRunOptions Options(VerifyMode verify) => new()
    {
        BackupFolder = Backup,
        Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
        Source = new NoRecallSource(),
        Verify = verify,
    };

    string Copy(int i) => Path.Combine(Backup, MigrationIds.Files, "users", "bob", $"f{i}.bin");

    static void FlipByte(string path, int at)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[at] ^= 0x01;
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public void A_run_verifies_every_copy_by_default_and_a_clean_backup_passes()
    {
        var r = new BackupRun(Options(VerifyMode.Full)).Run();
        Assert.NotNull(r.Verify);
        Assert.Equal((VerifyMode.Full, 5, true), (r.Verify.Mode, r.Verify.Checked, r.Verify.Ok));
        Assert.Equal(VerifyMode.Full, new BackupRunOptions { BackupFolder = "x", Roots = [], Source = new NoRecallSource() }.Verify);
    }

    [Fact]
    public void Full_verify_finds_a_flipped_byte_quick_does_not_and_a_top_up_copies_it_again()
    {
        new BackupRun(Options(VerifyMode.None)).Run();
        FlipByte(Copy(3), 40_000);                                                  // same size, one bit different

        using (var store = BackupStore.Open(BackupLayout.Db(Backup)))
        {
            Assert.True(BackupVerifier.Verify(store, Backup, VerifyMode.Quick).Ok);
            var full = BackupVerifier.Verify(store, Backup, VerifyMode.Full);
            var problem = Assert.Single(full.Problems);
            Assert.EndsWith("f3.bin", problem.RelPath);
            Assert.Contains("differs", problem.Why);
            var row = store.Entries().Single(e => e.RelPath.EndsWith("f3.bin"));
            Assert.Equal(EntryStatus.Failed, row.Status);
            Assert.StartsWith(BackupVerifier.FailedPrefix, row.Error);
        }

        var retry = new BackupRun(Options(VerifyMode.Full)).Run();
        Assert.Equal(1, retry.Copied);
        Assert.True(retry.Verify!.Ok);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Old, "f3.bin")), File.ReadAllBytes(Copy(3)));
    }

    [Fact]
    public void Quick_verify_finds_a_truncated_or_missing_copy()
    {
        new BackupRun(Options(VerifyMode.None)).Run();
        using (var fs = new FileStream(Copy(1), FileMode.Open)) fs.SetLength(100);
        File.Delete(Copy(2));
        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        var quick = BackupVerifier.Verify(store, Backup, VerifyMode.Quick);
        Assert.Equal(2, quick.Problems.Count);
        Assert.Contains(quick.Problems, p => p.Why.Contains("missing"));
        Assert.Contains(quick.Problems, p => p.Why.Contains("100 bytes"));
    }
}
