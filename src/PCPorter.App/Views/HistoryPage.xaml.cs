using System.Windows;
using System.Windows.Controls;
using PCPorter.App.Infrastructure;
using PCPorter.Core;
using PCPorter.Core.Case;
using PCPorter.Core.Config;
using PCPorter.Core.Security;
using PCPorter.Reports;
using Wpf.Ui.Controls;

namespace PCPorter.App.Views;

/// <summary>
/// Web history report for this PC or another PC's drive. The rules (save folder, options, wording) live in
/// <see cref="HistorySetup"/> so the CLI and the tests share them; this page only gathers choices and shows progress.
/// </summary>
public partial class HistoryPage : Page
{
    readonly bool _elevated = AppInfo.IsElevated;
    readonly JobPage _job;
    bool? _allUsersOnThisPc, _restoreOnThisPc;     // the choices to give back when switching from another PC's drive

    const string MemoryKey = "history";
    readonly PageMemory _memory = Remembered.Pages.Get(MemoryKey);

    public HistoryPage()
    {
        InitializeComponent();
        _job = new JobPage(MemoryKey, Status, Result, StartButton, CancelButton, OpenReport, OpenFolder, Busy, busy => Inputs.IsEnabled = !busy);
        _ = SaveFolder.AttachAsync(_memory.SaveFolder);
        Remembered.RestoreOptions(_memory, ("allUsers", AllUsers), ("restorePoints", RestorePoints));
        Source.SourceChanged += (_, _) => UpdateOptions();
        UpdateOptions();
        _job.ShowLastRun("Last report");
        Loaded += async (_, _) => await Source.FirstLoadAsync(_memory, () => !_job.Running);
    }

    bool Offline => Source.IsOtherDrive;

    /// <summary>
    /// This PC: other accounts and restore points need administrator. Another PC's drive: every account is always read
    /// and restore points (which belong to the running PC) are never searched.
    /// </summary>
    void UpdateOptions()
    {
        if (Offline)
        {
            _allUsersOnThisPc ??= AllUsers.IsChecked;
            _restoreOnThisPc ??= RestorePoints.IsChecked;
            AllUsers.IsChecked = true;
            RestorePoints.IsChecked = false;
            AllUsers.IsEnabled = RestorePoints.IsEnabled = false;
            AdminHint.Text = "Another PC's drive always shows every account on it. Restore points belong to this PC, so they are not searched.";
        }
        else
        {
            if (_allUsersOnThisPc is { } a) AllUsers.IsChecked = a;
            if (_restoreOnThisPc is { } r) RestorePoints.IsChecked = r;
            _allUsersOnThisPc = _restoreOnThisPc = null;
            if (!_elevated) AllUsers.IsChecked = RestorePoints.IsChecked = false;
            AllUsers.IsEnabled = RestorePoints.IsEnabled = _elevated;
            AdminHint.Text = _elevated ? "" : "The other accounts and restore points need PCPorter to run as administrator.";
        }
        AllUsers.ToolTip = AllUsers.IsEnabled ? null : AdminHint.Text;
        RestorePoints.ToolTip = RestorePoints.IsEnabled ? null : AdminHint.Text;
    }

    void Images_Click(object sender, RoutedEventArgs e) =>
        (Application.Current.MainWindow as MainWindow)?.Nav.Navigate(typeof(ThumbsPage));

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        var choice = Offline ? Source.Picked : null;
        if (Offline && choice is not { Usable: true })
        { _job.Show("Pick a drive", "Connect (and unlock) the old PC's drive, then press Refresh.", InfoBarSeverity.Warning); return; }
        var outRoot = SaveFolder.Folder;
        if (outRoot.Length == 0) { _job.Show("Pick a folder", "Choose where to save the report, ideally on your backup drive.", InfoBarSeverity.Warning); return; }
        if (HistorySetup.SaveFolderProblem(outRoot, choice?.Root) is { } problem) { _job.Show("Pick another folder", problem, InfoBarSeverity.Warning); return; }

        // Not administrator on this PC: restore points stay "asked for" so the report says why they were not searched.
        var request = new HistoryRequest(outRoot, choice?.Root, AllUsers.IsChecked == true, Offline ? false : RestorePoints.IsChecked == true || !_elevated);
        var userChoice = !Offline && _elevated;   // otherwise both boxes are forced: keep what was remembered for this PC
        Remembered.Pages.Update(MemoryKey, m => m with
        {
            SaveFolder = outRoot, Source = Offline ? PageMemory.OtherDrive : PageMemory.ThisPc, DriveRoot = choice?.Root,
            Options = Remembered.Options(m, ("allUsers", AllUsers, userChoice), ("restorePoints", RestorePoints, userChoice)),
        });
        var progress = new Progress<string>(m => _job.Status.Set(Redactor.Redact(m)));   // the job runs on a worker; this posts back to the UI thread
        await _job.RunAsync(ct => HistorySetup.Run(request, _elevated, progress, ct: ct), r =>
        {
            _job.Report = r.ReportPath; _job.Case = r.CaseFolder;
            var s = HistoryJob.Summarize(r);
            var found = HistorySetup.Describe(s);
            var gaps = r.Scan.Warnings.Count;   // parts not read; the folder warnings are shown as they are, below
            var message = found + (gaps > 0 ? $" {gaps} part{(gaps == 1 ? "" : "s")} could not be read; the report's processing notes say which." : "");
            _job.Show(gaps > 0 ? "Report ready, with gaps" : "Report ready", FolderWarnings.Append(message, r.FolderWarnings),
                s.Warnings > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            _job.Status.Set("Report ready. " + found);
            _job.RememberRun(s.Warnings > 0 ? RunOutcome.Partial : RunOutcome.Ok, message);
        }, () =>
        {
            _job.Status.Set("Stopped.");
            _job.Show("Stopped", "Nothing was changed on the PC. A partly written case folder may remain.", InfoBarSeverity.Warning);
            _job.RememberRun(RunOutcome.Stopped, "Stopped before the report was written.");
        }, "the report", "history report failed", starting: "Building the web history report...");
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _job.Cancel();

    void OpenReport_Click(object sender, RoutedEventArgs e) => _job.OpenReport();

    void OpenFolder_Click(object sender, RoutedEventArgs e) => _job.OpenFolder();
}
