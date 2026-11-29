using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using PCPorter.App.Infrastructure;
using PCPorter.Core;
using PCPorter.Core.Cli;
using PCPorter.Core.Security;
using PCPorter.Core.Snapshots;
using Serilog;

namespace PCPorter.App;

/// <summary>
/// The entry point (StartupObject in the project file). It runs before the <see cref="App"/> object exists, because
/// creating it already loads WPF's native DLLs: a missing one would crash before <c>OnStartup</c> could say why.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        App.HardenDllSearch();
        // Started from inside the zip, or a native DLL is gone (antivirus): say what to do in plain words.
        if (!StartupCheck.Passes(cli: args.Length > 0 && !IsResume(args))) return ExitCodes.Failed;

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    /// <summary>The sign-in task's start (plan 8): <c>--resume &lt;run&gt;</c> opens the window on the restore's results, not the command line.</summary>
    public static bool IsResume(string[] args) => args is ["--resume", { Length: > 0 }];
}

public partial class App : Application
{
    SingleInstance? _singleInstance;

    const uint LOAD_LIBRARY_SEARCH_APPLICATION_DIR = 0x200, LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;

    /// <summary>Elevated app: never load DLLs from the current folder or PATH (DLL hijacking). First thing at start-up.</summary>
    internal static void HardenDllSearch()
    {
        SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_APPLICATION_DIR);
        SetDllDirectory("");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        bool resume = Program.IsResume(e.Args);
        bool cli = e.Args.Length > 0 && !resume;

        if (cli) ConsoleAttach.Apply();   // the caller's console, for each stream that is not redirected

        // Elevated, the log folder must be admin-only (AppFolders); when it cannot be made safe PCPorter stops here
        // with a clear message instead of crashing on its first log line.
        try { Logging.Init(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = Logging.StartFailure(ex);
            if (cli) Console.Error.WriteLine(message);
            else MessageBox.Show(message, "PCPorter", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(ExitCodes.Failed);
            return;
        }

        // With arguments: run as a command-line tool and exit with a documented code.
        if (cli)
        {
            var elevated = AppInfo.IsElevated;
            var code = CliApp.Run(e.Args, elevated,
            [
                ThumbsCommand.Create(elevated, (s, p) => PCPorter.Reports.GalleryJobFactory.Options(s, elevated, p)),
                HistoryCommand.Create(elevated),
                ScanCommand.Create(elevated),
                SelfTestCommand.Create(elevated),
                .. MoveCommands.Create(elevated, () => Move.MoveTools.Current),
            ]);
            Log.Information("CLI command {Command} exited with {Code}", e.Args[0], code);   // arguments may hold secrets: never log them
            Shutdown(code);
            return;
        }

        // The sign-in task's start checks its run first: only a run it may continue is handed to a PCPorter already open.
        string? why = resume ? ResumeCheck(e.Args[1]) : null;
        var request = resume && why is null ? ResumeRequest.Of(e.Args[1]) : null;
        _singleInstance = SingleInstance.TryClaim(r => Dispatcher.BeginInvoke(() => { BringForward(); if (r is not null) TakeResume(r); }),
            SingleInstance.DefaultName, request, null);
        if (_singleInstance is null)
        {
            Log.Information(request is null ? "PCPorter is already running: asked it to come forward" : "PCPorter is already running: handed restore run {Run} to it", e.Args.ElementAtOrDefault(1));
            Shutdown(0);
            return;
        }

        CrashHandler.Install(this);
        base.OnStartup(e);
        Log.Information("PCPorter started");
        if (resume) PrepareResume(e.Args[1], why);
        else if (HalfDoneMove()) PCPorter.App.MainWindow.FirstPage = typeof(Views.MovePage);
        new MainWindow().Show();
        if (AppInfo.IsElevated) _ = Task.Run(CleanUpShadowCopies);
    }

    /// <summary>
    /// The sign-in task started PCPorter to finish a restore: only a pending run, and only from the admin-only, hash-checked
    /// copy (hard rule 13). Otherwise the app opens as usual and the owner continues from Move to my new PC.
    /// </summary>
    static void PrepareResume(string runId, string? why)
    {
        Views.MovePage.PendingResume = why is null ? runId : null;
        PCPorter.App.MainWindow.FirstPage = typeof(Views.MovePage);
        if (why is null) Log.Information("Started by the sign-in task: finishing restore run {Run}", runId);
        else Log.Warning("Started by the sign-in task, but the restore is not continued by itself: {Why}", why);
    }

    /// <summary>Why this start may not continue <paramref name="runId"/> by itself; null when it may (see <see cref="Move.RestoreSession.ResumeRefusal"/>).</summary>
    static string? ResumeCheck(string runId, bool handedOver = false)
    {
        try
        {
            var paths = Move.MoveTools.Current.Paths();
            // Handed over by the sign-in task's start, which checked its own EXE: here the admin-only copy's hash is checked again.
            var exe = handedOver ? Path.Combine(paths.BinFolder, PCPorter.Migration.Restore.SignInTask.ExeName) : Environment.ProcessPath;
            return Move.RestoreSession.ResumeRefusal(paths, runId, exe, PCPorter.Migration.Restore.AdminOwnership.Instance);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The sign-in task started PCPorter while it was already open (task 6.5): that start handed its run over, and this
    /// window continues it on the Move page, after checking the run again (anyone signed in can leave a request).
    /// </summary>
    void TakeResume(string request)
    {
        if (ResumeRequest.RunOf(request) is not { } runId) { Log.Warning("Another start left a request PCPorter does not know; ignored"); return; }
        if (ResumeCheck(runId, handedOver: true) is { } why) { Log.Warning("Restore run {Run} was handed over, but is not continued by itself: {Why}", runId, why); return; }
        Log.Information("The sign-in task's start handed over restore run {Run}: finishing it here", runId);
        (MainWindow as MainWindow)?.ShowMovePage();
        Views.MovePage.RequestResume(runId);
    }

    /// <summary>A move wizard was in the middle of a run when PCPorter closed: the Move page opens first and reopens it.</summary>
    static bool HalfDoneMove()
    {
        try
        {
            var tools = Move.MoveTools.Current;
            return Move.WizardMemory.HalfDone(tools.Memory.Load(), PCPorter.Migration.Restore.RestoreRuns.All(tools.Paths()),
                Views.BackupWizard.RunStep, Views.RestoreWizard.RunStep) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning(ex, "the move wizard's memory could not be checked at start-up");
            return false;
        }
    }

    /// <summary>Another start asked: restore and activate the open window.</summary>
    void BringForward()
    {
        if (MainWindow is not { } w) return;
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
        w.Topmost = true;    // Activate alone may only flash the taskbar button
        w.Topmost = false;
        w.Focus();
    }

    /// <summary>Log-off or shut-down: no dialog is possible, so stop any job and give it a few seconds to clean up.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (RunningJobs.Instance.Any)
        {
            Log.Information("Windows is ending the session ({Reason}): stopping the running job", e.ReasonSessionEnding);
            if (!RunningJobs.Instance.StopAll(TimeSpan.FromSeconds(5))) Log.Warning("A job did not stop before the session ended");
        }
        base.OnSessionEnding(e);
    }

    /// <summary>Temporary shadow copies left by a PCPorter run that crashed or was killed (only ones PCPorter made).</summary>
    static void CleanUpShadowCopies()
    {
        try
        {
            var removed = new VssSnapshotProvider().CleanUpStale();
            if (removed > 0) Log.Information("Removed {Count} shadow copies left behind by an earlier PCPorter run", removed);
        }
        catch (Exception ex) { Log.Warning(ex, "Could not check for shadow copies left behind by an earlier run"); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        Logging.Close();
        base.OnExit(e);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetDefaultDllDirectories(uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetDllDirectory(string path);
}
