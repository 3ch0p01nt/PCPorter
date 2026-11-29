using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCPorter.App.Infrastructure;
using PCPorter.App.Move;
using PCPorter.Collectors.Offline;
using PCPorter.Core;
using PCPorter.Core.Config;
using PCPorter.Core.Drives;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using Wpf.Ui.Controls;

namespace PCPorter.App.Views;

/// <summary>
/// The backup wizard (plan 4.1, 4.2; task 6.2): what and where, the pre-flight check, the move plan preview, before you
/// back up, the run (progress, time left, Pause, Continue, Cancel, an unplugged or full drive), the read-back check and
/// the result with Backup.html and the checklist. The steps' work is <see cref="BackupSession"/>'s; this class only
/// shows it, on the job page helper.
/// </summary>
public partial class BackupWizard : UserControl
{
    const string MemoryKey = "move-backup";
    const int Source = 0, Check = 1, Preview = 2, Before = 3, Run = 4, Done = 5;
    /// <summary>The run's step: from here on a backup is half done and reopens after a restart (page memory).</summary>
    public const int RunStep = Run;
    static readonly string[] Titles =
    [
        "Step 1 of 6: what to back up, and where to",
        "Step 2 of 6: the check before copying",
        "Step 3 of 6: what moves (nothing is copied yet)",
        "Step 4 of 6: before you back up",
        "Step 5 of 6: backing up",
        "Step 6 of 6: done",
    ];

    readonly JobPage _job;
    readonly LiveStatus _stepLive;
    readonly StackPanel[] _steps;
    readonly List<(ExcludeCategory Category, CheckBox Box)> _categories = [];
    BackupSession? _session;
    BackupControl? _control;
    PreflightResult? _check;
    IReadOnlyList<ReviewNode> _tree = [];
    int _step;
    bool _thisPc, _attached;

    public BackupWizard()
    {
        InitializeComponent();
        _stepLive = new LiveStatus(StepTitle);
        _steps = [StepSource, StepCheck, StepPreview, StepBefore, StepRun, StepResult];
        _job = new JobPage(MemoryKey, Status, Result, NextButton, CancelButton, OpenReport, OpenFolder, BusyBar,
            busy => { BackButton.IsEnabled = BackToMove.IsEnabled = !busy; StepSource.IsEnabled = !busy; });
        foreach (var c in ExcludeRules.Categories.Where(c => c.CanUntick))
        {
            var box = new CheckBox { Content = c.Label, IsChecked = true, Margin = new Thickness(0, 2, 0, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(box, "Keep-" + c.Id);
            _categories.Add((c, box));
            Categories.Children.Add(box);
        }
    }

    public MoveTools Tools { get; set; } = null!;

    /// <summary>Back to Move to my new PC.</summary>
    public event EventHandler? Closed;

    public bool Busy => _job.Running;

    /// <summary>Opens the wizard (a running backup is shown as it is; otherwise it starts again at step 1).</summary>
    public void Begin(bool thisPc)
    {
        if (_job.Running) return;
        _session?.Dispose();
        _session = null;
        _check = null;
        _tree = [];
        SelectionTree.ItemsSource = null;
        _thisPc = thisPc;
        WizardTitle.Text = thisPc ? "Back up this PC" : "Back up a drive from another PC";
        ThisPcPanel.Visibility = thisPc ? Visibility.Visible : Visibility.Collapsed;
        OtherDrivePanel.Visibility = thisPc ? Visibility.Collapsed : Visibility.Visible;
        ThisPcText.Text = $"This PC ({Tools.ComputerName}): every user's files, the apps, settings, Wi-Fi and browsers. The PC stays usable while it runs.";
        Result.IsOpen = false;
        OpenReport.Visibility = OpenFolder.Visibility = Visibility.Collapsed;
        if (!_attached)
        {
            _attached = true;
            _ = SaveFolder.AttachAsync(Remembered.Pages.Get(MemoryKey).SaveFolder);
        }
        if (!thisPc) _ = RefreshDrives();
        Show(Source);
        _job.ShowLastRun("Last backup");
    }

    /// <summary>
    /// Reopens a backup that was running (or stopped) when PCPorter closed, on its run step (page memory): Continue the
    /// backup goes on in the same case folder, so what was copied is kept and only the rest is copied.
    /// </summary>
    public void Resume(WizardState state)
    {
        if (_job.Running || state.ToChoice() is not { } choice) return;
        Begin(choice.From == BackupFrom.ThisPc);
        _session = new BackupSession(Tools, choice);
        foreach (var (category, box) in _categories) box.IsChecked = !choice.LeftOut.Contains(category.Id);
        VerifyFull.IsChecked = choice.Verify == VerifyMode.Full;
        Show(Run);
        NextButton.Visibility = Visibility.Visible;
        NextButton.Content = "Continue the backup";
        RunBar.IsIndeterminate = false;
        RunBar.Value = 0;
        RunLine.Text = $"This backup was not finished when PCPorter closed ({choice.SaveRoot}). Continue it: what was copied is kept and only the rest is copied.";
        _job.Status.Set("A backup was not finished. Press Continue the backup to go on.");
        NextButton.Focus();
    }

    WizardMemory Memory => Tools.Memory;

    void Remember(BackupChoice choice, string? folder) => Memory.Save(WizardState.OfBackup(Run, choice, folder));

    void Wizard_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!WizardKeys.IsBack(e) || BackButton.Visibility != Visibility.Visible || !BackButton.IsEnabled) return;
        e.Handled = true;
        Back_Click(BackButton, e);
    }

    void Tree_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => WizardKeys.ToggleSelected(SelectionTree, e);

    void Show(int step)
    {
        _step = step;
        for (int i = 0; i < _steps.Length; i++) _steps[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        _stepLive.SetAfterLayout(Titles[step]);                       // Narrator says which step this is
        BackButton.Visibility = step is Check or Preview or Before ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = step switch { Before => "Start the backup", Run => "Start the backup", Done => "Finish", _ => "Next" };
        NextButton.Visibility = step == Run ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.IsEnabled = false;
    }

    // ---- step 1 ----

    async Task RefreshDrives()
    {
        DriveHint.Text = "Looking for drives...";
        var found = await Task.Run(Tools.FindOldDrives);
        DriveList.ItemsSource = found;
        DriveList.SelectedItem = found.FirstOrDefault(c => c.Usable);
        UpdateHint();
    }

    void UpdateHint()
    {
        if (DriveList.ItemsSource is List<DriveChoice> found) DriveHint.Text = DriveList.SelectedItem is null && found.Count == 0
            ? "No drive with another PC's Windows was found. Connect it (and unlock it), then press Refresh."
            : OldDrives.Hint(found, AppInfo.IsElevated || Tools.IsTestMode, DriveList.SelectedItem as DriveChoice);
    }

    async void RefreshDrives_Click(object sender, RoutedEventArgs e) => await RefreshDrives();
    void DriveList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateHint();

    void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "The old PC's disk image", Filter = "Disk images (*.vhd, *.vhdx)|*.vhd;*.vhdx|All files|*.*" };
        if (dlg.ShowDialog() == true) ImagePath.Text = dlg.FileName;
    }

    BackupChoice? ChoiceFromInputs()
    {
        var save = SaveFolder.Folder;
        if (save.Length == 0) { _job.Show("Pick the backup drive", "Choose the USB drive (or a folder on it) for the backup.", InfoBarSeverity.Warning); return null; }
        if (_thisPc) return new BackupChoice(BackupFrom.ThisPc, save);
        if (FromImage.IsChecked == true)
        {
            var image = ImagePath.Text.Trim();
            if (image.Length == 0 || !(File.Exists(image) || Directory.Exists(image)))
            { _job.Show("Pick the disk image", "Choose the .vhd or .vhdx file, or the WindowsImageBackup folder.", InfoBarSeverity.Warning); return null; }
            return new BackupChoice(BackupFrom.Image, save) { ImagePath = image };
        }
        if (DriveList.SelectedItem is not DriveChoice { Usable: true } drive)
        { _job.Show("Pick the old PC's drive", "Connect (and unlock) the old PC's drive, then press Refresh.", InfoBarSeverity.Warning); return null; }
        return new BackupChoice(BackupFrom.OtherDrive, save) { DriveRoot = drive.Root };
    }

    // ---- the buttons ----

    async void Next_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case Source: await StartCheck(); break;
            case Check: await StartPreview(); break;
            case Preview: ShowBefore(); break;
            case Before: await StartRun(); break;
            case Run: await StartRun(); break;            // a backup reopened after a restart: Continue the backup
            case Done: Close(); break;
        }
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_job.Running) return;
        Result.IsOpen = false;
        Show(_step switch { Check => Source, Preview => Check, Before => Preview, _ => _step });
    }

    void BackToMove_Click(object sender, RoutedEventArgs e) => Close();

    void Close()
    {
        if (_job.Running) return;
        if (_step != Run) { _session?.Dispose(); _session = null; }
        Memory.Clear();                                   // closed by the owner: nothing to reopen at the next start
        TaskbarProgress.Set(this, MoveActivity.Idle);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _job.Cancel();
    void OpenReport_Click(object sender, RoutedEventArgs e) => _job.OpenReport();
    void OpenFolder_Click(object sender, RoutedEventArgs e) => _job.OpenFolder();

    void OpenChecklist_Click(object sender, RoutedEventArgs e)
    {
        if (_session?.BackupFolder is { } folder) CaseLinks.OpenReport(Path.Combine(folder, MoveFiles.Checklist));
    }

    // ---- step 2: the pre-flight ----

    async Task StartCheck()
    {
        if (ChoiceFromInputs() is not { } choice) return;
        Remembered.Pages.Update(MemoryKey, m => m with { SaveFolder = choice.SaveRoot, Source = _thisPc ? PageMemory.ThisPc : PageMemory.OtherDrive, DriveRoot = choice.DriveRoot });
        _session?.Dispose();
        _session = new BackupSession(Tools, choice with { AcceptUncleanDrive = AcceptUnclean.IsChecked == true });
        var session = _session;
        await _job.RunAsync(_ => session.Check(), ShowCheck, () => _job.Status.Set("Stopped."), "the check", "backup pre-flight failed",
            starting: "Checking the backup drive and the old PC...");
    }

    void ShowCheck(PreflightResult r)
    {
        _check = r;
        Findings.ItemsSource = r.Findings.Select(f => new { Level = f.Level switch { PreflightLevel.Refuse => "Blocked", PreflightLevel.Warn => "Warning", _ => "Note" }, f.Message }).ToList();
        AcceptUnclean.Visibility = r.Findings.Any(f => f.Id == "old-drive-unclean") ? Visibility.Visible : Visibility.Collapsed;
        CheckSummary.Text = r.CanStart
            ? r.Findings.Count == 0 ? "Everything is ready: the drive can hold a backup." : "The backup can go ahead. Have a look at what was found:"
            : "The backup cannot start yet. What to do is below; then press Next again.";
        Show(Check);
        _job.Status.Set(r.CanStart ? "The check passed." : "The check found something to fix first.");
    }

    async void AcceptUnclean_Changed(object sender, RoutedEventArgs e)
    {
        if (_session is null || _job.Running) return;
        _session.Choice = _session.Choice with { AcceptUncleanDrive = AcceptUnclean.IsChecked == true };
        var session = _session;
        await _job.RunAsync(_ => session.Check(), ShowCheck, () => { }, "the check", "backup pre-flight failed");
    }

    // ---- step 3: the preview ----

    async Task StartPreview()
    {
        if (_session is not { } session) return;
        if (_check is { CanStart: false })
        {
            await _job.RunAsync(_ => session.Check(), ShowCheck, () => { }, "the check", "backup pre-flight failed", starting: "Checking again...");
            if (_check is { CanStart: false }) return;
        }
        await _job.RunAsync(ct => (Preview: session.MakePreview(ct), Check: session.Check(session.EstimateBytes)), r => ShowPreview(r.Preview, r.Check),
            () => _job.Status.Set("Stopped. Nothing was copied."), "the preview", "backup preview failed",
            starting: _thisPc ? "Looking at this PC (about a minute)..." : "Looking at the old PC's drive (about a minute)...");
    }

    void ShowPreview(MovePlanPreview p, PreflightResult check)
    {
        _check = check;
        var fits = p.Fits switch
        {
            true => $"It fits: it needs about {SaveDrive.Size(p.RequiredBytes ?? 0)} and the drive has {SaveDrive.Size(p.FreeBytes ?? 0)} free.",
            false => $"It does not fit: it needs about {SaveDrive.Size(p.RequiredBytes ?? 0)} but the drive has {SaveDrive.Size(p.FreeBytes ?? 0)} free. Free up space or pick a bigger drive.",
            _ => "The free space on the drive could not be read.",
        };
        PreviewSummary.Text = $"{SaveDrive.Size(p.Bytes)} of files from {p.Users.Count} {(p.Users.Count == 1 ? "user" : "users")}, about {Duration(p.EstimatedTime)} to copy. {fits}";
        PreviewUsers.ItemsSource = p.Users.Select(u => $"{u.Name}: {SaveDrive.Size(u.Bytes)}").ToList();
        int probably = p.Apps.Count(a => a.Probably);
        PreviewApps.Text = p.Apps.Count == 0 ? "Apps: none found to install again."
            : $"Apps: {p.Apps.Count} can be installed again on the new PC" + (probably > 0 ? $" ({probably} matched by name only: marked \"probably\", you choose on the new PC)." : ".");
        PreviewSkipped.ItemsSource = p.Skipped.Count == 0 ? ["Nothing."]
            : p.Skipped.GroupBy(s => s.Category).Select(g => $"{SaveDrive.Size(g.Sum(s => s.Bytes))} {Category(g.Key)}: {g.First().Reason}").ToList();
        PreviewDisks.Text = p.OldDisks.Count == 0 ? ""
            : "The old disk: " + string.Join("; ", p.OldDisks.Select(d => $"{d.Name ?? "disk"} {d.MediaType} {d.Health ?? "health unknown"}{(d.WearPercent is { } w ? $", {w}% worn" : "")}"));
        PreviewNotes.ItemsSource = p.Notes.Concat(_session!.SourceNotes).Concat(check.Findings.Where(f => f.Level != PreflightLevel.Note || f.Id == "cloud-folders").Select(f => f.Message)).Distinct().ToList();
        _tree = ReviewNode.Build(BackupTree.Build(p, _session.Choice));
        foreach (var files in _tree.Where(n => n.ItemId == PCPorter.Migration.MigrationIds.Files))
        {
            files.IsExpanded = true;                       // the users and folders are the first thing to pick
            foreach (var group in files.Children) group.IsExpanded = true;
        }
        SelectionTree.ItemsSource = _tree;
        Show(Preview);
        _job.Status.Set(check.CanStart ? "This is what the backup will do. Nothing has been copied yet." : "The check found something to fix first: see below.");
        if (!check.CanStart) NextButton.IsEnabled = false;
    }

    static string Category(string id) => id switch
    {
        "caches" => "of caches and temporary files",
        "cloud" => "kept in the cloud",
        "app-data" => "of app data that stays on the old PC",
        "rebuildable" => "of rebuildable developer folders",
        "windows" => "of Windows and program files",
        "secrets" => "of secrets (they go to the secrets folder)",
        "app-rule" => "handled by the app rules",
        "quarantine" => "of programs and macros kept out",
        _ => "other",
    };

    static string Duration(TimeSpan t) => t < TimeSpan.FromMinutes(1) ? "a minute" : MoveRules.TimeLeft(t)!.Replace("about ", "").Replace(" left", "");

    // ---- step 4: before you back up ----

    void ShowBefore()
    {
        BeforeList.Text = _thisPc
            ? "1. Browser passwords: open each browser's password page (below), choose Export and save the file in Downloads. PCPorter moves it into the backup's secrets folder and deletes the original.\n" +
              "2. Licence keys: note the keys of paid apps you cannot download again (Office from a disc, older Adobe apps).\n" +
              "3. Passkeys and Windows Hello cannot be moved: set them up again on the new PC before you wipe this one."
            : "This PC is not the old PC, so its browser passwords and Wi-Fi keys cannot be read from the drive: they go on the checklist (export them from the browser's sync or your password manager).\n" +
              "Licence keys and passkeys: see the checklist after the backup.";
        PasswordPages.Visibility = _thisPc ? Visibility.Visible : Visibility.Collapsed;
        var fs = Tools.Volumes.Read(_session!.Choice.SaveRoot)?.FileSystem;
        var warning = SecretsItem.DriveWarning(fs);
        SecretsWarning.Text = warning ?? "";
        SecretsWarning.Visibility = warning is null ? Visibility.Collapsed : Visibility.Visible;
        Show(Before);
        _job.Status.Set("Ready to back up.");
    }

    // ---- step 5: the run ----

    async Task StartRun()
    {
        if (_session is not { } session) return;
        var choice = session.Choice with
        {
            LeftOut = _categories.Where(c => c.Box.IsChecked != true).Select(c => c.Category.Id).ToHashSet(StringComparer.Ordinal),
            Verify = VerifyFull.IsChecked == true ? VerifyMode.Full : VerifyMode.Quick,
        };
        // The selection tree's ticks (a backup reopened after a restart has no tree: it keeps the picks it was started with).
        if (_tree.Count > 0 && session.Preview is { } preview) choice = BackupTree.Apply(choice, preview, ReviewNode.Ticks(_tree));
        session.Choice = choice;
        Remember(choice, null);
        var control = _control = new BackupControl();
        control.Paused += pause => Dispatcher.BeginInvoke(() => ShowPause(pause));
        double? lastPercent = null;
        bool folderKept = false;
        var progress = new Progress<BackupProgress>(p =>
        {
            RunLine.Text = MoveRules.BackupLine(p);
            var pct = MoveRules.Percent(p);
            if (pct is { } v) { RunBar.IsIndeterminate = false; RunBar.Value = v; }
            else RunBar.IsIndeterminate = p.Phase is not (BackupPhase.Paused or BackupPhase.Done);
            // Narrator hears the milestones (25, 50, 75%), the pauses and the result, not every line.
            if (pct is { } now && MoveRules.Milestone(lastPercent, now) is { } m) _job.Status.Set(MoveRules.BackupMilestone(m, p.Remaining));
            else _job.Status.Show(RunLine.Text);
            if (pct is not null) lastPercent = pct;
            if (p.Phase != BackupPhase.Paused) TaskbarProgress.Set(this, MoveActivity.Running, pct);
            if (!folderKept && session.BackupFolder is { } folder) { folderKept = true; Remember(choice, folder); }
        });
        Show(Run);
        PauseBar.IsOpen = false;
        ContinueButton.Visibility = Visibility.Collapsed;
        PauseButton.Visibility = Visibility.Visible;
        RunBar.IsIndeterminate = true;
        RunLine.Text = "Starting...";
        TaskbarProgress.Set(this, MoveActivity.Running);
        await _job.RunAsync(ct =>
        {
            Dispatcher.BeginInvoke(() => PauseButton.IsEnabled = true);
            return session.Run(control, progress, ct);
        }, Finished, () =>
        {
            _job.Status.Set("Backup stopped.");
            _job.Show("Stopped", "What was copied is kept: start the backup again on the same drive to go on.", InfoBarSeverity.Warning);
            _job.RememberRun(RunOutcome.Stopped, "Stopped; start it again on the same drive to go on.");
            Remember(choice, session.BackupFolder);        // half done: it reopens after a restart
            Show(Done);
        }, "the backup", "backup failed", starting: "Backing up...", failed: _ => Show(Done));
        TaskbarProgress.Set(this, MoveActivity.Idle);
        PauseButton.IsEnabled = false;
        _control = null;
    }

    void ShowPause(BackupPause pause)
    {
        PauseBar.Title = pause.Kind switch { PauseKind.TargetGone => "The backup drive is gone", PauseKind.DiskFull => "The backup drive is full", _ => "Paused" };
        PauseBar.Message = pause.Message + (pause.Kind switch
        {
            PauseKind.TargetGone => " Plug the same drive back in, then press Continue.",
            PauseKind.DiskFull => " Free up space on the drive (or press Cancel and pick another drive), then press Continue.",
            _ => " Press Continue to go on.",
        });
        PauseBar.IsOpen = true;
        PauseButton.Visibility = Visibility.Collapsed;
        ContinueButton.Visibility = Visibility.Visible;
        _job.Status.Set(PauseBar.Title + ". " + pause.Kind switch
        {
            PauseKind.TargetGone => "Plug the same drive back in, then press Continue.",
            PauseKind.DiskFull => "Free up space on the drive, then press Continue.",
            _ => "Press Continue to go on.",
        });
        TaskbarProgress.Set(this, pause.Kind == PauseKind.Owner ? MoveActivity.Paused : MoveActivity.Blocked, RunBar.IsIndeterminate ? null : RunBar.Value);
        ContinueButton.Focus();
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        _control?.RequestPause();
        PauseButton.IsEnabled = false;
        _job.Status.Set("Pausing after the files being copied now...");
    }

    void Continue_Click(object sender, RoutedEventArgs e)
    {
        PauseBar.IsOpen = false;
        ContinueButton.Visibility = Visibility.Collapsed;
        PauseButton.Visibility = Visibility.Visible;
        PauseButton.IsEnabled = true;
        _job.Status.Set("Continuing...");
        TaskbarProgress.Set(this, MoveActivity.Running, RunBar.IsIndeterminate ? null : RunBar.Value);
        PauseButton.Focus();
        _control?.Continue();
    }

    // ---- step 6: the result ----

    void Finished(BackupJobResult r)
    {
        var folder = _session?.BackupFolder;
        _job.Case = folder;
        _job.Report = folder is null ? null : Path.Combine(folder, MoveFiles.Backup);
        var (title, message, ok) = MoveRules.BackupSummary(r);
        var lines = new List<string>();
        lines.AddRange(r.Items.Where(i => !i.Ok).Select(i => $"{ReviewNode.ItemLabel(i.Id)}: {i.Error}"));
        lines.AddRange(r.Items.SelectMany(i => i.Notes));
        if (r.Pages is { } pages) lines.AddRange(pages.Problems);
        lines.AddRange(r.Preflight.Findings.Where(f => f.Level == PreflightLevel.Warn).Select(f => f.Message));
        ResultLines.ItemsSource = lines.Distinct().ToList();
        OpenChecklist.Visibility = folder is not null && File.Exists(Path.Combine(folder, MoveFiles.Checklist)) ? Visibility.Visible : Visibility.Collapsed;
        RunBar.IsIndeterminate = false;
        RunBar.Value = r.Run is null ? 0 : 100;
        _job.Status.Set(title + ".");
        _job.Show(title, message, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        _job.RememberRun(ok ? RunOutcome.Ok : r.Run is null ? RunOutcome.Failed : RunOutcome.Partial, $"{title}. {message}");
        // A paused or stopped run is half done and reopens after a restart; a finished one (even with problems) is not.
        if (r.Run is { } run && (run.Pause is not null || run.Cancelled) && _session is { } s) Remember(s.Choice, folder);
        else Memory.Clear();
        Show(Done);
    }
}
