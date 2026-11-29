using System.Diagnostics;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Security;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Apps;

/// <summary>What a winget exit code means for the restore (spike 0.6, plan 8.1).</summary>
public enum WingetOutcome
{
    /// <summary>Installed (exit 0 and no new pending restart).</summary>
    Installed,
    /// <summary>The package (or a newer version) is already there: a pass, nothing was changed.</summary>
    AlreadyInstalled,
    /// <summary>Installed; Windows has to restart to finish it (0x8A150109, or exit 0 with a new pending-restart flag).</summary>
    InstalledRestartToFinish,
    /// <summary>Not installed: Windows has to restart first (0x8A15010A). Retry after the restart.</summary>
    RestartFirst,
    /// <summary>The installer started a restart (0x8A15010B): the run stops; it continues after the restart.</summary>
    RestartStarted,
    /// <summary>No installer for this scope (0x8A150010): with <c>--scope machine</c>, the scope rule decides what is next.</summary>
    NoApplicableInstaller,
    /// <summary>The installer refuses to run elevated (0x8A150056) or as an admin (0x8A15007D): install it signed in as the user.</summary>
    NeedsUser,
    /// <summary>A hash, signature or integrity check failed: never forced.</summary>
    Security,
    /// <summary>winget has no such package: the maker's site, on the checklist.</summary>
    NotFound,
    NoNetwork,
    DiskFull,
    /// <summary>A file or the package is in use: close the app and Retry.</summary>
    InUse,
    /// <summary>Policy blocks it (the organisation).</summary>
    Blocked,
    /// <summary>The installer does not support this PC.</summary>
    NotSupported,
    /// <summary>Cancelled (by the owner, or PCPorter stopped it after its time limit).</summary>
    Cancelled,
    /// <summary>A download, service or busy error: tried once more, then Retry.</summary>
    Transient,
    /// <summary>PCPorter called winget wrongly (always --id --exact --source with the agreements): a bug to report.</summary>
    Bug,
    /// <summary>It did not finish within its time limit and was stopped.</summary>
    TimedOut,
    Failed,
}

/// <param name="Symbol">winget's name for it (returnCodes.md, short form).</param>
/// <param name="Message">For the owner, in plain words.</param>
public sealed record WingetCode(uint Code, string Symbol, WingetOutcome Outcome, string Message)
{
    /// <summary>The app is on the PC afterwards.</summary>
    public bool Pass => Outcome is WingetOutcome.Installed or WingetOutcome.AlreadyInstalled or WingetOutcome.InstalledRestartToFinish;
    /// <summary>Tried once more at once (a busy installer service, a download that broke off).</summary>
    public bool RetryOnce => Outcome == WingetOutcome.Transient;
    public string Hex => $"0x{Code:X8}";
}

/// <summary>
/// winget's exit codes (spike 0.6, verified against winget-cli's returnCodes.md), as the restore treats them. PCPorter
/// always passes <c>--no-upgrade</c>, so an installed package returns 0x8A150061; 0x8A15002B (an install that became an
/// upgrade with nothing newer) is mapped the same. The CLI returns 0 for "restart to finish" (0x8A150109 is mapped for
/// safety), which is why <see cref="WingetInstaller"/> compares the pending-restart flags around every install.
/// </summary>
public static class ExitCodeMap
{
    static readonly Dictionary<uint, WingetCode> Codes = new WingetCode[]
    {
        new(0x00000000, "SUCCESS", WingetOutcome.Installed, "Installed."),
        new(0x8A150061, "PACKAGE_ALREADY_INSTALLED", WingetOutcome.AlreadyInstalled, "Already installed on this PC."),
        new(0x8A15002B, "UPDATE_NOT_APPLICABLE", WingetOutcome.AlreadyInstalled, "Already installed on this PC (no newer version)."),
        new(0x8A15010D, "INSTALL_ALREADY_INSTALLED", WingetOutcome.AlreadyInstalled, "Another version is already installed."),
        new(0x8A15010E, "INSTALL_DOWNGRADE", WingetOutcome.AlreadyInstalled, "A newer version is already installed."),
        new(0x8A150109, "INSTALL_REBOOT_REQUIRED_TO_FINISH", WingetOutcome.InstalledRestartToFinish, "Installed; restart the PC to finish."),
        new(0x8A15010A, "INSTALL_REBOOT_REQUIRED_FOR_INSTALL", WingetOutcome.RestartFirst, "Windows has to restart before it can be installed: restart, then Retry."),
        new(0x8A15010B, "INSTALL_REBOOT_INITIATED", WingetOutcome.RestartStarted, "Its installer is restarting the PC; PCPorter continues after the restart."),
        new(0x8A150010, "NO_APPLICABLE_INSTALLER", WingetOutcome.NoApplicableInstaller, "winget has no installer of it for all users of this PC."),
        new(0x8A150011, "INSTALLER_HASH_MISMATCH", WingetOutcome.Security, "The downloaded installer is not the one winget expected (hash mismatch); it was not run."),
        new(0x8A15002D, "INSTALLER_SECURITY_CHECK_FAILED", WingetOutcome.Security, "The installer failed a security check; it was not run."),
        new(0x8A150060, "ARCHIVE_SCAN_FAILED", WingetOutcome.Security, "The downloaded archive failed its malware scan; it was not run."),
        new(0x8A15003F, "SOURCE_DATA_INTEGRITY_FAILURE", WingetOutcome.Security, "winget's package list failed its integrity check."),
        new(0x8A15005E, "PINNED_CERTIFICATE_MISMATCH", WingetOutcome.Security, "The download server's certificate is not the expected one."),
        new(0x8A150056, "INSTALLER_PROHIBITS_ELEVATION", WingetOutcome.NeedsUser, "Its installer refuses to run as an administrator: install it signed in as yourself (Finish my move)."),
        new(0x8A15007D, "ADMIN_CONTEXT_ACTION_PROHIBITED", WingetOutcome.NeedsUser, "It cannot be installed by an administrator: install it signed in as yourself."),
        new(0x8A150014, "NO_APPLICATIONS_FOUND", WingetOutcome.NotFound, "winget does not have it (any more): get it from the maker's website."),
        new(0x8A150016, "MULTIPLE_APPLICATIONS_FOUND", WingetOutcome.Bug, "winget found more than one package for it."),
        new(0x8A150041, "PACKAGE_AGREEMENTS_NOT_ACCEPTED", WingetOutcome.Bug, "winget asked for its licence to be accepted."),
        new(0x8A150046, "SOURCE_AGREEMENTS_NOT_ACCEPTED", WingetOutcome.Bug, "winget asked for its source terms to be accepted."),
        new(0x8A150101, "INSTALL_PACKAGE_IN_USE", WingetOutcome.InUse, "The app is running: close it, then Retry."),
        new(0x8A150103, "INSTALL_FILE_IN_USE", WingetOutcome.InUse, "A file it needs is in use: close the app, then Retry."),
        new(0x8A150111, "APPLICATION_IN_USE", WingetOutcome.InUse, "The app is running: close it, then Retry."),
        new(0x8A150102, "INSTALL_IN_PROGRESS", WingetOutcome.Transient, "Another installation was running."),
        new(0x8A15006D, "SERVICE_UNAVAILABLE", WingetOutcome.Transient, "The download service was not available."),
        new(0x8A150008, "DOWNLOAD_FAILED", WingetOutcome.Transient, "The download failed."),
        new(0x8A15002E, "INSTALLER_SIZE_MISMATCH", WingetOutcome.Transient, "The download was incomplete."),
        new(0x8A150086, "INSTALLER_ZERO_BYTE_FILE", WingetOutcome.Transient, "The download was empty."),
        new(0x8A150107, "INSTALL_NO_NETWORK", WingetOutcome.NoNetwork, "There is no internet connection: connect, then Retry."),
        new(0x8A150105, "INSTALL_DISK_FULL", WingetOutcome.DiskFull, "The drive is full: free up space, then Retry."),
        new(0x8A15010C, "INSTALL_CANCELLED_BY_USER", WingetOutcome.Cancelled, "The installation was cancelled."),
        new(0x8A150005, "CTRL_SIGNAL_RECEIVED", WingetOutcome.Cancelled, "The installation was stopped."),
        new(0x8A15010F, "INSTALL_BLOCKED_BY_POLICY", WingetOutcome.Blocked, "Your organisation blocks this installation."),
        new(0x8A15003A, "BLOCKED_BY_POLICY", WingetOutcome.Blocked, "Your organisation blocks winget installations."),
        new(0x8A15001B, "MSSTORE_BLOCKED_BY_POLICY", WingetOutcome.Blocked, "Your organisation blocks the Microsoft Store."),
        new(0x8A15001C, "MSSTORE_APP_BLOCKED_BY_POLICY", WingetOutcome.Blocked, "Your organisation blocks this Store app."),
        new(0x8A150113, "INSTALL_SYSTEM_NOT_SUPPORTED", WingetOutcome.NotSupported, "It does not support this PC."),
    }.ToDictionary(c => c.Code);

    public static IReadOnlyCollection<WingetCode> All => Codes.Values;

    /// <summary>The meaning of a process exit code; an unknown one fails with its hex code.</summary>
    public static WingetCode Of(int exitCode)
    {
        var code = unchecked((uint)exitCode);
        return Codes.TryGetValue(code, out var known) ? known
            : new WingetCode(code, "UNKNOWN", WingetOutcome.Failed, $"winget stopped with error 0x{code:X8} (see \"winget error 0x{code:X8}\").");
    }
}

/// <summary>Runs winget.exe (the admin-owned App Installer copy only) with arguments; tests fake it and never start winget.</summary>
public interface IWingetProcess
{
    ProcessResult Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Windows' pending-restart flags (read only): their names, so a new one after an install is seen.</summary>
public interface IRebootFlags
{
    IReadOnlySet<string> Pending();
}

/// <summary>Time limits per winget call.</summary>
public sealed record WingetOptions
{
    public TimeSpan InstallTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>What became of one install.</summary>
/// <param name="UserScope">Installed without <c>--scope</c> (for the signed-in user; only when PCPorter runs as that user).</param>
/// <param name="Attempts">How often winget was started.</param>
public sealed record WingetInstallResult(string Id, WingetCode Code, string Message, bool UserScope, int Attempts)
{
    public bool Ok => Code.Pass;
    public WingetOutcome Outcome => Code.Outcome;
}

/// <summary>Whether winget can be used here, and what the owner does when not (spike 0.6, finding 3).</summary>
public sealed record WingetReadiness(bool Ready, string? Version, string? Problem);

/// <summary>
/// One winget install per package (plan 8.1, spike 0.6): <c>install --id &lt;id&gt; --exact --source &lt;source&gt; --scope machine
/// --no-upgrade --silent --disable-interactivity --accept-package-agreements --accept-source-agreements</c>; never
/// <c>--force</c>, <c>--ignore-security-hash</c> or <c>--allow-reboot</c>. A busy or broken download is tried once more;
/// the pending-restart flags are compared around each install (the CLI returns 0 for "restart to finish"); a time limit
/// stops a hanging installer. The user-scope install (<see cref="InstallForUser"/>) is only for PCPorter running as the
/// signed-in user, after a machine install found no installer (the caller routes it through the target as an
/// ActsAsCaller operation). Output goes to the log redacted.
/// </summary>
public sealed partial class WingetInstaller(IWingetProcess process, IRebootFlags reboot, WingetOptions? options = null, Action<string>? log = null)
{
    public static readonly IReadOnlyList<string> Sources = ["winget", "msstore"];

    readonly WingetOptions _options = options ?? new WingetOptions();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}$", RegexOptions.CultureInvariant)] private static partial Regex IdPattern();

    /// <summary>A package id winget can take as one argument (letters, digits, dots, dashes, plus, underscore).</summary>
    public static bool IsPackageId(string id) => IdPattern().IsMatch(id);

    /// <summary>The arguments of one install, in order.</summary>
    /// <exception cref="ArgumentException">Not a package id or not a known source.</exception>
    public static IReadOnlyList<string> InstallArgs(string id, string source, bool machine)
    {
        if (!IsPackageId(id)) throw new ArgumentException($"\"{id}\" is not a winget package id.", nameof(id));
        if (!Sources.Contains(source, StringComparer.Ordinal)) throw new ArgumentException($"\"{source}\" is not a winget source PCPorter uses.", nameof(source));
        List<string> args = ["install", "--id", id, "--exact", "--source", source];
        if (machine) args.AddRange(["--scope", "machine"]);
        args.AddRange(["--no-upgrade", "--silent", "--disable-interactivity", "--accept-package-agreements", "--accept-source-agreements"]);
        return args;
    }

    /// <summary>
    /// winget answers and knows the options PCPorter passes (<c>--no-upgrade</c>, <c>--disable-interactivity</c>, both
    /// in winget for years; option names are never translated). Too old or missing: "open the Store, update App
    /// Installer, then Continue".
    /// </summary>
    public WingetReadiness Check(CancellationToken ct = default)
    {
        const string Fix = "Open the Microsoft Store, update \"App Installer\" (ms-windows-store://pdp/?ProductId=9NBLGGH4NNS1), then Continue.";
        ProcessResult version, help;
        try
        {
            version = process.Run(["--version"], _options.CheckTimeout, ct);
            help = process.Run(["install", "--help"], _options.CheckTimeout, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new WingetReadiness(false, null, $"winget cannot be used: {e.Message} {Fix}");
        }
        if (version.TimedOut || version.ExitCode != 0) return new WingetReadiness(false, null, $"winget did not answer. {Fix}");
        var v = version.StdOut.Trim();
        if (!help.StdOut.Contains("--no-upgrade", StringComparison.Ordinal) || !help.StdOut.Contains("--disable-interactivity", StringComparison.Ordinal))
            return new WingetReadiness(false, v, $"winget {v} is too old for PCPorter. {Fix}");
        return new WingetReadiness(true, v, null);
    }

    /// <summary>For all users (<c>--scope machine</c>).</summary>
    public WingetInstallResult InstallForMachine(string id, string source, CancellationToken ct = default) => Install(id, source, machine: true, ct);

    /// <summary>Without <c>--scope</c>: into the profile of the account running PCPorter. The caller makes sure that is the signed-in user.</summary>
    public WingetInstallResult InstallForUser(string id, string source, CancellationToken ct = default) => Install(id, source, machine: false, ct);

    WingetInstallResult Install(string id, string source, bool machine, CancellationToken ct)
    {
        var args = InstallArgs(id, source, machine);
        var before = reboot.Pending();
        WingetCode code;
        int attempts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;
            var r = process.Run(args, _options.InstallTimeout, ct);
            log?.Invoke($"winget {string.Join(' ', args)} -> {(r.TimedOut ? "timed out" : $"0x{unchecked((uint)r.ExitCode):X8}")}: {Redactor.Redact(Tail(r.StdOut))}");
            code = r.TimedOut
                ? new WingetCode(0, "TIMEOUT", WingetOutcome.TimedOut, $"The installer did not finish within {_options.InstallTimeout.TotalMinutes:0} minutes and was stopped: Retry.")
                : ExitCodeMap.Of(r.ExitCode);
            if (!code.RetryOnce || attempts > 1) break;
        }
        if (code.Outcome == WingetOutcome.Installed && reboot.Pending().Except(before).Any())
            code = ExitCodeMap.Of(unchecked((int)0x8A150109));
        return new WingetInstallResult(id, code, code.Message, !machine, attempts);
    }

    static string Tail(string output) => output.Length <= 4096 ? output.Trim() : output[^4096..].Trim();
}

/// <summary>
/// Finds winget.exe in the admin-owned App Installer package only (spike 0.6, finding 4; plan 8.1, hard rule 4): the
/// package API (<c>FindPackagesForUser("", family)</c>) gives the installed App Installer; its folder must be under
/// %ProgramFiles%\WindowsApps, the package Microsoft's (publisher id 8wekyb3d8bbwe), Store- or System-signed and intact,
/// the file admin-owned and signed by Microsoft. The user-writable alias in %LocalAppData%\Microsoft\WindowsApps is
/// never used. Checked again before every start.
/// </summary>
public sealed class AppInstallerLocator(ISignatureChecker signatures, IAdminOwnership ownership)
{
    public const string Family = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    const string PublisherId = "8wekyb3d8bbwe";

    /// <summary>The path of winget.exe; null with the reason (not registered, broken, not admin-owned, not signed).</summary>
    public (string? Path, string? Why) Locate()
    {
        string? folder;
        try { folder = PackageFolder(); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return (null, $"App Installer could not be looked up: {e.Message}");
        }
        if (folder is null) return (null, "App Installer (winget) is not set up for this account yet: open the Microsoft Store, update App Installer, then Continue.");
        var exe = Path.Combine(folder, "winget.exe");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!IsAllowedPath(exe, programFiles, localAppData)) return (null, $"{exe} is not in the admin-only WindowsApps folder; it is not started.");
        if (!File.Exists(exe)) return (null, "App Installer is installed but winget.exe is missing: update App Installer in the Microsoft Store.");
        if (!ownership.IsAdminOnly(exe)) return (null, $"{exe} can be changed by other users; it is not started.");
        var signature = signatures.Check(exe);
        if (signature is not { Status: SignatureStatus.Valid, IsMicrosoft: true }) return (null, $"{exe} is not validly signed by Microsoft ({signature.Status}); it is not started.");
        return (exe, null);
    }

    /// <summary>
    /// Only a winget.exe directly inside a package folder under &lt;ProgramFiles&gt;\WindowsApps; never anything under
    /// %LocalAppData% (the per-user execution alias), never a path that climbs.
    /// </summary>
    public static bool IsAllowedPath(string exe, string programFiles, string localAppData)
    {
        if (exe.Contains("..", StringComparison.Ordinal) || exe.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(exe)) return false;
        var full = Path.GetFullPath(exe);
        if (!string.Equals(Path.GetFileName(full), "winget.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (full.StartsWith(Path.TrimEndingDirectorySeparator(localAppData) + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        var apps = Path.Combine(Path.TrimEndingDirectorySeparator(programFiles), "WindowsApps") + "\\";
        if (!full.StartsWith(apps, StringComparison.OrdinalIgnoreCase)) return false;
        var package = Path.GetDirectoryName(full)!;
        return string.Equals(Path.GetDirectoryName(package) + "\\", apps, StringComparison.OrdinalIgnoreCase)
               && Path.GetFileName(package).StartsWith("Microsoft.DesktopAppInstaller_", StringComparison.OrdinalIgnoreCase)
               && Path.GetFileName(package).EndsWith("__" + PublisherId, StringComparison.OrdinalIgnoreCase);
    }

    static string? PackageFolder()
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => Windows.System.ProcessorArchitecture.Arm64,
            _ => Windows.System.ProcessorArchitecture.X64,
        };
        var manager = new Windows.Management.Deployment.PackageManager();
        var best = manager.FindPackagesForUser("", Family)
            .Where(p => p.Id.PublisherId == PublisherId && p.Id.Architecture == arch
                        && p.SignatureKind is Windows.ApplicationModel.PackageSignatureKind.Store or Windows.ApplicationModel.PackageSignatureKind.System
                        && p.Status.VerifyIsOK())
            .OrderByDescending(p => new Version(p.Id.Version.Major, p.Id.Version.Minor, p.Id.Version.Build, p.Id.Version.Revision))
            .FirstOrDefault();
        return best?.InstalledLocation?.Path;
    }
}

/// <summary>
/// The real winget process: located by <see cref="AppInstallerLocator"/> before every start, started without a shell,
/// with a clean PATH and System32 as its folder, stopped after its time limit or when the run is cancelled.
/// Refused inside a test run.
/// </summary>
public sealed class WingetProcess : IWingetProcess
{
    readonly AppInstallerLocator _locator;

    /// <exception cref="InvalidOperationException">Inside a test run: tests never start winget.</exception>
    public WingetProcess(AppInstallerLocator locator)
    {
        if (TestHost.Active) throw new InvalidOperationException("winget is never started inside a test run; tests use a fake.");
        _locator = locator;
    }

    public ProcessResult Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var (exe, why) = _locator.Locate();
        if (exe is null) throw new InvalidOperationException(why);
        var system32 = Environment.SystemDirectory;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = system32 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = system32 + ";" + Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("winget could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using (ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } }))
        {
            if (!p.WaitForExit(timeout)) { try { p.Kill(true); } catch (InvalidOperationException) { } return new ProcessResult(-1, "", true); }
        }
        ct.ThrowIfCancellationRequested();
        return stdout.Wait(TimeSpan.FromSeconds(5)) ? new ProcessResult(p.ExitCode, stdout.Result, false) : new ProcessResult(p.ExitCode, "", false);
    }
}

/// <summary>
/// The pending-restart flags (spike 0.6), read only: Component Based Servicing\RebootPending, WindowsUpdate\Auto
/// Update\RebootRequired, Session Manager PendingFileRenameOperations.
/// </summary>
public sealed class WindowsRebootFlags : IRebootFlags
{
    public IReadOnlySet<string> Pending()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) if (k is not null) set.Add("cbs");
        using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) if (k is not null) set.Add("wu");
        using (var k = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            if (k?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 } ops) set.Add("rename:" + ops.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return set;
    }
}
