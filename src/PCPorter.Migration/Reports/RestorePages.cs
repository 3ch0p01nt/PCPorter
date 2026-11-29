using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Reports;

/// <summary>
/// The pages a restore run leaves in its folder on the new PC (Migration.html and the checklists), written at the end of
/// every start of the run from its journal and the backup. A page that cannot be written never fails the restore.
/// </summary>
public static class RestorePages
{
    /// <param name="miss">"Did we miss anything?" when it was run (shown on Migration.html and counted on the before-you-wipe list).</param>
    public static PagesResult Write(string runFolder, string runId, RestoreJournal journal, IBackupReader backup, DateTimeOffset now, MissCheckResult? miss = null)
    {
        var written = new List<string>();
        var problems = new List<string>();
        void Page(string name, Func<string> write)
        {
            try { written.Add(write()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems.Add($"{name} could not be written: {e.Message}"); }
        }
        var checklist = BackupReport.Read<ChecklistPayload>(backup, ChecklistItem.ItemId, ChecklistItem.PayloadKey);
        var secrets = BackupReport.Read<SecretsPayload>(backup, MigrationIds.Secrets, SecretsItem.PayloadKey);
        var facts = new MigrationReportFacts
        {
            Generated = now, HasChecklist = checklist is not null, Miss = miss,
            SecretsDeleted = backup.Meta(SecretsCleanup.DeletedMeta) is not null,
            SecretsOnDrive = backup.Kind == BackupReaderKind.Folder && secrets is { Kept: true },
        };
        Page(MoveFiles.Migration, () => PCPorter.Reports.ReportKit.Write(runFolder, MoveFiles.Migration, MigrationReport.Render(journal, runId, facts)));
        if (checklist is not null)
            Page(MoveFiles.Checklist, () => PCPorter.Reports.ReportKit.Write(runFolder, MoveFiles.Checklist, ChecklistPage.RenderChecklist(checklist, RestoreRuns.BackupIdOf(backup))));
        Page(MoveFiles.BeforeYouWipe, () => PCPorter.Reports.ReportKit.Write(runFolder, MoveFiles.BeforeYouWipe,
            BeforeYouWipe.Render(BeforeYouWipe.FactsOf(journal, backup, miss), RestoreRuns.BackupIdOf(backup))));
        return new(written, problems);
    }

    /// <summary>
    /// Migration.html again after an undo (no backup at hand: the links stay as they were). Only when the page is there;
    /// a failure is ignored (the journal is what counts).
    /// </summary>
    public static void Refresh(string runFolder, string runId, RestoreJournal journal)
    {
        if (!File.Exists(Path.Combine(runFolder, MoveFiles.Migration))) return;
        try
        {
            var facts = new MigrationReportFacts { HasChecklist = File.Exists(Path.Combine(runFolder, MoveFiles.Checklist)) };
            PCPorter.Reports.ReportKit.Write(runFolder, MoveFiles.Migration, MigrationReport.Render(journal, runId, facts));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
