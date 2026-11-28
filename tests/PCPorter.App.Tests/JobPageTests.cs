using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCPorter.App.Infrastructure;
using PCPorter.Core.Case;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PCPorter.App.Tests;

/// <summary>The shared job-page parts: busy state while a job runs, Cancel, and the three ways a run ends.</summary>
public class JobPageTests
{
    sealed class Ui
    {
        public readonly TextBlock Status = new();
        public readonly InfoBar Result = new();
        public readonly Button Start = new(), Cancel = new(), OpenReport = new(), OpenFolder = new();
        public readonly ProgressBar Busy = new() { Visibility = Visibility.Collapsed };
        public bool? InputsBusy;
        public JobPage Page() => new("jobpage-test", Status, Result, Start, Cancel, OpenReport, OpenFolder, Busy, b => InputsBusy = b);
    }

    /// <summary>Runs <paramref name="body"/> on an STA thread with a WPF dispatcher, so awaits come back to the "UI thread".</summary>
    static void OnUiThread(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { await body(); }
                catch (Exception e) { failure = e; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the UI thread did not finish");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void A_finished_job_shows_busy_while_it_runs_and_hands_over_its_result() => OnUiThread(async () =>
    {
        var ui = new Ui();
        var job = ui.Page();
        using var release = new SemaphoreSlim(0);
        int? got = null;
        var run = job.RunAsync(_ => { release.Wait(); return 42; }, r => got = r, () => throw new InvalidOperationException("not stopped"),
            "the report", "test", starting: "Working...");

        Assert.True(job.Running);
        Assert.False(ui.Start.IsEnabled);
        Assert.True(ui.Cancel.IsEnabled);
        Assert.Equal(Visibility.Visible, ui.Busy.Visibility);
        Assert.True(ui.InputsBusy);
        Assert.Equal("Working...", ui.Status.Text);

        release.Release();
        await run;
        Assert.Equal(42, got);
        Assert.False(job.Running);
        Assert.True(ui.Start.IsEnabled);
        Assert.False(ui.Cancel.IsEnabled);
        Assert.Equal(Visibility.Collapsed, ui.Busy.Visibility);
        Assert.False(ui.InputsBusy);
        Assert.Equal(Visibility.Collapsed, ui.OpenReport.Visibility);     // no report on disk: no link
    });

    [Fact]
    public void Cancel_stops_the_job_and_calls_stopped() => OnUiThread(async () =>
    {
        var ui = new Ui();
        var job = ui.Page();
        var stopped = false;
        var run = job.RunAsync(ct => { ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)); ct.ThrowIfCancellationRequested(); return 0; },
            _ => throw new InvalidOperationException("not done"), () => stopped = true, "the report", "test");

        job.Cancel();
        Assert.False(ui.Cancel.IsEnabled);
        Assert.Equal("Stopping after the current step...", ui.Status.Text);
        await run;
        Assert.True(stopped);
        Assert.True(ui.Start.IsEnabled);
    });

    [Fact]
    public void A_job_that_cannot_start_shows_why_as_a_warning() => OnUiThread(async () =>
    {
        var ui = new Ui();
        var job = ui.Page();
        JobError? seen = null;
        await job.RunAsync<int>(_ => throw new CaseLocationRejectedException("Pick another folder."), _ => { }, () => { },
            "the report", "test", failed: e => seen = e);

        Assert.Equal(JobErrorKind.CantStart, seen?.Kind);
        Assert.True(ui.Result.IsOpen);
        Assert.Equal(InfoBarSeverity.Warning, ui.Result.Severity);
        Assert.Equal("Pick another folder.", ui.Result.Message);
        Assert.True(ui.Start.IsEnabled);
    });
}
