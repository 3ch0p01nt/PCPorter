using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Reports;

/// <param name="Written">The pages written (full paths).</param>
/// <param name="Problems">What could not be written, in plain words (the backup itself is fine).</param>
public sealed record PagesResult(IReadOnlyList<string> Written, IReadOnlyList<string> Problems);

/// <summary>
/// The pages a backup leaves in its folder (plan 5.1 pipeline: "verify -> Backup.html, HOW-TO-RESTORE.txt, winget
/// import file"), made from backup.db as a reader on the new PC sees it. A page that cannot be written never fails the
/// backup: it is reported.
/// </summary>
public static class BackupPages
{
    public static PagesResult Write(string backupFolder, BackupJobResult job, DateTimeOffset now)
    {
        var written = new List<string>();
        var problems = new List<string>();
        if (!File.Exists(BackupLayout.Db(backupFolder))) return new(written, problems);
        try
        {
            using var backup = new FolderBackupReader(backupFolder);
            void Page(string name, Func<string> write)
            {
                try { written.Add(write()); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems.Add($"{name} could not be written: {e.Message}"); }
            }
            Page(MoveFiles.Backup, () => BackupReport.Write(backupFolder, backup, new BackupReportFacts { Preflight = job.Preflight, Run = job.Run, Items = job.Items, Generated = now }));
            if (BackupReport.Read<Items.ChecklistPayload>(backup, Items.ChecklistItem.ItemId, Items.ChecklistItem.PayloadKey) is { } checklist)
                Page(MoveFiles.Checklist, () => PCPorter.Reports.ReportKit.Write(backupFolder, MoveFiles.Checklist, ChecklistPage.RenderChecklist(checklist, RestoreRuns.BackupIdOf(backup))));
            Page(MoveFiles.HowTo, () => PCPorter.Reports.ReportKit.Write(backupFolder, MoveFiles.HowTo, ManualRestore.HowTo(backup, backupFolder)));
            Page(MoveFiles.Script, () => PCPorter.Reports.ReportKit.Write(backupFolder, MoveFiles.Script, ManualRestore.Script()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problems.Add($"The backup's pages could not be made: {e.Message}");
        }
        return new(written, problems);
    }
}
