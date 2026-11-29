using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCPorter.App.Infrastructure;
using PCPorter.App.Move;
using PCPorter.Collectors.Offline;
using PCPorter.Core.Config;
using PCPorter.Core.Drives;
using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace PCPorter.App.Views;

/// <summary>
/// The restore wizard (plan 4.3, 8, 10; task 6.3): the backup (a backup folder, the old drive straight, or a disk
/// image), a pending run of it (Continue, Undo), Defender's scan, who goes where, the review tree (three-state ticks,
/// sizes, conflicts), the run (Pause, Cancel, the guided browser imports, the restore point question) and the results:
/// Migration.html, Retry failed, Undo, "Did we miss anything?" with Fix, Delete the secrets, and the sign-in step. Also
/// Finish my move for another account. The work is <see cref="RestoreSession"/>'s; this class only shows it.
/// </summary>
public partial class RestoreWizard : UserControl
{
    const string MemoryKey = "move-restore";
    const int Source = 0, Scan = 1, Pairing = 2, Review = 3, Run = 4, Results = 5;
    /// <summary>The run's step: from here on a restore is half done while its run is pending (page memory).</summary>
    public const int RunStep = Run;
    static readonly string[] Titles =
    [
        "Step 1 of 6: the backup",
        "Step 2 of 6: a virus scan of the backup",
        "Step 3 of 6: who goes where",
        "Step 4 of 6: the review (nothing is written yet)",
        "Step 5 of 6: restoring",
        "Step 6 of 6: the results",
    ];

    readonly JobPage _job;
    readonly LiveStatus _stepLive;
    readonly StackPanel[] _steps;
    readonly GuidedStepGate _guide = new();
    RestoreSession? _session;
    RestorePause? _pause;
    IReadOnlyList<ReviewNode> _tree = [];
    IReadOnlyList<RunInfo> _unfinished = [];
    int _step;
    bool _finish;

    public RestoreWizard()
    {
        InitializeComponent();
        _stepLive = new LiveStatus(StepTitle);
        _steps = [StepSource, StepScan, StepPairing, StepReview, StepRun, StepResults];
        _job = new JobPage(MemoryKey, Status, Result, NextButton, CancelButton, NoReport, null, BusyBar,
            busy => { BackButton.IsEnabled = BackToMove.IsEnabled = !busy; StepSource.IsEnabled = StepResults.IsEnabled = UnfinishedPanel.IsEnabled = !busy; });
        _guide.Asked += step => Dispatcher.BeginInvoke(() => ShowGuided(step));
    }

    public MoveTools Tools { get; set; } = null!;

    /// <summary>Back to Move to my new PC.</summary>
    public event EventHandler? Closed;

    public bool Busy => _job.Running;

    /// <summary>
    /// Opens the wizard at step 1 (a running restore is shown as it is). <paramref name="finish"/>: Finish my move for
    /// the signed-in account; <paramref name="source"/>: the backup a pending run came from, picked already.
    /// </summary>
    public void Begin(bool finish, (RestoreFrom From, string Path)? source)
    {
        if (_job.Running) return;
        Reset();
        _finish = finish;
        WizardTitle.Text = finish ? "Finish my move" : "Restore onto this PC";
        if (source is { } s)
        {
            (s.From switch { RestoreFrom.OldDrive => FromOldDrive, RestoreFrom.Image => FromImage, _ => FromFolder }).IsChecked = true;
            if (s.From == RestoreFrom.Image) ImagePath.Text = s.Path; else if (s.From == RestoreFrom.BackupFolder) BackupPath.Text = s.Path;
        }
        _ = RefreshSources(source?.From == RestoreFrom.OldDrive ? source.Value.Path : null);
        Show(Source);
    }

    /// <summary>The sign-in task's start (<c>--resume</c>): the run's backup is opened again and its last part (after the sign-in) is done.</summary>
    public async void ResumeAfterSignIn(string runId)
    {
        if (_job.Running) return;
        Reset();
        var kept = await Task.Run(() => KeptRuns.Read(Tools.Paths()));
        if (kept.FirstOrDefault(k => k.Run.RunId == runId) is not { } run || KeptRuns.SourceOf(run) is not { } source)
        {
            Show(Source);
            _job.Show("Plug in the backup", "Pick the backup this restore came from, then choose Continue it.", InfoBarSeverity.Informational);
            return;
        }
        Begin(false, source);
        var session = _session = new RestoreSession(Tools, _guide);
        Memory.Save(new WizardState(WizardState.Restore, Run) { RestoreSource = source.From, SourcePath = source.Path, RunId = runId });
        Show(Run);
        await _job.RunAsync(ct =>
        {
            session.Open(source.From, source.Path, ct);
            return session.Continue(runId, afterSignIn: true, Hooks(), ct);
        }, ShowResults, Stopped, "the restore", "restore after the sign-in failed", starting: "Finishing the restore after the sign-in...");
    }

    /// <summary>
    /// Reopens a restore whose run was still going (or stopped) when PCPorter closed (page memory): its backup is picked
    /// again; a backup folder is opened at once, which offers Continue it or Undo it for the pending run. The old drive or
    /// a disk image is only picked: Next reads it again.
    /// </summary>
    public async void Resume(WizardState state)
    {
        if (_job.Running || state.RestoreSource is not { } from || state.SourcePath is not { } path) return;
        Begin(false, (from, path));
        if (from == RestoreFrom.BackupFolder) await OpenBackup();
        else _job.Status.Set("A restore was not finished when PCPorter closed. Press Next to read the old PC's drive again and continue it.");
    }

    WizardMemory Memory => Tools.Memory;

    /// <summary>A run is going: if PCPorter closes now, the wizard reopens on it at the next start.</summary>
    void Remember(int step, string? runId = null)
    {
        if (_session is { } s) Memory.Save(new WizardState(WizardState.Restore, step) { RestoreSource = s.From, SourcePath = s.SourcePath, RunId = runId });
    }

    void Wizard_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!WizardKeys.IsBack(e) || BackButton.Visibility != Visibility.Visible || !BackButton.IsEnabled) return;
        e.Handled = true;
        Back_Click(BackButton, e);
    }

    void Tree_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (WizardKeys.ToggleSelected(ReviewTree, e)) UpdateTotals();
    }

    void Reset()
    {
        _session?.Dispose();
        _session = null;
        _tree = [];
        _unfinished = [];
        ReviewTree.ItemsSource = null;
        Result.IsOpen = false;
        MissRows.ItemsSource = null;
        MissSummary.Visibility = Visibility.Collapsed;
        UnfinishedPanel.Visibility = Visibility.Collapsed;
        OwnScan.IsChecked = false;
    }

    void Show(int step)
    {
        _step = step;
        for (int i = 0; i < _steps.Length; i++) _steps[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        _stepLive.SetAfterLayout(Titles[step]);                       // Narrator says which step this is
        BackButton.Visibility = step is Scan or Pairing or Review ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = step is Run ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = step switch { Review => "Restore now", Results => "Finish", _ => "Next" };
        PauseButton.IsEnabled = false;
        GuidedPanel.Visibility = Visibility.Collapsed;
    }

    // ---- step 1: the backup ----

    async Task RefreshSources(string? drive = null)
    {
        BackupsHint.Text = "Looking for backups and drives...";
        var (backups, drives) = await Task.Run(() => (BackupFinder.OnDrives(), Tools.FindOldDrives()));
        FoundBackups.ItemsSource = backups;
        if (BackupPath.Text.Length == 0) FoundBackups.SelectedIndex = backups.Count > 0 ? 0 : -1;
        RestoreDrives.ItemsSource = drives;
        RestoreDrives.SelectedItem = drives.FirstOrDefault(d => d.Usable && (drive is null || d.Root.Equals(drive, StringComparison.OrdinalIgnoreCase)));
        BackupsHint.Text = backups.Count == 0
            ? "No backup was found on the connected drives. Plug in the backup drive and press Refresh, or type the folder."
            : $"{backups.Count} {(backups.Count == 1 ? "backup" : "backups")} found, newest first.";
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshSources();

    void BrowseBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "The backup folder (it holds backup.db), or the drive's PCPorter folder" };
        if (dlg.ShowDialog() == true) BackupPath.Text = dlg.FolderName;
    }

    void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "The old PC's disk image", Filter = "Disk images (*.vhd, *.vhdx)|*.vhd;*.vhdx|All files|*.*" };
        if (dlg.ShowDialog() == true) ImagePath.Text = dlg.FileName;
    }

    (RestoreFrom, string)? SourceFromInputs()
    {
        if (FromOldDrive.IsChecked == true)
        {
            if (RestoreDrives.SelectedItem is DriveChoice { Usable: true } d) return (RestoreFrom.OldDrive, d.Root);
            _job.Show("Pick the old PC's drive", "Connect (and unlock) the old PC's drive, then press Refresh.", InfoBarSeverity.Warning);
            return null;
        }
        if (FromImage.IsChecked == true)
        {
            var image = ImagePath.Text.Trim();
            if (image.Length > 0 && (File.Exists(image) || Directory.Exists(image))) return (RestoreFrom.Image, image);
            _job.Show("Pick the disk image", "Choose the .vhd or .vhdx file, or the WindowsImageBackup folder.", InfoBarSeverity.Warning);
            return null;
        }
        var typed = BackupPath.Text.Trim();
        if (typed.Length > 0) return (RestoreFrom.BackupFolder, typed);
        if (FoundBackups.SelectedItem is FoundBackup b) return (RestoreFrom.BackupFolder, b.Folder);
        _job.Show("Pick the backup", "Plug in the backup drive and press Refresh, or type the backup folder.", InfoBarSeverity.Warning);
        return null;
    }

    async void Next_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case Source: await OpenBackup(); break;
            case Scan: await AfterScan(); break;
            case Pairing: await BuildReview(); break;
            case Review: await StartRun(); break;
            case Results: Close(); break;
        }
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_job.Running) return;
        Result.IsOpen = false;
        if (_step == Scan) { Reset(); Show(Source); }
        else if (_step == Pairing) Show(Scan);
        else if (_step == Review) Show(_finish ? Scan : Pairing);
    }

    void BackToMove_Click(object sender, RoutedEventArgs e) => Close();

    void Close()
    {
        if (_job.Running) return;
        Reset();
        Memory.Clear();                                   // closed by the owner (a pending run is still offered by the Move page)
        TaskbarProgress.Set(this, MoveActivity.Idle);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _job.Cancel();
        _pause?.Stop();
        _guide.Answer(false);
    }

    async Task OpenBackup()
    {
        if (SourceFromInputs() is not var (from, path)) return;
        Reset();
        var session = _session = new RestoreSession(Tools, _guide);
        await _job.RunAsync(ct =>
        {
            session.Open(from, path, ct);
            return session.Unfinished();
        }, unfinished =>
        {
            _unfinished = unfinished;
            Show(Scan);
            if (unfinished.Count > 0) ShowUnfinished(unfinished[^1]);
            else _ = RunScan();
        }, () => _job.Status.Set("Stopped."), "the backup", "opening the backup failed",
            starting: from == RestoreFrom.BackupFolder ? "Opening the backup..." : "Reading the old PC's drive (this can take a few minutes)...");
    }

    void ShowUnfinished(RunInfo run)
    {
        UnfinishedPanel.Visibility = Visibility.Visible;
        UnfinishedText.Text = run.WaitingForSignIn
            ? "Everything is done except what has to wait for a sign-out: sign out of Windows and in again, then finish it here (or it finishes by itself when PCPorter opens after the sign-in)."
            : "It was stopped, or the PC restarted while it ran. Continue it (what is done is skipped; a step left half done is taken back first), or undo everything it changed.";
        FinishAfterSignIn.Visibility = run.WaitingForSignIn ? Visibility.Visible : Visibility.Collapsed;
        ScanText.Text = "";
        NextButton.Visibility = Visibility.Collapsed;
        _job.Status.Set("A restore of this backup was not finished.");
    }

    async void ContinueRun_Click(object sender, RoutedEventArgs e) => await ContinueUnfinished(afterSignIn: false);
    async void FinishAfterSignIn_Click(object sender, RoutedEventArgs e) => await ContinueUnfinished(afterSignIn: true);

    async Task ContinueUnfinished(bool afterSignIn)
    {
        if (_session is not { } session || _unfinished.Count == 0) return;
        var runId = _unfinished[^1].RunId;
        UnfinishedPanel.Visibility = Visibility.Collapsed;
        Show(Run);
        Remember(Run, runId);
        await _job.RunAsync(ct => session.Continue(runId, afterSignIn, Hooks(), ct), ShowResults, Stopped, "the restore", "continuing the restore failed",
            starting: "Continuing the restore...");
    }

    async void UndoUnfinished_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _unfinished.Count == 0 || !ConfirmUndo()) return;
        var runId = _unfinished[^1].RunId;
        await _job.RunAsync(ct => session.Undo(runId, ct), r =>
        {
            ShowUndo(r);
            if (r.Complete) { UnfinishedPanel.Visibility = Visibility.Collapsed; _unfinished = session.Unfinished(); Memory.Clear(); }
        }, () => _job.Status.Set("Undo stopped; press Undo it again to finish it."), "the undo", "undo failed", starting: "Undoing the restore...");
    }

    async void StartNew_Click(object sender, RoutedEventArgs e)
    {
        UnfinishedPanel.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Visible;
        await RunScan();
    }

    // ---- step 2: the scan ----

    async Task RunScan()
    {
        if (_session is not { } session) return;
        ScanFindings.ItemsSource = null;
        OptInList.ItemsSource = null;
        await _job.RunAsync(ct => session.RunScan(ct), ShowScan, () => _job.Status.Set("The scan was stopped. Press Next to scan again."),
            "the scan", "the Defender scan failed", starting: "Microsoft Defender is scanning the backup (this can take a while)...");
    }

    void ShowScan(PreScanResult scan)
    {
        ScanText.Text = scan.Message;
        ScanFindings.ItemsSource = scan.Findings.Select(f => $"{f.Threat}: {f.Path} (not restored)").ToList();
        OwnScan.Visibility = scan.NeedsOwnScan || scan.OwnScanConfirmed ? Visibility.Visible : Visibility.Collapsed;
        var optIns = _session!.OptIns;
        OptInList.ItemsSource = optIns.Count == 0 ? null : optIns.Select(o => $"{o.Row.OriginalPath ?? o.Row.SourcePath}: {(o.Allowed ? "may be restored" : "not restored")} ({o.Why})").ToList();
        if (_session.OpenNotes.Count > 0) ScanFindings.ItemsSource = scan.Findings.Select(f => $"{f.Threat}: {f.Path} (not restored)").Concat(_session.OpenNotes).ToList();
        NextButton.IsEnabled = scan.CanRestore;
        _job.Status.Set(scan.CanRestore ? "The scan is done." : "Scan the backup with your antivirus first, then tick the box.");
    }

    void OwnScan_Checked(object sender, RoutedEventArgs e)
    {
        if (_session?.Scan is null) return;
        ShowScan(_session.ConfirmOwnScan());
    }

    async Task AfterScan()
    {
        if (_session is not { } session) return;
        if (session.Scan is null) { await RunScan(); return; }
        if (!session.Scan.CanRestore) { _job.Show("Scan the backup first", "Tick the box once your antivirus has scanned the backup.", InfoBarSeverity.Warning); return; }
        if (!_finish) { ShowPairs(); Show(Pairing); _job.Status.Set("Pick where each user goes."); return; }
        await _job.RunAsync(ct =>
        {
            if (session.FinishUser() is not { } old) return ((string?)null, (RestoreReview?)null);
            var plan = session.StartFinish(old, ct);
            return (old.Name, plan.Count == 0 ? null : session.ReviewOf(plan));
        }, r =>
        {
            if (r.Item1 is null) { _job.Show("Nothing waits for this account", "No user of this backup was left for this account. To restore another user's files here, use Restore onto this PC.", InfoBarSeverity.Informational); return; }
            if (r.Item2 is null) { _job.Show("Nothing is left to do", $"{r.Item1}'s move into this account is already done.", InfoBarSeverity.Success); return; }
            ReviewIntro.Text = $"Finishing {r.Item1}'s move into this account ({Tools.SignedInName}). The steps PCPorter could not do for you before are ticked; nothing is written yet.";
            ShowReview(r.Item2);
        }, () => { }, "the plan", "finish my move failed", starting: "Looking at what is left for this account...");
    }

    // ---- step 3: pairing ----

    void ShowPairs()
    {
        var session = _session!;
        PairRows.Children.Clear();
        foreach (var pair in session.Pairs)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            row.Children.Add(new System.Windows.Controls.TextBlock { Text = $"{pair.Old.Name} on the old PC", FontWeight = FontWeights.SemiBold });
            var choices = new List<(string Label, PairMode Mode, string? Sid)>();
            foreach (var a in session.Accounts) choices.Add(($"Into {a.Name}'s account on this PC", PairMode.Pair, a.Sid));
            choices.Add(($"Into a folder: C:\\{UserPairing.FromOldPc}\\{pair.Old.Name}", PairMode.Folder, null));
            choices.Add(("Later, by a new account (it signs in, then chooses Finish my move)", PairMode.FinishMyMove, null));
            choices.Add(("Leave out", PairMode.Skip, null));
            var combo = new ComboBox { ItemsSource = choices.Select(c => c.Label).ToList(), MinWidth = 420, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(combo, $"Where {pair.Old.Name}'s files and settings go");
            System.Windows.Automation.AutomationProperties.SetAutomationId(combo, "Pair-" + pair.Old.Name);
            combo.SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Mode == pair.Mode && (c.Sid is null || c.Sid.Equals(pair.Account?.Sid, StringComparison.OrdinalIgnoreCase))));
            var oldSid = pair.Old.OldSid;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex < 0) return;
                var c = choices[combo.SelectedIndex];
                try { session.ChangePair(oldSid, c.Mode, c.Sid); }
                catch (ArgumentException ex) { _job.Show("That does not work", ex.Message, InfoBarSeverity.Warning); }
                ShowPairs();
            };
            row.Children.Add(combo);
            row.Children.Add(new System.Windows.Controls.TextBlock { Text = pair.Why, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12, Margin = new Thickness(0, 4, 0, 0) });
            foreach (var f in pair.Folders.Where(f => f.Warning is not null))
            {
                row.Children.Add(new System.Windows.Controls.TextBlock { Text = f.Warning, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
                var local = new CheckBox { Content = $"Restore {f.OldName} to a folder on this PC instead (not uploaded to OneDrive)", IsChecked = f.Choice == OneDriveChoice.LocalFolder };
                var name = f.OldName;
                local.Click += (_, _) => { session.ChooseFolder(oldSid, name, local.IsChecked == true ? OneDriveChoice.LocalFolder : OneDriveChoice.Upload); ShowPairs(); };
                row.Children.Add(local);
            }
            PairRows.Children.Add(row);
        }
        if (session.Pairs.Count == 0)
            PairRows.Children.Add(new System.Windows.Controls.TextBlock { Text = "This backup has no users' files (apps and settings only).", TextWrapping = TextWrapping.Wrap });
    }

    // ---- step 4: the review ----

    async Task BuildReview()
    {
        if (_session is not { } session) return;
        ReviewIntro.Text = "This is what the restore would do. The safe choices are ticked; untick what you do not want. Nothing has been written to this PC yet.";
        await _job.RunAsync(ct => session.BuildReview(ct), ShowReview, () => _job.Status.Set("Stopped."), "the review", "the review failed",
            starting: "Working out what the restore would do (nothing is written)...");
    }

    void ShowReview(RestoreReview review)
    {
        _tree = ReviewNode.Build(review);
        // Every tick bubbles up to its item's line (its state or its "n of m ticked"), also when UI Automation toggles a box.
        foreach (var root in _tree) root.PropertyChanged += (_, _) => UpdateTotals();
        ReviewTree.ItemsSource = _tree;
        UpdateTotals();
        Show(Review);
        _job.Status.Set("Look through the review, then press Restore now.");
    }

    void ReviewCheck_Click(object sender, RoutedEventArgs e) => UpdateTotals();

    void UpdateTotals()
    {
        var (steps, bytes) = ReviewNode.Totals(_tree);
        ReviewTotals.Text = steps == 0 ? "Nothing is ticked." : $"{steps:N0} {(steps == 1 ? "step" : "steps")} ticked{(bytes > 0 ? $", {SaveDrive.Size(bytes)} of files" : "")}.";
        if (_step == Review) NextButton.IsEnabled = steps > 0 && !_job.Running;
    }

    // ---- step 5: the run ----

    RestoreHooks Hooks()
    {
        var pause = _pause = new RestorePause();
        double? lastPercent = null;
        pause.Paused += () => Dispatcher.BeginInvoke(() =>
        {
            PauseBar.IsOpen = true;
            PauseButton.Visibility = Visibility.Collapsed;
            ContinueButton.Visibility = Visibility.Visible;
            _job.Status.Set("Paused between two steps. Press Continue to go on.");
            TaskbarProgress.Set(this, MoveActivity.Paused, lastPercent);
            ContinueButton.Focus();
        });
        Dispatcher.BeginInvoke(() =>
        {
            PauseBar.IsOpen = false;
            PauseButton.Visibility = Visibility.Visible;
            PauseButton.IsEnabled = true;
            ContinueButton.Visibility = Visibility.Collapsed;
            RunLine.Text = "Getting ready (a restore point comes first)...";
            TaskbarProgress.Set(this, MoveActivity.Running);
        });
        return new RestoreHooks(pause, AskTurnOnProtection, (done, total, label) => Dispatcher.BeginInvoke(() =>
        {
            RunLine.Text = MoveRules.RestoreLine(done, total, label);
            if (total > 0) { RunBar.IsIndeterminate = false; RunBar.Maximum = total; RunBar.Value = done; }
            var pct = MoveRules.RestorePercent(done, total);
            // Narrator hears the milestones, the pauses, the guided steps and the result; the step labels can hold paths.
            if (pct is { } now && MoveRules.Milestone(lastPercent, now) is { } m) _job.Status.Set($"{m}% of the restore done.");
            else _job.Status.Show(RunLine.Text);
            if (pct is not null) lastPercent = pct;
            TaskbarProgress.Set(this, MoveActivity.Running, pct);
        }));
    }

    bool AskTurnOnProtection() => Dispatcher.Invoke(() => MessageBox.Show(Window.GetWindow(this)!,
        "System Protection is off for this PC's Windows drive, so Windows cannot make a restore point before the restore.\n\n" +
        "Turn System Protection on for C:? It uses up to 5% of the drive. If you say No, the restore can still be undone from PCPorter's own journal.",
        "Restore point", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes);

    async Task StartRun()
    {
        if (_session is not { } session) return;
        var selected = ReviewNode.Selected(_tree);
        if (selected.Count == 0) { _job.Show("Nothing is ticked", "Tick what you want to restore.", InfoBarSeverity.Warning); return; }
        Remembered.Pages.Update(MemoryKey, m => m with { Source = PageMemory.OtherDrive, DriveRoot = session.SourcePath });
        Show(Run);
        Remember(Run);
        RunBar.IsIndeterminate = true;
        await _job.RunAsync(ct => session.Run(selected, Hooks(), ct), ShowResults, Stopped, "the restore", "the restore failed",
            starting: "Restoring...", failed: _ => Show(Results));
    }

    void Stopped()
    {
        _job.Status.Set("Restore stopped.");
        _job.Show("Stopped", "What is done stays. Open Restore onto this PC again to continue the restore or undo it.", InfoBarSeverity.Warning);
        _job.RememberRun(RunOutcome.Stopped, "Stopped; continue or undo it from Restore onto this PC.");
        Remember(Results, _session?.LastRun?.RunId);       // the run stays pending: it reopens after a restart
        TaskbarProgress.Set(this, MoveActivity.Idle);
        Show(Results);
        ResultButtons(null);
    }

    void ShowGuided(GuidedStep step)
    {
        GuidedTitle.Text = step.Title;
        GuidedText.Text = step.Instructions;
        GuidedFile.Text = step.File ?? "";
        GuidedFile.Visibility = step.File is null ? Visibility.Collapsed : Visibility.Visible;
        GuidedPanel.Visibility = Visibility.Visible;
        _job.Status.Set("Your turn: " + step.Title);
        GuidedDone.Focus();
    }

    void GuidedDone_Click(object sender, RoutedEventArgs e) { GuidedPanel.Visibility = Visibility.Collapsed; _guide.Answer(true); }
    void GuidedSkip_Click(object sender, RoutedEventArgs e) { GuidedPanel.Visibility = Visibility.Collapsed; _guide.Answer(false); }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        _pause?.RequestPause();
        PauseButton.IsEnabled = false;
        _job.Status.Set("Pausing after the step being done now...");
    }

    void Continue_Click(object sender, RoutedEventArgs e)
    {
        PauseBar.IsOpen = false;
        ContinueButton.Visibility = Visibility.Collapsed;
        PauseButton.Visibility = Visibility.Visible;
        PauseButton.IsEnabled = true;
        _job.Status.Set("Continuing...");
        TaskbarProgress.Set(this, MoveActivity.Running, RunBar.IsIndeterminate || RunBar.Maximum <= 0 ? null : 100 * RunBar.Value / RunBar.Maximum);
        PauseButton.Focus();
        _pause?.Continue();
    }

    // ---- step 6: the results ----

    void ShowResults(RestoreRunResult r)
    {
        var (title, message, ok) = MoveRules.RestoreSummary(r);
        var lines = new List<string>();
        if (r.RestorePoint is { } point) lines.Add(point.Message);
        if (r.SignIn is { } signIn) lines.Add(signIn.Why);
        lines.AddRange(r.Actions.Where(a => a.Status == ActionStatus.Failed).Take(50).Select(a => $"Failed: {a.Label}: {a.Note}"));
        lines.AddRange(r.Problems);
        if (r.Pages is { } pages) lines.AddRange(pages.Problems);
        ResultLines.ItemsSource = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct().ToList();
        MissRows.ItemsSource = null;
        MissSummary.Visibility = Visibility.Collapsed;
        RunBar.IsIndeterminate = false;
        _job.Status.Set(title + ".");
        _job.Show(title, message, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        _job.RememberRun(ok ? RunOutcome.Ok : RunOutcome.Partial, $"{title}. {message}");
        if (r.State == RunState.Pending) Remember(Results, r.RunId);   // stopped, or the last part waits for a sign-in
        else Memory.Clear();
        TaskbarProgress.Set(this, MoveActivity.Idle);
        Show(Results);
        ResultButtons(r);
    }

    void ResultButtons(RestoreRunResult? r)
    {
        var live = r is not null && r.State != RunState.Undone;
        RetryFailed.Visibility = live && r!.Failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        MissCheckButton.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        SignedInAgain.Visibility = live && r!.WaitingForSignIn ? Visibility.Visible : Visibility.Collapsed;
        OpenMigration.Visibility = OpenChecklist.Visibility = OpenWipe.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteSecrets.Visibility = _session is { } s && s.Reader.Kind == BackupReaderKind.Folder ? Visibility.Visible : Visibility.Collapsed;
    }

    void OpenPage(string page)
    {
        if (_session?.LastRun is not { } run) return;
        string? copy = null;
        try { copy = _session.ReadablePage(run.RunId, page); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _job.Show("The page could not be opened", ex.Message, InfoBarSeverity.Warning); return; }
        if (copy is null || !CaseLinks.OpenPageIn(copy, Tools.ReadablePagesRoot()))
            _job.Show("The page could not be opened", $"{page} was not written for this restore.", InfoBarSeverity.Warning);
    }

    void OpenMigration_Click(object sender, RoutedEventArgs e) => OpenPage(MoveFiles.Migration);
    void OpenChecklist_Click(object sender, RoutedEventArgs e) => OpenPage(MoveFiles.Checklist);
    void OpenWipe_Click(object sender, RoutedEventArgs e) => OpenPage(MoveFiles.BeforeYouWipe);

    async void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        Show(Run);
        Remember(Run, session.LastRun?.RunId);
        await _job.RunAsync(ct => session.RetryFailed(Hooks(), ct), ShowResults, Stopped, "the restore", "retry failed", starting: "Trying the failed steps again...");
    }

    async void SignedInAgain_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { LastRun: { } run } session) return;
        Show(Run);
        Remember(Run, run.RunId);
        await _job.RunAsync(ct => session.Continue(run.RunId, afterSignIn: true, Hooks(), ct), ShowResults, Stopped, "the restore", "finishing after the sign-in failed",
            starting: "Finishing what had to wait for the sign-in...");
    }

    static bool ConfirmUndo() => MessageBox.Show(Application.Current.MainWindow!,
        "Undo this restore?\n\nEverything it changed on this PC is put back: files it added are removed, settings and files it changed come back as they were. Apps it installed stay (remove them in Settings > Apps if you want).",
        "Undo the restore", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { LastRun: { } run } session || !ConfirmUndo()) return;
        await _job.RunAsync(ct => session.Undo(run.RunId, ct), r =>
        {
            ShowUndo(r);
            if (r.Complete) Memory.Clear();
            if (session.LastRun is { } last) ResultButtons(last);
        }, () => _job.Status.Set("Undo stopped; press Undo again to finish it."), "the undo", "undo failed", starting: "Undoing the restore...");
    }

    void ShowUndo(UndoResult r)
    {
        if (r.Complete)
        {
            _job.Status.Set("The restore was undone.");
            _job.Show("Undone", $"Everything the restore changed was put back ({r.Undone:N0} changes).", InfoBarSeverity.Success);
        }
        else
        {
            _job.Status.Set("Undo did not finish.");
            _job.Show("Undo did not finish", string.Join(" ", r.Failures.Take(5)) + " Press Undo again to try the rest.", InfoBarSeverity.Warning);
        }
    }

    sealed record MissLine(MissCheckRow Row)
    {
        public string State => Row.Here ? "Here" : "Missing";
        public string Title => $"{Row.Group}: {Row.Label}";
        public string Detail => Row.Detail;
        public Visibility FixVisibility => !Row.Here && Row.Fix.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SettingVisibility => !Row.Here && Row.Setting is not null ? Visibility.Visible : Visibility.Collapsed;
        public string FixName => "Fix " + Row.Label;
        public string SettingName => "Open the setting for " + Row.Label;
    }

    async void MissCheck_Click(object sender, RoutedEventArgs e) => await CheckMissing();

    async Task CheckMissing()
    {
        if (_session is not { } session) return;
        await _job.RunAsync(ct => session.CheckMissing(ct), miss =>
        {
            MissSummary.Text = miss.Missing == 0 ? $"Everything checked is here ({miss.Rows.Count} checked)." : $"{miss.Missing} of {miss.Rows.Count} not found on this PC.";
            MissSummary.Visibility = Visibility.Visible;
            MissRows.ItemsSource = miss.Rows.OrderBy(r => r.Here).Select(r => new MissLine(r)).ToList();
            _job.Status.Set(MissSummary.Text);
        }, () => { }, "the check", "did we miss anything failed", starting: "Looking at this PC again against the backup...");
    }

    async void Fix_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session || (sender as FrameworkElement)?.DataContext is not MissLine line) return;
        Show(Run);
        Remember(Run);
        await _job.RunAsync(ct => session.Fix(line.Row.Fix, Hooks(), ct), r => { ShowResults(r); _ = CheckMissing(); }, Stopped, "the fix", "fix failed",
            starting: $"Fixing {line.Row.Label}...");
    }

    void OpenSetting_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MissLine { Row.Setting: { } uri }) return;
        if (!MoveRules.IsSettingsPage(uri)) return;
        try { using var _ = System.Diagnostics.Process.Start(CaseLinks.Explorer(uri)); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { _job.Show("Settings could not be opened", ex.Message, InfoBarSeverity.Warning); }
    }

    async void DeleteSecrets_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        SecretsCleanupPlan? plan = null;
        await _job.RunAsync(_ => session.SecretsPlan(), p => plan = p, () => { }, "the list", "the secrets list failed", starting: "Looking for the secrets...");
        if (plan is null) return;
        if (plan.Count == 0) { _job.Show("No secrets left", "There is nothing secret left to delete.", InfoBarSeverity.Success); return; }
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"Delete {plan.Count} secret files ({SaveDrive.Size(plan.Bytes)})?\n\n" +
            $"{plan.BackupFiles.Count} in the backup's secrets folder (Wi-Fi keys, password exports, keys), {plan.UndoCopies.Count} undo copies of secrets and {plan.TempFiles.Count} temporary files. " +
            (plan.UndoLost > 0 ? $"Undo can then no longer put back {plan.UndoLost} secret files. " : "") +
            "This cannot be undone. Do it once you have checked the new PC.",
            "Delete the secrets", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) { _job.Status.Set("Nothing was deleted."); return; }
        await _job.RunAsync(_ => session.DeleteSecrets(), r =>
        {
            if (r.Failures.Count == 0) _job.Show("Secrets deleted", $"{r.Deleted} files deleted.", InfoBarSeverity.Success);
            else _job.Show("Some secrets were not deleted", string.Join(" ", r.Failures.Take(5)), InfoBarSeverity.Warning);
            _job.Status.Set($"{r.Deleted} secret files deleted.");
        }, () => { }, "the secrets", "deleting the secrets failed", starting: "Deleting the secrets...");
    }
}
