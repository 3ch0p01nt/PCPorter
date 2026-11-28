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

public partial class ThumbsPage : Page
{
    readonly bool _elevated = AppInfo.IsElevated;
    readonly JobPage _job;

    const string MemoryKey = "thumbs";

    public ThumbsPage()
    {
        InitializeComponent();
        _job = new JobPage(MemoryKey, Status, Result, StartButton, CancelButton, OpenReport, busyBar: Busy, setInputsBusy: busy =>
        {
            SaveFolder.OutFolder.IsEnabled = SaveFolder.FoundDrives.IsEnabled = WebCaches.IsEnabled = FullIndex.IsEnabled = !busy;
            AllUsers.IsEnabled = !busy && _elevated;
        });
        var memory = Remembered.Pages.Get(MemoryKey);
        _ = SaveFolder.AttachAsync(memory.SaveFolder);
        Remembered.RestoreOptions(memory, ("webCaches", WebCaches), ("fullIndex", FullIndex), ("allUsers", AllUsers));
        AllUsers.IsEnabled = _elevated;
        if (!_elevated) { AllUsers.IsChecked = false; AllUsers.ToolTip = "Needs PCPorter to run as administrator."; }
        _job.ShowLastRun("Last gallery");
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        var target = SaveFolder.Folder;
        var check = CaseLocation.Check(target);
        if (!check.IsAllowed) { _job.Show("Pick another folder", check.Reason!, InfoBarSeverity.Warning); return; }

        var settings = new GalleryJobFactory.Settings(AllUsers: AllUsers.IsChecked == true && _elevated,
            Web: WebCaches.IsChecked == true, FullIndex: FullIndex.IsChecked == true);
        Remembered.Pages.Update(MemoryKey, m => m with
        {
            SaveFolder = target,
            Options = Remembered.Options(m, ("webCaches", WebCaches, true), ("fullIndex", FullIndex, true), ("allUsers", AllUsers, _elevated)),
        });
        // UI thread stays free: the job runs on a worker. Progress lines are throttled and never read out when they hold a path.
        var progress = new Progress<string>(m => _job.Status.Progress(Redactor.Redact(m)));
        await _job.RunAsync(ct => ThumbnailJob.Run(target, progress: progress, options: GalleryJobFactory.Options(settings, _elevated, progress), ct: ct), r =>
        {
            _job.Report = r.ReportPath; _job.Case = r.CaseFolder;
            var s = r.Scan.Summary;   // original-file counts are for thumbnails only (restore-point copies are merged)
            var originals = s.FolderGone > 0
                ? $"{s.DeletedOriginals:N0} with deleted originals, {s.FolderGone:N0} whose folder is gone"
                : $"{s.DeletedOriginals:N0} with deleted originals";
            var msg = $"{s.Thumbnails:N0} thumbnails ({originals}), " +
                      $"{s.Web:N0} web images, {s.Screenshots:N0} screenshots, {s.Opened:N0} opened files." +
                      (s.OnlyInRestorePoints > 0 ? $" {s.OnlyInRestorePoints:N0} thumbnails were found only in restore points." : "");
            var gaps = r.Scan.Warnings.Count;   // parts not read; the folder warnings are shown as they are, below
            var warnings = gaps + r.FolderWarnings.Count;
            var message = msg + (gaps > 0 ? $" {gaps} part{(gaps == 1 ? "" : "s")} could not be read; see the notes in the report." : "");
            _job.Show("Gallery ready", FolderWarnings.Append(message, r.FolderWarnings), warnings > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            _job.Status.Set("Gallery ready. " + msg);
            _job.RememberRun(warnings > 0 ? RunOutcome.Partial : RunOutcome.Ok, message);
        }, () =>
        {
            // The job removes its case folder (and the pictures it had copied) when it stops before the report.
            _job.Status.Set("Stopped.");
            _job.Show("Stopped", "Nothing was changed on this PC, and the pictures copied so far were removed again.", InfoBarSeverity.Warning);
            _job.RememberRun(RunOutcome.Stopped, "Stopped before the gallery was written.");
        }, "the gallery", "gallery failed", starting: "Building the gallery...", failed: err => _job.Status.Set(err.Title + "."));
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _job.Cancel();

    void OpenReport_Click(object sender, RoutedEventArgs e) => _job.OpenReport();
}
