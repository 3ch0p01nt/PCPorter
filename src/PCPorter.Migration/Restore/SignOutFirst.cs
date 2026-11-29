using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>
/// The sign-out-first group (plan 7.4, 7.5, 8; task 4.6). Two kinds of work wait for the paired user's next sign-in:
/// the actions of the <see cref="Items.RestorePhase.AfterSignIn"/> phase (desktop icon positions, set in the running
/// Explorer), and the one-time policies the pins restore writes (Start pins through ConfigureStartPins, the taskbar
/// layout XML through StartLayoutFile): Windows applies them at that sign-in, and because they are lasting policies
/// that would replace the owner's own pins later, they are taken back right after it, exactly as undo would. The
/// sign-in task stays until both are done (<see cref="RestoreRun"/>).
/// </summary>
public static class SignOutFirst
{
    /// <summary>The user's Explorer policy key (HKEY_USERS\&lt;SID&gt;\...): user scope, so another account's pins are never touched.</summary>
    public const string PolicyKey = @"Software\Policies\Microsoft\Windows\Explorer";
    public const string ConfigureStartPins = "ConfigureStartPins", StartLayoutFile = "StartLayoutFile", LockedStartLayout = "LockedStartLayout";
    /// <summary>The taskbar layout file, in the paired profile (relative to it).</summary>
    public const string TaskbarXml = Settings.SettingsWrite.SettingsFiles + @"\TaskbarLayoutModification.xml";
    /// <summary>Journal meta of a run that waits for the sign-in: "signin" while it waits.</summary>
    public const string WaitingMeta = "waiting";

    static readonly string[] OneTimeNames = [ConfigureStartPins, StartLayoutFile, LockedStartLayout];

    /// <summary>A one-time policy row: a pins policy value in the user's Explorer policy key, or the taskbar layout file.</summary>
    public static bool IsOneTime(JournalStep s) =>
        s.Kind == JournalStep.Value && s.Root == RegistryRoot.User && string.Equals(s.Key, PolicyKey, StringComparison.OrdinalIgnoreCase)
            && OneTimeNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase)
        || s.Kind == JournalStep.File && s.Target.EndsWith("\\" + TaskbarXml, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the run wrote one-time policies that are still in place.</summary>
    public static bool HasOneTime(RestoreJournal journal) => journal.Rows().Any(r => r.State is RowState.Pending or RowState.Done && IsOneTime(r.Step));

    /// <summary>
    /// After the sign-in that applied them: the one-time policies go, as undo takes them back (a value the user had
    /// before comes back, one that was not there is removed); their rows are marked undone, so a later undo of the run
    /// does not touch them again. A key or folder they made stays (empty) until the run's undo, which removes it.
    /// </summary>
    /// <param name="target">The new PC, not journalled.</param>
    public static UndoResult RemoveOneTime(RestoreJournal journal, UndoStore store, ITargetSystem target, CancellationToken ct = default) =>
        RestoreUndo.ApplyRows(journal, store, target, new UndoServices(), r => IsOneTime(r.Step), ct);
}
