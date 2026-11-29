using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCPorter.App.Infrastructure;
using PCPorter.App.Move;
using PCPorter.Migration.Restore;
using Serilog;

namespace PCPorter.App.Views;

/// <summary>
/// Move to my new PC (plan 11, task 6.1): Back up this PC, Back up a drive from another PC, Restore onto this PC, plus
/// Finish my move when a restore on this PC left work for this account and "Continue or undo it" for a restore left
/// pending. Each entry opens its wizard in place; Back to Move returns here.
/// </summary>
public partial class MovePage : Page
{
    readonly MoveTools _tools;
    LiveStatus? _status;
    bool _seen;

    public MovePage()
    {
        InitializeComponent();
        try { _tools = MoveTools.Current; }
        catch (InvalidOperationException ex) when (MoveFixture.Requested)
        {
            // The test mode was asked for in an unsafe folder: never fall back to this PC's real tools.
            Log.Warning(ex, "the move's test mode was refused");
            Entries.IsEnabled = false;
            EntriesStatus.Text = ex.Message;
            _tools = null!;
            return;
        }
        TestModeNote.Visibility = _tools.IsTestMode ? Visibility.Visible : Visibility.Collapsed;
        Backup.Tools = _tools;
        Restore.Tools = _tools;
        Backup.Closed += (_, _) => ShowEntries();
        Restore.Closed += (_, _) => ShowEntries();
        ResumeArrived += () => { if (_seen) TakePendingResume(); };
        Loaded += async (_, _) =>
        {
            if (_seen) return;
            _seen = true;
            await RefreshOffers();
            if (PendingResume is not null) TakePendingResume();
            else await ReopenHalfDone();
        };
    }

    /// <summary>Set by the start from the sign-in task (<c>--resume &lt;run&gt;</c>): the Move page opens that run's results.</summary>
    public static string? PendingResume { get; set; }

    static event Action? ResumeArrived;

    /// <summary>
    /// The sign-in task started PCPorter while this window was open, and that start handed its run over (checked
    /// already): the restore wizard finishes it now, or once the page is first shown.
    /// </summary>
    public static void RequestResume(string runId)
    {
        PendingResume = runId;
        ResumeArrived?.Invoke();
    }

    void TakePendingResume()
    {
        if (PendingResume is not { } runId) return;
        PendingResume = null;
        if (Backup.Busy || Restore.Busy)
        {
            Announce("You signed in again, so the restore can be finished: wait for what runs now, then choose Continue it below.");
            _ = RefreshOffers();
            return;
        }
        OpenRestore(r => r.ResumeAfterSignIn(runId));
    }

    /// <summary>
    /// Page memory (plan 11): a wizard that was in the middle of a run when PCPorter closed reopens on it. A backup on
    /// its run step (Continue the backup goes on in the same folder), a restore whose run is still pending (its backup
    /// is opened again, which offers Continue it or Undo it). Anything else in the memory is forgotten.
    /// </summary>
    async Task ReopenHalfDone()
    {
        var memory = _tools.Memory;
        WizardState? state;
        try
        {
            state = await Task.Run(() =>
            {
                var saved = memory.Load();
                if (saved is null) return null;
                var half = WizardMemory.HalfDone(saved, RestoreRuns.All(_tools.Paths()), BackupWizard.RunStep, RestoreWizard.RunStep);
                if (half is null) memory.Clear();
                return half;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning(ex, "the move wizard's memory could not be checked");
            return;
        }
        if (state is null) return;
        if (state.Wizard == WizardState.Backup)
        {
            if (state.From == BackupFrom.ThisPc && !_tools.CanBackUpThisPc)
            {
                Announce("A backup of this PC was not finished. Close PCPorter and start it again as administrator to continue it.");
                return;
            }
            Log.Information("Reopening the backup that was not finished when PCPorter closed");
            Entries.Visibility = Visibility.Collapsed;
            Restore.Visibility = Visibility.Collapsed;
            Backup.Visibility = Visibility.Visible;
            Backup.Resume(state);
            Scroller.ScrollToTop();
        }
        else
        {
            Log.Information("Reopening the restore whose run was not finished when PCPorter closed");
            OpenRestore(r => r.Resume(state));
        }
    }

    void Announce(string text) => (_status ??= new LiveStatus(EntriesStatus)).Set(text);

    void ShowEntries()
    {
        Backup.Visibility = Restore.Visibility = Visibility.Collapsed;
        Entries.Visibility = Visibility.Visible;
        Scroller.ScrollToTop();
        _ = RefreshOffers();
    }

    void OpenBackup(bool thisPc)
    {
        if (Restore.Busy) { Announce("A restore is running. Wait for it to finish first."); return; }
        Entries.Visibility = Visibility.Collapsed;
        Restore.Visibility = Visibility.Collapsed;
        Backup.Visibility = Visibility.Visible;
        Backup.Begin(thisPc);
        Scroller.ScrollToTop();
    }

    void OpenRestore(Action<RestoreWizard> begin)
    {
        if (Backup.Busy) { Announce("A backup is running. Wait for it to finish first."); return; }
        Entries.Visibility = Visibility.Collapsed;
        Backup.Visibility = Visibility.Collapsed;
        Restore.Visibility = Visibility.Visible;
        begin(Restore);
        Scroller.ScrollToTop();
    }

    void BackUpThisPc_Click(object sender, RoutedEventArgs e)
    {
        if (!_tools.CanBackUpThisPc)
        {
            Announce(_tools.IsTestMode ? "The test mode never backs up this PC: use Back up a drive from another PC."
                : "Close PCPorter and start it again as administrator to back up this PC.");
            return;
        }
        OpenBackup(thisPc: true);
    }

    void BackUpDrive_Click(object sender, RoutedEventArgs e) => OpenBackup(thisPc: false);
    void RestoreHere_Click(object sender, RoutedEventArgs e) => OpenRestore(r => r.Begin(finish: false, null));
    void FinishMyMove_Click(object sender, RoutedEventArgs e) => OpenRestore(r => r.Begin(finish: true, null));

    KeptRun? _unfinished;

    void ContinueRestore_Click(object sender, RoutedEventArgs e)
    {
        var source = _unfinished is { } run ? KeptRuns.SourceOf(run) : null;
        OpenRestore(r => r.Begin(finish: false, source));
    }

    /// <summary>Finish my move and the pending restore, from the runs kept on this PC (read off the UI thread).</summary>
    async Task RefreshOffers()
    {
        IReadOnlyList<KeptRun> kept;
        try { kept = await Task.Run(() => KeptRuns.Read(_tools.Paths())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning(ex, "the restore runs kept on this PC could not be read");
            kept = [];
        }
        _unfinished = kept.LastOrDefault(k => k.Run.State == RunState.Pending);
        UnfinishedCard.Visibility = _unfinished is null ? Visibility.Collapsed : Visibility.Visible;
        if (_unfinished is { } u)
            UnfinishedText.Text = (u.Run.WaitingForSignIn
                ? "Only the last part is left: it is done after you sign out of Windows and in again. "
                : "It was stopped, or the PC restarted while it ran. ") +
                (KeptRuns.SourceOf(u) is { } s ? $"Plug in the drive with the backup ({s.Path}), then continue it or undo it." : "Plug in the drive with the backup, then continue it or undo it.");
        FinishCard.Visibility = MoveRules.FinishMyMoveWaiting(kept, _tools.SignedInSid) ? Visibility.Visible : Visibility.Collapsed;
    }
}
