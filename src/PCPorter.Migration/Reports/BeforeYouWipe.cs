using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Reports;

/// <summary>What PCPorter knows about the move when it makes the before-you-wipe list.</summary>
/// <param name="BackupVerified">The backup's copies were all read back and matched (null: not checked).</param>
/// <param name="RestoreDone">The restore ran to its end without a failed step (null: no restore here yet).</param>
/// <param name="Missing">What "Did we miss anything?" found missing (null: not run).</param>
/// <param name="PasswordsImported">Every browser password export was imported (null: there was none).</param>
/// <param name="SecretsDeleted">The secrets folder was deleted from the backup drive (null: the backup kept none).</param>
public sealed record WipeFacts(bool? BackupVerified, bool? RestoreDone, int? Missing, bool? PasswordsImported, bool? SecretsDeleted)
{
    /// <summary>The backup was made from the running old PC (false: from its drive, so live-only things are still on it).</summary>
    public bool FromRunningPc { get; init; } = true;
    /// <summary>The checklist's licence and seat steps (titles), to release on the old PC.</summary>
    public IReadOnlyList<string> Seats { get; init; } = [];
    /// <summary>Files on the old PC were encrypted with EFS (its certificate goes with the old PC).</summary>
    public bool EncryptedFiles { get; init; }
}

/// <summary>
/// "Before you wipe the old PC" (plan 10, task 5.6), BEFORE-YOU-WIPE.html: backup verified, restore checked, passkeys
/// re-enrolled, seats released, BitLocker key saved, browser passwords imported, the secrets deleted, then how to reset
/// the old PC (Settings &gt; System &gt; Recovery &gt; Reset this PC &gt; Remove everything, clean the drive) with the
/// SSD/HDD note. Steps PCPorter can see are ticked and labelled Done; the rest the owner ticks.
/// </summary>
public static class BeforeYouWipe
{
    public const string FileName = MoveFiles.BeforeYouWipe;

    public static IReadOnlyList<CheckSection> Sections(WipeFacts f)
    {
        var first = new List<CheckStep>
        {
            new("wipe/backup-verified", "The backup is checked",
                f.BackupVerified switch
                {
                    true => "Every copy on the backup drive was read back and matched the old PC.",
                    false => "Some copies did not match or were not checked: run Verify in PCPorter (or back up again) before you wipe anything.",
                    null => "The copies were not checked: run Verify in PCPorter before you wipe anything.",
                }, Known: f.BackupVerified == true),
            new("wipe/restore-checked", "Everything you need is on the new PC",
                (f.RestoreDone, f.Missing) switch
                {
                    (true, 0) => "The restore finished and \"Did we miss anything?\" found nothing missing.",
                    (_, > 0) => $"\"Did we miss anything?\" found {f.Missing} thing(s) missing: fix them first (Fix in PCPorter).",
                    (false, _) => "The restore had problems: see Migration.html and use Retry failed.",
                    _ => "Open your important files, mail and apps on the new PC, and run \"Did we miss anything?\" in PCPorter.",
                }, Known: f.RestoreDone == true && f.Missing == 0),
        };
        var accounts = new List<CheckStep>
        {
            new("wipe/passkeys", "Passkeys and Windows Hello are set up on the new PC",
                "They cannot move: set up Windows Hello on the new PC and add a passkey for it in each account that uses passkeys. Then remove the old PC from those accounts.", "ms-settings:signinoptions"),
            new("wipe/authenticator", "Authenticator codes", "If an authenticator app or security key was set up on the old PC, move it to your phone or the new PC first."),
            new("wipe/passwords", "Browser passwords are on the new PC",
                f.PasswordsImported switch
                {
                    true => "Your exported browser passwords were imported on the new PC.",
                    false => "Not all password exports were imported: import them on the new PC (PCPorter shows the steps) or turn on your browser's sync.",
                    null => f.FromRunningPc ? "Check that your browser's sync or password manager has your passwords on the new PC." : "They could not be read from the old drive: check that your browser's sync or password manager has them.",
                }, Known: f.PasswordsImported == true),
        };
        foreach (var seat in f.Seats.Distinct(StringComparer.OrdinalIgnoreCase))
            accounts.Add(new("wipe/seat-" + seat.ToLowerInvariant(), seat, "Sign out of it or deactivate it on the old PC, so the new PC can use the licence."));
        accounts.Add(new("wipe/office", "Sign the old PC out of Office and Microsoft 365", "So its licence seat is free.", "https://account.microsoft.com/services"));
        accounts.Add(new("wipe/devices", "Remove the old PC from your Microsoft account", "Its device list (Find my device, Store installs) should show only the PCs you still use.", "https://account.microsoft.com/devices"));
        var security = new List<CheckStep>
        {
            new("wipe/bitlocker", "Your BitLocker recovery key is saved", "Keep the old drive's recovery key until you are sure everything moved.", "https://aka.ms/myrecoverykey"),
        };
        if (f.EncryptedFiles)
            security.Add(new("wipe/efs", "Your EFS certificate is exported", "Encrypted (EFS) files open only with the old PC's certificate: export it there (certmgr.msc > Personal) before you wipe it."));
        if (f.SecretsDeleted is { } deleted)
            security.Add(new("wipe/secrets", "The secrets folder is deleted from the backup drive",
                deleted ? "PCPorter deleted it after the restore." : "It holds Wi-Fi passwords and keys that anyone with the drive could read: delete it in PCPorter once everything works.", Known: deleted));
        security.Add(new("wipe/keep-backup", "Keep the backup drive for a while", "Keep it (somewhere safe) for a few weeks, in case something turns out to be missing."));

        return
        [
            new("wipe-check", "First, make sure everything moved", first),
            new("wipe-accounts", "Accounts and licences", accounts),
            new("wipe-security", "Keys and the backup", security),
        ];
    }

    /// <summary>How to reset the old PC, with the SSD/HDD note (fixed text).</summary>
    public const string ResetHtml =
        "<ol class=\"todo\"><li>On the old PC: <b>Settings &gt; System &gt; Recovery &gt; Reset this PC</b>, then <b>Remove everything</b>.</li>" +
        "<li>Under <b>Additional settings</b>, turn on <b>Clean data</b> (also called \"clean the drive\"), so your files cannot be read back.</li>" +
        "<li>Follow the steps; the PC restarts a few times. When it shows the first setup screen, it is ready for its new owner. Do not sign in.</li></ol>" +
        "<p><b>SSD or hard disk?</b> On an SSD the reset with Clean data is quick and enough. On a hard disk (HDD) Clean data writes over the whole drive and can take several hours: let it finish, on mains power.</p>" +
        "<p class=\"muted\">If the old PC does not start any more, keep its drive or have it destroyed; a dead drive still holds your files.</p>";

    public static string Render(WipeFacts facts, string pageKey) =>
        ChecklistPage.Render("Before you wipe the old PC", "Before you wipe the old PC",
            "Wiping cannot be undone. Go through these steps first; the ones PCPorter could check are ticked already.",
            Sections(facts), pageKey + ":wipe", after: [("How to reset the old PC", ResetHtml)]);

    /// <summary>The facts from a restore run's journal and its backup.</summary>
    public static WipeFacts FactsOf(RestoreJournal journal, IBackupReader backup, MissCheckResult? miss)
    {
        bool? verified = backup.Meta(BackupReport.VerifyProblemsMeta) is { } p ? p == "0" && backup.Meta(BackupReport.VerifyModeMeta) == "full" : null;
        var actions = journal.Actions();
        bool? restored = actions.Count == 0 || journal.State == RunState.Pending ? null : journal.State == RunState.Done && actions.All(a => a.Status != ActionStatus.Failed);
        var passwords = actions.Where(a => a.ItemId == BrowsersItem.ItemId && a.Key.StartsWith("passwords:", StringComparison.Ordinal)).ToList();
        var secrets = BackupReport.Read<SecretsPayload>(backup, MigrationIds.Secrets, SecretsItem.PayloadKey);
        var checklist = BackupReport.Read<ChecklistPayload>(backup, ChecklistItem.ItemId, ChecklistItem.PayloadKey);
        return new WipeFacts(verified, restored, miss?.Missing, passwords.Count == 0 ? null : passwords.All(a => a.Status == ActionStatus.Done),
            secrets is { Kept: true } && backup.Kind == BackupReaderKind.Folder ? backup.Meta(SecretsCleanup.DeletedMeta) is not null : null)
        {
            FromRunningPc = checklist?.FromRunningPc ?? backup.Meta("source_kind") == "live",
            Seats = checklist?.Entries.Where(e => e.Section == "licences" && e.Id.StartsWith("licences/seat-", StringComparison.Ordinal)).Select(e => e.Title).ToList() ?? [],
            EncryptedFiles = checklist?.Entries.Any(e => e.Id == "security/efs") == true,
        };
    }
}
