namespace PCPorter.Migration.Reports;

/// <summary>
/// The names of the pages and files a move leaves for the owner. In the backup folder: Backup.html, CHECKLIST.html,
/// HOW-TO-RESTORE.txt and restore-manual.ps1 (the manual path when PCPorter cannot run, plan 9). In a restore run's
/// folder on the new PC: Migration.html, CHECKLIST.html and BEFORE-YOU-WIPE.html.
/// </summary>
public static class MoveFiles
{
    public const string Backup = "Backup.html";
    public const string Migration = "Migration.html";
    public const string Checklist = "CHECKLIST.html";
    public const string BeforeYouWipe = "BEFORE-YOU-WIPE.html";
    public const string HowTo = "HOW-TO-RESTORE.txt";
    public const string Script = "restore-manual.ps1";
}
