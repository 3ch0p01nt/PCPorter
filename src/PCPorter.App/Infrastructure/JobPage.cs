using System.Windows;
using System.Windows.Controls;
using PCPorter.Core.Config;
using Serilog;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PCPorter.App.Infrastructure;

/// <summary>
/// The parts every job page shares: busy state (Start, Cancel, the busy bar, keyboard focus), Cancel, the status line,
/// the result box, the report and case-folder links, and the last run kept in the page memory. The page keeps its own
/// inputs, progress display and wording.
/// </summary>
public sealed class JobPage(string memoryKey, TextBlock status, InfoBar result, Button start, Button cancel,
    Button openReport, Button? openFolder = null, UIElement? busyBar = null, Action<bool>? setInputsBusy = null)
{
    CancellationTokenSource? _cts;

    /// <summary>The status line (Narrator hears it, see <see cref="LiveStatus"/>).</summary>
    public LiveStatus Status { get; } = new(status);

    /// <summary>The last run's report and case folder (what the links open).</summary>
    public string? Report { get; set; }
    public string? Case { get; set; }

    /// <summary>True while a job runs.</summary>
    public bool Running => _cts is not null;

    /// <summary>The last finished run, while its report still exists (otherwise it is forgotten).</summary>
    public void ShowLastRun(string label)
    {
        if (Remembered.LastRunOf(memoryKey) is not { } last) return;
        Report = last.ReportPath; Case = last.CaseFolder;
        Status.Set(PageMemoryStore.Describe(label, last));
        openReport.Visibility = Visibility.Visible;
        if (openFolder is not null) openFolder.Visibility = CaseLinks.IsCaseFolder(Case) ? Visibility.Visible : Visibility.Collapsed;
    }

    public void RememberRun(RunOutcome outcome, string summary) =>
        Remembered.Pages.Update(memoryKey, m => m with { LastRun = new LastRun(DateTime.Now, outcome, summary, Report, Case) });

    public void Show(string title, string message, InfoBarSeverity severity)
    {
        result.Title = title; result.Message = message; result.Severity = severity; result.IsOpen = true;
    }

    /// <summary>Cancel: stop after the current step.</summary>
    public void Cancel()
    {
        _cts?.Cancel();
        cancel.IsEnabled = false;
        Status.Set("Stopping after the current step...");
    }

    public void OpenReport() => CaseLinks.OpenReport(Report);
    public void OpenFolder() => CaseLinks.OpenCaseFolder(Case);

    /// <summary>
    /// Runs <paramref name="job"/> on a worker (tracked by <see cref="RunningJobs"/>, so closing the window asks first):
    /// clears the last result, shows the page busy, then calls <paramref name="done"/>, <paramref name="stopped"/> (Cancel
    /// before a result) or shows the error. <paramref name="what"/> names the output in error messages ("the report").
    /// <paramref name="starting"/> is shown once the page is busy; <paramref name="failed"/> runs first on an error (e.g. a status line). Never throws.
    /// </summary>
    public async Task RunAsync<T>(Func<CancellationToken, T> job, Action<T> done, Action stopped, string what, string logLabel,
        string? starting = null, Action<JobError>? failed = null)
    {
        Report = Case = null;
        result.IsOpen = false;
        openReport.Visibility = Visibility.Collapsed;
        if (openFolder is not null) openFolder.Visibility = Visibility.Collapsed;
        SetBusy(true);
        if (starting is not null) Status.Set(starting);
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var r = await RunningJobs.Instance.Track(cts, Task.Run(() => job(cts.Token)));
            done(r);
            openReport.Visibility = CaseLinks.IsReport(Report) ? Visibility.Visible : Visibility.Collapsed;
            if (openFolder is not null) openFolder.Visibility = CaseLinks.IsCaseFolder(Case) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { stopped(); }
        catch (Exception ex)
        {
            var err = JobErrors.Describe(ex, what, Logging.Folder);
            Status.Set(err.Title + ".");             // Narrator hears that it ended, not only the box that opened
            failed?.Invoke(err);
            if (err.Kind == JobErrorKind.CantStart) Show(err.Title, err.Message, InfoBarSeverity.Warning);
            else
            {
                Log.Error(ex, logLabel);
                Show(err.Title, err.Message, InfoBarSeverity.Error);
                RememberRun(RunOutcome.Failed, $"{err.Title}. {err.Message}");
            }
        }
        finally { SetBusy(false); cts.Dispose(); _cts = null; }
    }

    void SetBusy(bool busy)
    {
        setInputsBusy?.Invoke(busy);
        start.IsEnabled = !busy;
        cancel.IsEnabled = busy;
        if (busyBar is not null) busyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LiveStatus.FocusForJob(busy, cancel, openReport, start);
    }
}
