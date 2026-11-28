using PCPorter.Core.Case;

namespace PCPorter.Core.Tests.Case;

public class CaseRunTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("pcporter-caserun").FullName;
    public void Dispose()
    {
        foreach (var d in Directory.EnumerateDirectories(_root))
            if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(d);
        Directory.Delete(_root, true);
    }

    static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    static string? NoEnv(string _) => null;

    [Fact]
    public void A_new_case_that_saved_nothing_is_removed_with_its_work_folder()
    {
        string path, work;
        using (var run = CaseRun.Create(_root, Now, "BOB-PC", getEnv: NoEnv))
        {
            path = run.Path;
            work = run.OpenWork();
            Assert.Equal(run.Work, work);
            Assert.True(Directory.Exists(path));
            Assert.True(Directory.Exists(work));
            Assert.False(run.Reopened);
        }
        Assert.False(Directory.Exists(path));
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public void A_kept_case_stays_and_its_work_folder_goes()
    {
        string path, work;
        using (var run = CaseRun.Create(_root, Now, "BOB-PC", getEnv: NoEnv))
        {
            (path, work) = (run.Path, run.OpenWork());
            run.Keep();
            Assert.False(run.Discard());                                  // a kept case is never removed
        }
        Assert.True(Directory.Exists(path));
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public void Reopening_an_existing_case_keeps_its_files_and_gives_a_fresh_work_folder()
    {
        string path;
        using (var first = CaseRun.Create(_root, Now, "BOB-PC", getEnv: NoEnv))
        {
            path = first.Path;
            File.WriteAllText(Path.Combine(path, "case.db"), "x");
            first.Keep();
        }

        string work;
        using (var again = CaseRun.Reopen(path + "\\", getEnv: NoEnv))
        {
            Assert.Equal(path, again.Path);                               // trailing separator trimmed
            Assert.True(again.Reopened);
            Assert.True(again.Kept);
            Assert.Empty(again.Warnings);                                 // the temp folder is on NTFS
            work = again.OpenWork();
            Assert.True(Directory.Exists(work));
            Assert.False(again.Discard());                                // never removes a reopened case
        }
        Assert.True(File.Exists(Path.Combine(path, "case.db")));          // Dispose without Keep: still there
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public void Reopening_on_a_drive_without_permissions_warns_like_a_new_case()
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, "PCPorter", "OLD_case")).FullName;
        using var run = CaseRun.Reopen(path, null, NoEnv, _ => new VolumeFormat("exFAT", KeepsPermissions: false));
        Assert.Contains("exFAT", Assert.Single(run.Warnings));
    }

    [Fact]
    public void Reopening_a_missing_folder_or_a_link_is_refused()
    {
        Assert.Throws<CaseLocationRejectedException>(() => CaseRun.Reopen(Path.Combine(_root, "nope"), getEnv: NoEnv));
        Assert.Throws<CaseLocationRejectedException>(() => CaseRun.Reopen("relative\\case", getEnv: NoEnv));

        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var link = Path.Combine(_root, "link");
        CaseLocationTests.Junction(link, target);
        Assert.Throws<CaseLocationRejectedException>(() => CaseRun.Reopen(link, getEnv: NoEnv));
    }
}
