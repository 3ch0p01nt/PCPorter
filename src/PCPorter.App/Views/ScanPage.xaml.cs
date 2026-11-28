using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCPorter.App.Infrastructure;
using PCPorter.Collectors;
using PCPorter.Core;
using PCPorter.Core.Case;
using PCPorter.Core.Config;
using PCPorter.Core.Security;
using PCPorter.Reports;
using Wpf.Ui.Controls;

namespace PCPorter.App.Views;

public partial class ScanPage : Page
{
    public sealed class Card(string title) : INotifyPropertyChanged
    {
        string _state = "Waiting";
        public string Title { get; } = title;
        public string State { get => _state; set { _state = value; PropertyChanged?.Invoke(this, new(nameof(State))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    readonly ObservableCollection<Card> _cards = [];
    readonly bool _elevated = AppInfo.IsElevated;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly JobPage _job;
    DateTime _startedAt;

    const string MemoryKey = "scan";
    readonly PageMemory _memory = Remembered.Pages.Get(MemoryKey);

    public ScanPage()
    {
        InitializeComponent();
        _job = new JobPage(MemoryKey, Step, Result, StartButton, CancelButton, OpenReport, OpenFolder, setInputsBusy: busy => Inputs.IsEnabled = !busy);
        Cards.ItemsSource = _cards;
        _ = SaveFolder.AttachAsync(_memory.SaveFolder);
        _timer.Tick += (_, _) => Elapsed.Text = $"Elapsed {DateTime.Now - _startedAt:mm\\:ss}";
        _job.ShowLastRun("Last check");
        Loaded += async (_, _) => await Source.FirstLoadAsync(_memory, () => !_job.Running);
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        var choice = Source.IsOtherDrive ? Source.Picked : null;
        if (Source.IsOtherDrive && choice is not { Usable: true })
        { _job.Show("Pick a drive", "Connect (and unlock) the old PC's drive, then press Refresh.", InfoBarSeverity.Warning); return; }
        var offline = choice?.Root;
        if (offline is null && !_elevated) { _job.Show("Administrator rights needed", "Close PCPorter and start it again as administrator to check this PC.", InfoBarSeverity.Warning); return; }
        var outRoot = SaveFolder.Folder;
        // Same check the scan job makes (by volume, so subst letters and mount points count as the drive being checked);
        // asked here too so the person gets the answer before anything starts.
        var check = CaseLocation.Check(outRoot, offline);
        if (!check.IsAllowed) { _job.Show("Pick another folder", check.Reason!, InfoBarSeverity.Warning); return; }

        Remembered.Pages.Update(MemoryKey, m => m with
        { SaveFolder = outRoot, Source = offline is null ? PageMemory.ThisPc : PageMemory.OtherDrive, DriveRoot = offline });
        _cards.Clear();
        Banner.IsOpen = false;
        _startedAt = DateTime.Now; _timer.Start();
        var progress = new Progress<ScanProgress>(p =>
        {
            var card = _cards.FirstOrDefault(c => c.Title == p.Collector) ?? AddCard(p.Collector);
            if (p.Status is null)
            {
                card.State = "Checking...";
                _job.Status.Set($"Step {p.Step} of {p.Total}: {p.Collector}");
            }
            else card.State = Describe(p.Status.Value, p.Items);
        });
        await _job.RunAsync(ct => ScanSetup.Run(outRoot, new ScanJobOptions(offline, false, _elevated), progress, ct), Finished, () =>
        {
            _job.Status.Set("Scan stopped."); _job.Show("Stopped", "Nothing was changed on the PC.", InfoBarSeverity.Warning);
            _job.RememberRun(RunOutcome.Stopped, "Stopped before the report was written.");
        }, "the results", "scan failed");
        _timer.Stop();
    }

    void Finished(ScanJobResult r)
    {
        _job.Report = r.ReportPath; _job.Case = r.CaseFolder;
        foreach (var run in r.Run.Runs)
            (_cards.FirstOrDefault(c => c.Title == run.Collector) ?? AddCard(run.Collector)).State = Describe(run.Status, run.Items);

        var f = ScanSetup.CountFindings(r);
        var folderWarnings = FolderWarnings.Of(r);
        if (r.Run.Cancelled)
        {
            _job.Status.Set("Scan stopped.");
            _job.Show("Stopped", FolderWarnings.Append("The scan was stopped before the end. The report shows what was checked so far. Nothing on the PC was changed.", folderWarnings), InfoBarSeverity.Warning);
            _job.RememberRun(RunOutcome.Stopped, "Stopped before the end; the report shows what was checked so far.");
        }
        else
        {
            var finished = f.WorthALook == 0 ? "Scan finished. Nothing stood out."
                : $"Scan finished. {f.WorthALook} {(f.WorthALook == 1 ? "thing is" : "things are")} worth a look.";
            var gaps = r.Outcome is not ScanOutcome.Ok;
            var detail = r.CheckedWithLimits
                ? "Checked from the drive. Antivirus state and hardware health can only be read on a running PC."
                : gaps ? "Some parts could not be checked; the report says which and why." : "All parts were checked.";
            _job.Status.Set(finished);
            Banner.IsOpen = f.WorthALook > 0;
            _job.Show("Done", FolderWarnings.Append(detail, folderWarnings),
                gaps || folderWarnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            _job.RememberRun(gaps ? RunOutcome.Partial : RunOutcome.Ok, $"{finished} {detail}");
        }
    }

    static string Describe(CollectorStatus s, int items) => s switch
    {
        CollectorStatus.Ok => $"Done - {items} found",
        CollectorStatus.Partial => $"Partly done - {items} found",
        CollectorStatus.SkippedOffline => "Not available for another PC's drive",
        CollectorStatus.Cancelled => "Stopped",
        CollectorStatus.TimedOut => "Took too long and was skipped",
        _ => "Couldn't finish this part - details are in the report",
    };

    Card AddCard(string title) { var c = new Card(title); _cards.Add(c); return c; }

    void Cancel_Click(object sender, RoutedEventArgs e) => _job.Cancel();
    void OpenReport_Click(object sender, RoutedEventArgs e) => _job.OpenReport();
    void OpenFolder_Click(object sender, RoutedEventArgs e) => _job.OpenFolder();
}
