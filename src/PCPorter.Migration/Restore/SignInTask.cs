using System.Security.Cryptography;
using System.Security.Principal;
using System.Xml.Linq;

namespace PCPorter.Migration.Restore;

/// <summary>Windows' Task Scheduler as the run uses it. Tests fake it; the real one is never used by tests.</summary>
public interface ITaskScheduler
{
    bool Exists(string name);
    /// <summary>Registers (or replaces) a task in the root folder from its XML, to run with the interactive token of <paramref name="userSid"/>.</summary>
    void Register(string name, string xml, string userSid);
    /// <summary>Removes the task; nothing to do when it is not there.</summary>
    void Delete(string name);
}

/// <param name="Made">The task and the EXE copy exist; false: "Finish my move" stays a manual start (<see cref="Why"/>).</param>
public sealed record SignInTaskResult(bool Made, string? ExePath, string Why);

/// <summary>
/// The sign-in task (plan 8 "Reboots and the sign-in task", spike 0.9, task 3.8): after a forced reboot or a sign-out,
/// it reopens PCPorter on the Results page. Run/RunOnce is never used. Only for a paired user who is an administrator
/// (a requireAdministrator EXE cannot start from a standard user's task: error 740). PCPorter's verified EXE is copied
/// to the admin-only %ProgramData%\PCPorter\bin (the folder's owner and ACL checked, the copy's SHA-256 checked against
/// the source's), and the task runs only that copy (hard rule 13: nothing elevated starts from a place the user can
/// change); the app checks the copy's hash again before every start (<see cref="Verify"/>). Both are journalled and
/// removed at the end of the run (and by undo).
/// </summary>
public static class SignInTask
{
    public const string TaskName = "PCPorter - finish the move";
    public const string ExeName = "PCPorter.exe";
    /// <summary>The journal's record of the copy's SHA-256, checked before every start (<see cref="Verify"/>).</summary>
    public const string HashMeta = "signin_exe_sha256";

    /// <param name="sourceExe">The running, verified PCPorter.exe (from the USB stick or Downloads: a place the user can write).</param>
    /// <param name="binFolder">%ProgramData%\PCPorter\bin, made admin-only before (<see cref="Core.Security.AppFolders"/>).</param>
    /// <param name="ownership">The owner and ACL check of the folder and the copy (the real one: <see cref="AdminOwnership"/>).</param>
    public static SignInTaskResult Create(RestoreJournal journal, ITaskScheduler tasks, string runId, string pairedSid, bool pairedIsAdmin,
        string sourceExe, string binFolder, IAdminOwnership ownership)
    {
        if (!pairedIsAdmin)
            return new(false, null, "The paired account is not an administrator, so PCPorter cannot reopen by itself after a restart: open PCPorter and choose Finish my move.");
        if (!ownership.IsAdminOnly(binFolder))
            return new(false, null, $"{binFolder} can be changed by accounts that are not administrators; PCPorter does not start from there.");
        var exe = Path.Combine(binFolder, ExeName);
        var hash = Sha256(sourceExe);

        var copyRow = journal.Begin(null, new JournalStep(JournalStep.Bin, exe), false);
        var partial = exe + ".partial";
        File.Copy(sourceExe, partial, overwrite: true);
        File.Move(partial, exe, overwrite: true);
        journal.Mark(copyRow, RowState.Done);
        if (Verify(exe, hash, ownership) is { } bad)
        {
            DeleteCopy(exe);
            journal.Mark(copyRow, RowState.Settled);
            return new(false, null, bad);
        }
        journal.SetMeta(HashMeta, hash);

        var taskRow = journal.Begin(null, new JournalStep(JournalStep.Task, TaskName), false);
        tasks.Register(TaskName, Xml(pairedSid, exe, $"--resume {runId}"), pairedSid);
        journal.Mark(taskRow, RowState.Done);
        return new(true, exe, "PCPorter reopens by itself when you sign in again.");
    }

    /// <summary>The end of the run: the task and the EXE copy go; their rows are settled (nothing left for undo).</summary>
    public static void Remove(RestoreJournal journal, ITaskScheduler tasks)
    {
        foreach (var row in journal.Rows().Where(r => r.State is RowState.Pending or RowState.Done).Reverse())
        {
            if (row.Step.Kind == JournalStep.Task) tasks.Delete(row.Step.Target);
            else if (row.Step.Kind == JournalStep.Bin) DeleteCopy(row.Step.Target);
            else continue;
            journal.Mark(row.Seq, RowState.Settled);
        }
    }

    /// <summary>Removes PCPorter's own EXE copy (undo and the end of the run).</summary>
    public static void DeleteCopy(string exe)
    {
        if (!Path.GetFileName(exe).Equals(ExeName, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"{exe} is not PCPorter's EXE copy.");
        if (File.Exists(exe)) File.Delete(exe);
    }

    /// <summary>
    /// Checked before every start of the copy: it is in an admin-only place (the file and every folder above it) and has
    /// the SHA-256 recorded when it was copied. Null when it may start; else why not.
    /// </summary>
    public static string? Verify(string exe, string sha256, IAdminOwnership ownership)
    {
        if (!File.Exists(exe)) return $"{exe} is missing.";
        if (new FileInfo(exe).Attributes.HasFlag(FileAttributes.ReparsePoint)) return $"{exe} is a link; PCPorter does not start it.";
        if (!ownership.IsAdminOnly(exe)) return $"{exe} can be changed by accounts that are not administrators; PCPorter does not start it.";
        return string.Equals(Sha256(exe), sha256, StringComparison.OrdinalIgnoreCase) ? null : $"{exe} is not the PCPorter that was copied there; it does not start.";
    }

    /// <summary>
    /// The task (spike 0.9): logon trigger of the paired user with a 30 s delay, that user's interactive token (no
    /// password stored), highest privileges, battery conditions off, no time limit, a second start ignored.
    /// </summary>
    public static string Xml(string userSid, string exe, string arguments)
    {
        if (!new SecurityIdentifier(userSid).IsAccountSid()) throw new ArgumentException($"{userSid} is not a user account.", nameof(userSid));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var doc = new XDocument(new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "Reopens PCPorter after a restart to finish moving in from the old PC. Removed when the move is done.")),
            new XElement(ns + "Triggers", new XElement(ns + "LogonTrigger", new XElement(ns + "Enabled", "true"), new XElement(ns + "UserId", userSid), new XElement(ns + "Delay", "PT30S"))),
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                new XElement(ns + "UserId", userSid), new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Enabled", "true")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec", new XElement(ns + "Command", exe), new XElement(ns + "Arguments", arguments)))));
        return doc.ToString();
    }

    static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }
}

/// <summary>
/// The real Task Scheduler (COM Schedule.Service, the root folder, TASK_CREATE_OR_UPDATE with an interactive token).
/// Registering a highest-privileges task needs an elevated process. Refused inside a test run.
/// </summary>
public sealed class WindowsTaskScheduler : ITaskScheduler
{
    const int CreateOrUpdate = 6, InteractiveToken = 3;

    public WindowsTaskScheduler()
    {
        if (TestHost.Active) throw new InvalidOperationException("Scheduled tasks are never made inside a test run; tests use a fake.");
    }

    public bool Exists(string name)
    {
        try { _ = Root().GetTask(name); return true; }
        catch (System.IO.FileNotFoundException) { return false; }
        catch (System.Runtime.InteropServices.COMException e) when ((uint)e.HResult == 0x80070002) { return false; }
    }

    public void Register(string name, string xml, string userSid) => Root().RegisterTask(name, xml, CreateOrUpdate, userSid, null, InteractiveToken, null);

    public void Delete(string name)
    {
        if (Exists(name)) Root().DeleteTask(name, 0);
    }

    static dynamic Root()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("The Task Scheduler is not available.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service.GetFolder(@"\");
    }
}
