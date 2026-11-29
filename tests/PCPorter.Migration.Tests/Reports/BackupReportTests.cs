using PCPorter.Migration.Backup;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.1: Backup.html, written into the backup folder at the end of every backup, from backup.db as a reader sees
/// it: per root and item, what was skipped and why (quarantine with reasons, live-only items of a dead drive),
/// problems, the verify result, the drive and time facts. Golden text of the fixture's backup; the page rules (strict
/// policy, nothing unescaped, no secret, no emoji); made again from backup.db alone it says the same; deleted secrets
/// show as deleted, not missing.
/// </summary>
public sealed class BackupReportTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    string Page() => File.ReadAllText(Path.Combine(_f.Backup, MoveFiles.Backup));

    [Fact]
    public void The_backup_writes_Backup_html_whose_text_matches_the_golden_file_and_follows_the_page_rules()
    {
        var job = _f.BackUp();
        Assert.Empty(job.Pages!.Problems);
        Assert.Contains(Path.Combine(_f.Backup, MoveFiles.Backup), job.Pages.Written);
        var html = Page();
        MovePageRules.Dump(MoveFiles.Backup, html);
        MovePageRules.AssertHolds(html);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);                       // a plain page: no script at all
        Golden.Check("backup-report.txt", MovePageRules.Extract(html, _f.Scrub));
    }

    [Fact]
    public void A_dead_drives_kept_out_files_are_listed_by_the_old_PCs_own_path_not_the_plugged_in_drive()
    {
        _f.BackUp();
        var drive = _f.OldDriveRoot.TrimEnd('\\');
        var html = Page();
        using var reader = new FolderBackupReader(_f.Backup);
        var rows = reader.Quarantine();
        Assert.NotEmpty(rows);
        foreach (var q in rows)
        {
            Assert.StartsWith(drive, q.SourcePath, StringComparison.OrdinalIgnoreCase);                          // read from the plugged-in drive
            Assert.StartsWith(@"C:\", q.OriginalPath, StringComparison.Ordinal);                                    // kept as the old PC had it
            Assert.Equal(_f.OldDriveRoot + q.OriginalPath![3..], q.SourcePath, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(System.Net.WebUtility.HtmlEncode(q.OriginalPath), html, StringComparison.Ordinal);
            Assert.DoesNotContain(System.Net.WebUtility.HtmlEncode(q.SourcePath), html, StringComparison.OrdinalIgnoreCase);
        }
        var setup = rows.Single(q => q.OriginalPath!.EndsWith(@"\Downloads\setup.exe", StringComparison.Ordinal));
        Assert.Equal(@"C:\Users\bob\Downloads\setup.exe", setup.OriginalPath);

        // The review on the new PC shows the same path.
        var context = new global::PCPorter.Migration.Items.RestoreContext(reader, new TestKit.FakeTargetSystem(MoveFixture.Me));
        var kept = new global::PCPorter.Migration.Items.FilesItem().Preview(context, default).Where(a => a.Key.StartsWith(global::PCPorter.Migration.Items.FilesItem.QuarantineKey, StringComparison.Ordinal)).ToList();
        Assert.Contains(kept, a => a.Label == @"C:\Users\bob\Downloads\setup.exe");
        Assert.DoesNotContain(kept, a => a.Label.StartsWith(drive, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Made_again_from_backup_db_alone_it_shows_the_same_verify_result_and_deleted_secrets_as_deleted()
    {
        _f.BackUp();
        var first = MovePageRules.Extract(Page(), _f.Scrub);
        string again;
        using (var reader = new FolderBackupReader(_f.Backup))
            again = MovePageRules.Extract(BackupReport.Render(reader, new BackupReportFacts()), _f.Scrub);
        Assert.Contains("[Done] All copies match", again, StringComparison.Ordinal);
        Assert.Equal(Line(first, "[Done] All copies match"), Line(again, "[Done] All copies match"));

        int marked;
        using (var store = BackupStore.Open(BackupLayout.Db(_f.Backup))) marked = store.MarkDeleted(MigrationIds.Secrets, SecretsCleanup.DeletedNote);
        Assert.True(marked > 0);
        using (var reader = new FolderBackupReader(_f.Backup))
        {
            var html = BackupReport.Render(reader, new BackupReportFacts());
            MovePageRules.AssertHolds(html);
            var text = MovePageRules.Extract(html, _f.Scrub);
            Assert.Contains("[Deleted] Secrets deleted after the restore", text, StringComparison.Ordinal);
            Assert.Contains("They are not missing.", text, StringComparison.Ordinal);
            Assert.Contains("[Deleted] Secrets:", text, StringComparison.Ordinal);
            Assert.Contains("No problems.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("delete the secrets folder from this drive", text, StringComparison.Ordinal);
        }
    }

    static string Line(string text, string start) => text.Split('\n').Single(l => l.StartsWith(start, StringComparison.Ordinal));
}
