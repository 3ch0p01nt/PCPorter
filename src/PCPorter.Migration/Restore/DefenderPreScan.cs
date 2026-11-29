using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Health;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Restore;

/// <summary>Active: Defender is the antivirus in charge. Passive: another antivirus is (Defender only watches). Off: not running. Unknown: could not be read.</summary>
public enum DefenderState { Active, Passive, Off, Unknown }

/// <summary>
/// Clean: Defender scanned and found nothing. Findings: it found threats (those files are blocked). NotActive: Defender is
/// not the antivirus in charge, so the owner scans with their own. Failed: the scan could not run or did not finish.
/// </summary>
public enum PreScanState { Clean, Findings, NotActive, Failed }

/// <param name="Path">The file as Defender named it; inside an archive, the archive (the part before "->").</param>
public sealed record DefenderFinding(string Threat, string Path);

/// <summary>The pre-scan's answer (plan 4.3 step 3, section 6).</summary>
public sealed record PreScanResult(PreScanState State, IReadOnlyList<DefenderFinding> Findings, string Message)
{
    /// <summary>The owner ticked "I scanned the backup with my antivirus" (offered when Defender could not scan).</summary>
    public bool OwnScanConfirmed { get; init; }

    /// <summary>Defender itself scanned the backup (a clean result for the opt-in re-check).</summary>
    public bool ScannedByDefender => State is PreScanState.Clean or PreScanState.Findings;

    /// <summary>The restore may start: Defender scanned (its findings are blocked), or the owner confirmed their own scan.</summary>
    public bool CanRestore => ScannedByDefender || OwnScanConfirmed;

    public bool NeedsOwnScan => !ScannedByDefender && !OwnScanConfirmed;

    /// <exception cref="InvalidOperationException">Defender scanned; its result stands.</exception>
    public PreScanResult ConfirmOwnScan() => ScannedByDefender
        ? throw new InvalidOperationException("Defender scanned the backup; its result is used.")
        : this with { OwnScanConfirmed = true };

    /// <summary>True when Defender named this file (or the archive holding it).</summary>
    public bool Blocks(string scannedPath) => Findings.Any(f => f.Path.Equals(scannedPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>The backup's rows whose file Defender named: blocked from the restore.</summary>
    public IReadOnlySet<(string ItemId, string RelPath)> Blocked(IBackupReader reader) => Findings.Count == 0
        ? new HashSet<(string, string)>()
        : reader.Entries().Where(e => e.Kind == EntryKind.File && Blocks(reader.ScanPathOf(e))).Select(e => (e.ItemId, e.RelPath)).ToHashSet();
}

/// <summary>Starts a program that is not in System32 (MpCmdRun). Only <see cref="DefenderPreScan"/> uses it, after its checks.</summary>
public interface IExternalRunner
{
    ProcessResult Run(string exe, IReadOnlyList<string> args, TimeSpan timeout);
}

/// <summary>Whether a file (or a folder) and every folder above it can only be changed by administrators (owner and write rights); never a link.</summary>
public interface IAdminOwnership
{
    bool IsAdminOnly(string path);
}

/// <summary>What the pre-scan uses; every part is a seam (tests never run MpCmdRun).</summary>
public sealed record DefenderTools(IWmiClient Wmi, IExternalRunner Runner, ISignatureChecker Signatures, IAdminOwnership Ownership)
{
    /// <summary>%ProgramData% and %ProgramFiles% of this PC (test: temp folders).</summary>
    public string ProgramData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(3);
}

/// <summary>
/// The Defender scan of the backup on the new PC before anything is restored (design 2026-11-27 section 4, plan 6):
/// <c>MpCmdRun.exe -Scan -ScanType 3 -File &lt;backup&gt; -DisableRemediation</c> (nothing is deleted or moved; the
/// findings are blocked instead). MpCmdRun is taken from the newest Defender platform folder (fallback Program
/// Files\Windows Defender) only when it and its folders are administrator-only and it is validly signed by Microsoft,
/// checked again just before it starts. When Defender is not the antivirus in charge the owner is asked to scan with
/// their own.
/// </summary>
public static partial class DefenderPreScan
{
    const string DefenderNs = @"root\Microsoft\Windows\Defender";

    public static DefenderState ReadState(IWmiClient wmi)
    {
        var r = wmi.Query(DefenderNs, "SELECT AMRunningMode, AntivirusEnabled FROM MSFT_MpComputerStatus");
        if (r.Outcome == WmiOutcome.InvalidNamespace) return DefenderState.Off;
        if (r.Outcome != WmiOutcome.Ok) return DefenderState.Unknown;
        if (r.Rows.Count == 0) return DefenderState.Off;
        var mode = WmiValue.Str(r.Rows[0], "AMRunningMode");
        if (WmiValue.Bool(r.Rows[0], "AntivirusEnabled") == false) return DefenderState.Off;
        return mode switch
        {
            _ when string.Equals(mode, "Normal", StringComparison.OrdinalIgnoreCase) => DefenderState.Active,
            _ when mode?.Contains("Passive", StringComparison.OrdinalIgnoreCase) == true || mode?.Contains("EDR", StringComparison.OrdinalIgnoreCase) == true => DefenderState.Passive,
            _ when string.Equals(mode, "Not running", StringComparison.OrdinalIgnoreCase) => DefenderState.Off,
            _ => DefenderState.Unknown,
        };
    }

    /// <summary>The trusted MpCmdRun.exe, or null (with why).</summary>
    public static string? Locate(DefenderTools tools, out string? why)
    {
        why = "Microsoft Defender's command-line scanner (MpCmdRun.exe) was not found.";
        var candidates = new List<string>();
        var platform = Path.Combine(tools.ProgramData, "Microsoft", "Windows Defender", "Platform");
        try
        {
            candidates.AddRange(Directory.EnumerateDirectories(platform)
                .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                .Where(d => d.Version is not null).OrderByDescending(d => d.Version).Select(d => Path.Combine(d.Dir, "MpCmdRun.exe")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        candidates.Add(Path.Combine(tools.ProgramFiles, "Windows Defender", "MpCmdRun.exe"));
        foreach (var exe in candidates)
        {
            if (!File.Exists(exe)) continue;
            if (!tools.Ownership.IsAdminOnly(exe)) { why = $"{exe} could be changed by a non-administrator, so it is not started."; continue; }
            var signature = tools.Signatures.Check(exe);
            if (signature is not { Status: SignatureStatus.Valid, IsMicrosoft: true }) { why = $"{exe} is not validly signed by Microsoft ({signature.Status}), so it is not started."; continue; }
            why = null;
            return exe;
        }
        return null;
    }

    /// <summary>Scans <paramref name="root"/> (the backup folder or the old drive) when Defender is the antivirus in charge.</summary>
    public static PreScanResult Scan(string root, DefenderTools tools)
    {
        var state = ReadState(tools.Wmi);
        if (state != DefenderState.Active)
            return new PreScanResult(PreScanState.NotActive, [], state switch
            {
                DefenderState.Passive => "Microsoft Defender is not the antivirus in charge on this PC (another antivirus is). Scan the backup with your antivirus, then tick \"I scanned the backup with my antivirus\".",
                DefenderState.Off => "Microsoft Defender is turned off on this PC. Scan the backup with your antivirus, then tick \"I scanned the backup with my antivirus\".",
                _ => "Whether Microsoft Defender is running could not be read. Scan the backup with your antivirus, then tick \"I scanned the backup with my antivirus\".",
            });
        if (Locate(tools, out var why) is null) return new PreScanResult(PreScanState.Failed, [], why!);
        // Checked again just before it starts (the folders are admin-only, but the check is cheap).
        if (Locate(tools, out why) is not { } exe) return new PreScanResult(PreScanState.Failed, [], why!);
        var r = tools.Runner.Run(exe, ["-Scan", "-ScanType", "3", "-File", Path.TrimEndingDirectorySeparator(root), "-DisableRemediation"], tools.Timeout);
        if (r.TimedOut) return new PreScanResult(PreScanState.Failed, [], $"The Defender scan did not finish within {tools.Timeout.TotalHours:0.#} hours.");
        var findings = ParseFindings(r.StdOut);
        return r.ExitCode switch
        {
            0 when findings.Count == 0 => new PreScanResult(PreScanState.Clean, [], "Microsoft Defender scanned the backup and found nothing."),
            0 or 2 when findings.Count > 0 => new PreScanResult(PreScanState.Findings, findings,
                $"Microsoft Defender found {findings.Count} threat(s); those files are not restored."),
            2 => new PreScanResult(PreScanState.Failed, [], "Microsoft Defender reported threats but did not name the files."),
            _ => new PreScanResult(PreScanState.Failed, [], $"The Defender scan failed (exit code 0x{r.ExitCode:X})."),
        };
    }

    [GeneratedRegex(@"^\s*Threat\s*:\s*(?<v>.+?)\s*$", RegexOptions.CultureInvariant)] private static partial Regex ThreatLine();
    [GeneratedRegex(@"^\s*file\s*:\s*(?<v>.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)] private static partial Regex FileLine();

    /// <summary>The "Threat information" blocks of MpCmdRun's output: each threat and the files it names.</summary>
    public static IReadOnlyList<DefenderFinding> ParseFindings(string output)
    {
        var list = new List<DefenderFinding>();
        string? threat = null;
        foreach (var line in output.Split('\n'))
        {
            if (ThreatLine().Match(line) is { Success: true } t) { threat = t.Groups["v"].Value; continue; }
            if (threat is null || FileLine().Match(line) is not { Success: true } f) continue;
            var path = f.Groups["v"].Value;
            int inner = path.IndexOf("->", StringComparison.Ordinal);
            if (inner > 0) path = path[..inner];
            if (!list.Any(x => x.Threat == threat && x.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) list.Add(new DefenderFinding(threat, path));
        }
        return list;
    }
}

/// <summary>Real: owners and DACLs (SYSTEM, Administrators or TrustedInstaller own the file and its folders; nobody else may write).</summary>
public sealed class AdminOwnership : IAdminOwnership
{
    public static readonly AdminOwnership Instance = new();
    static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    public bool IsAdminOnly(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
            if (!Ok(Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl(), parent: false)) return false;
            bool own = true;                                       // the item's own folder: nobody else may even add a file (a planted DLL)
            for (var d = Path.GetDirectoryName(path); d is not null; d = Path.GetDirectoryName(d), own = false)
            {
                if (Path.GetPathRoot(d) == d) break;               // the drive root is Windows' own
                if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint) || !Ok(new DirectoryInfo(d).GetAccessControl(), parent: !own)) return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    const FileSystemRights Write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.DeleteSubdirectoriesAndFiles;

    /// <summary>
    /// A folder further up (above the item's own folder) may let others ADD entries (C:\ProgramData gives Users "create
    /// files / create folders"): that cannot change, rename or replace what is already in it. Only these rights there can.
    /// The item and its own folder keep the full rule: a file added next to an EXE could be a DLL it loads.
    /// </summary>
    const FileSystemRights ParentWrite = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <param name="parent">A folder above the item: rights to add entries are allowed (<see cref="ParentWrite"/>).</param>
    internal static bool Ok(FileSystemSecurity sec, bool parent)
    {
        if (sec.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !(Core.Security.AppFolders.IsAdminSid(owner) || owner == TrustedInstaller)) return false;
        var write = parent ? ParentWrite : Write;
        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & write) == 0) continue;
            var sid = rule.IdentityReference as SecurityIdentifier;
            if (sid is null || !(Core.Security.AppFolders.IsAdminSid(sid) || sid == TrustedInstaller || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid))) return false;
        }
        return true;
    }
}

/// <summary>Real: starts the checked EXE without a shell, with a clean PATH, and kills it after the timeout.</summary>
public sealed class ExternalRunner : IExternalRunner
{
    public ProcessResult Run(string exe, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var system32 = Environment.SystemDirectory;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = system32 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = system32 + ";" + Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout)) { try { p.Kill(true); } catch (InvalidOperationException) { } return new ProcessResult(-1, "", true); }
        if (!stdout.Wait(TimeSpan.FromSeconds(5))) return new ProcessResult(p.ExitCode, "", true);
        return new ProcessResult(p.ExitCode, stdout.Result, false);
    }
}
