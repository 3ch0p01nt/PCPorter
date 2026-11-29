using System.IO;
using System.Runtime.InteropServices;
using Serilog;

namespace PCPorter.App.Infrastructure;

/// <summary>
/// One PCPorter window per sign-in session. The first start owns a <c>Local\</c> mutex and waits on a named event; a
/// second start sets that event (so the first window comes forward) and exits quietly. <c>Local\</c>, not
/// <c>Global\</c>: another person signed in on the same PC (fast user switching, Remote Desktop) can still use PCPorter.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultName = "PCPorter-7d1f6a2e";
    /// <summary>The longest request a later start can hand over (a few words, such as "resume &lt;run id&gt;").</summary>
    public const int MaxRequest = 200;

    readonly Mutex _mutex;
    readonly EventWaitHandle _show;
    readonly ManualResetEvent _stop = new(false);
    readonly Thread _listener;

    SingleInstance(Mutex mutex, EventWaitHandle show, Action<string?> onShowRequested, string requestFile)
    {
        _mutex = mutex;
        _show = show;
        // A thread of its own, not a thread pool wait: a restore run can keep every pool thread busy at full CPU, and the
        // pool adds no threads then, so a pool callback (the sign-in task's hand-off) could wait until the run is done.
        _listener = new Thread(() => Listen(onShowRequested, requestFile)) { IsBackground = true, Name = "PCPorter single instance" };
        _listener.Start();
    }

    void Listen(Action<string?> onShowRequested, string requestFile)
    {
        var handles = new WaitHandle[] { _show, _stop };
        while (WaitHandle.WaitAny(handles) == 0)
        {
            try { onShowRequested(TakeRequest(requestFile)); }
            catch (Exception ex) { Log.Error(ex, "Another PCPorter start could not be handled"); }
        }
    }

    /// <summary>
    /// The first start gets an instance (keep it until exit); <paramref name="onShowRequested"/> then runs on a listener
    /// thread of its own (never the thread pool) each time another start asks. A later start gets null after asking the first one to come forward.
    /// </summary>
    public static SingleInstance? TryClaim(Action onShowRequested, string name = DefaultName) => TryClaim(_ => onShowRequested(), name, null, null);

    /// <summary>
    /// As <see cref="TryClaim(Action, string)"/>, and a later start hands its <paramref name="request"/> to the first one
    /// (the sign-in task's <c>--resume &lt;run&gt;</c> while PCPorter is already open): it is left in
    /// <paramref name="mailbox"/> (default %LocalAppData%\PCPorter) just before the first start is woken, which reads and
    /// deletes it and gets it in <paramref name="onShowRequested"/> (null: only come forward). Anyone signed in as this
    /// user can leave a request, so the first start checks it as it would an argument.
    /// </summary>
    public static SingleInstance? TryClaim(Action<string?> onShowRequested, string name, string? request, string? mailbox)
    {
        var mutexName = $@"Local\{name}";
        var eventName = $@"Local\{name}-show";
        var requestFile = Path.Combine(mailbox ?? DefaultMailbox, name + ".request");
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(true, mutexName, out bool first);
            if (first)
            {
                TryDelete(requestFile);                  // a request left by a start that found no one listening
                var show = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
                var claimed = new SingleInstance(mutex, show, onShowRequested, requestFile);
                mutex = null;
                return claimed;
            }
        }
        catch (UnauthorizedAccessException) { /* held by a PCPorter with other rights: it is running */ }
        finally { mutex?.Dispose(); }

        if (request is not null) LeaveRequest(requestFile, request);
        AskFirstToShow(eventName);
        return null;
    }

    static string DefaultMailbox => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCPorter");

    static void LeaveRequest(string file, string request)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, request.Length > MaxRequest ? request[..MaxRequest] : request);
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "the request for the running PCPorter could not be left"); }
    }

    /// <summary>The request a later start left, read once and deleted; null when there is none.</summary>
    static string? TakeRequest(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            string text;
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                var buffer = new char[MaxRequest + 1];
                using var reader = new StreamReader(s);
                text = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
            }
            TryDelete(file);
            text = text.Trim();
            return text.Length is > 0 and <= MaxRequest ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "a request from another PCPorter start could not be read"); return null; }
    }

    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void AskFirstToShow(string eventName)
    {
        try
        {
            AllowSetForegroundWindow(ASFW_ANY);   // we were started by the person, so we may hand the foreground on
            if (EventWaitHandle.TryOpenExisting(eventName, out var show)) using (show) show.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            Log.Information(ex, "Another PCPorter is running but could not be brought forward");
        }
    }

    public void Dispose()
    {
        _stop.Set();
        if (Thread.CurrentThread != _listener) _listener.Join(TimeSpan.FromSeconds(2));
        _stop.Dispose();
        _show.Dispose();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* released by another thread's exit */ }
        _mutex.Dispose();
    }

    const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllowSetForegroundWindow(int processId);
}

/// <summary>The request the sign-in task's start hands to an open PCPorter: "resume &lt;run id&gt;".</summary>
public static class ResumeRequest
{
    const string Prefix = "resume ";

    public static string Of(string runId) => Prefix + runId;

    /// <summary>The run id of a resume request; null for anything else (it came from a file anyone signed in can write).</summary>
    public static string? RunOf(string request) =>
        request.StartsWith(Prefix, StringComparison.Ordinal) && request[Prefix.Length..] is var id && PCPorter.Migration.Restore.RestorePaths.IsRunId(id) ? id : null;
}
