using System.Diagnostics;
using System.Text;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.4 (plan 9): the manual path in the backup folder. HOW-TO-RESTORE.txt starts with Smart App Control and gives
/// the elevated robocopy /B line per user folder (never /MIR), the winget import line, a netsh line per Wi-Fi network
/// and an elevated copy line per secret (golden text). restore-manual.ps1 runs in Windows PowerShell 5.1 in Constrained
/// Language Mode and restores the fixture's files into a temporary root. True lockdown (a system-wide policy) would
/// change this PC, so the child process sets its own session to ConstrainedLanguage; the script reports the mode it
/// ran in, and .NET calls fail in that session (checked). Apps and Wi-Fi are only shown (-ShowOnly), with a PATH that
/// finds neither winget nor netsh, so a mistake could not change this PC.
/// </summary>
public sealed class ManualRestoreTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    string HowTo() => File.ReadAllText(Path.Combine(_f.Backup, MoveFiles.HowTo));

    [Fact]
    public void HOW_TO_RESTORE_starts_with_Smart_App_Control_and_holds_every_manual_line()
    {
        _f.BackUp();
        var text = HowTo();
        MovePageRules.Dump(MoveFiles.HowTo, text);
        Assert.Empty(MovePageRules.TextViolations(text));
        Assert.True(text.IndexOf("SMART APP CONTROL", StringComparison.Ordinal) < text.IndexOf("BY HAND", StringComparison.Ordinal));
        Assert.Contains($"robocopy \"{_f.Backup}\\files\\users\\bob\" \"C:\\Users\\YOUR-NAME\" /E /B /COPY:DAT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/MIR ", text, StringComparison.Ordinal);
        Assert.Contains($"winget import -i \"{_f.Backup}\\apps\\winget-import.json\" --ignore-versions --ignore-unavailable --accept-package-agreements --accept-source-agreements", text, StringComparison.Ordinal);
        Assert.Contains($"netsh wlan add profile filename=\"{_f.Backup}\\secrets\\wifi\\", text, StringComparison.Ordinal);
        Assert.Contains($"copy \"{_f.Backup}\\secrets\\", text, StringComparison.Ordinal);
        Assert.Contains("%USERPROFILE%\\Desktop\\\"", text, StringComparison.Ordinal);
        Assert.Contains(MoveFiles.Checklist, text, StringComparison.Ordinal);
        Assert.True(text.All(c => c < 128), "HOW-TO-RESTORE.txt is plain ASCII text (except names from the old PC).");
        Golden.Check("how-to-restore.txt", MovePageRules.Scrub(text, _f.Scrub));
    }

    /// <summary>Runs Windows PowerShell 5.1 with its session in Constrained Language Mode.</summary>
    internal static (int Exit, string Output) RunConstrained(string script, string args, string? path = null)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                     "[Console]::OutputEncoding = [Text.Encoding]::UTF8; $ExecutionContext.SessionState.LanguageMode = 'ConstrainedLanguage'; " +
                     "try { [System.IO.Path]::GetTempPath() | Out-Null; 'DOTNET ALLOWED' } catch { 'DOTNET BLOCKED' }; " +
                     $"& '{script.Replace("'", "''")}' {args}; exit $LASTEXITCODE" })
            psi.ArgumentList.Add(a);
        if (path is not null) psi.Environment["PATH"] = path;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(300_000)) { p.Kill(entireProcessTree: true); Assert.Fail("restore-manual.ps1 did not finish within 5 minutes."); }
        return (p.ExitCode, output.Result + err.Result);
    }

    [Fact]
    public void restore_manual_ps1_restores_the_fixture_files_in_Constrained_Language_Mode()
    {
        _f.BackUp();
        var script = Path.Combine(_f.Backup, MoveFiles.Script);
        Assert.Equal(ManualRestore.Script(), File.ReadAllText(script));
        Assert.Empty(MovePageRules.TextViolations(File.ReadAllText(script)));
        Assert.True(File.ReadAllText(script).All(c => c < 128), "restore-manual.ps1 is ASCII (Windows PowerShell 5.1 reads it without a BOM).");
        var to = Path.Combine(_f.Root, "newpc-root", "Users", "dennis");
        LeaveOutLargeFiles(_f.Backup);

        var (exit, output) = RunConstrained(script, $"-User bob -To '{to}'");
        Assert.True(exit == 0, output);
        Assert.Contains("DOTNET BLOCKED", output, StringComparison.Ordinal);
        Assert.Contains("Language mode: ConstrainedLanguage", output, StringComparison.Ordinal);
        Assert.Contains("robocopy /B is not used", output, StringComparison.Ordinal);      // not elevated: plain copy
        AssertRestored(_f.Backup, to);
    }

    const long Large = 1L << 30;

    /// <summary>
    /// Takes the fixture's sparse file of over 4 GB out of the backup copy: robocopy writes it in full (minutes and
    /// gigabytes of temp space under a parallel test run). As for the fake target (plan 13), it is a smoke step.
    /// </summary>
    internal static void LeaveOutLargeFiles(string backupFolder)
    {
        foreach (var f in Directory.EnumerateFiles(@"\\?\" + Path.Combine(backupFolder, "files"), "*", SearchOption.AllDirectories))
            if (new FileInfo(f).Length >= Large) File.Delete(f);
    }

    /// <summary>Every copied file of bob's folder (under 1 GB) is at its place under <paramref name="to"/>, byte for byte.</summary>
    internal static int AssertRestored(string backupFolder, string to)
    {
        using var reader = new FolderBackupReader(backupFolder);
        var rows = reader.Entries(MigrationIds.Files, EntryStatus.Copied)
            .Where(e => e.Kind == EntryKind.File && e.Size < Large && e.StoredRelPath.StartsWith(@"users\bob\", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(rows);
        foreach (var e in rows)
        {
            var restored = @"\\?\" + Path.Combine(to, e.StoredRelPath[@"users\bob\".Length..]);
            Assert.True(File.Exists(restored), $"Not restored: {e.StoredRelPath}");
            Assert.Equal(new FileInfo(@"\\?\" + BackupLayout.PathOf(backupFolder, e)).Length, new FileInfo(restored).Length);
            if (e.Size < 1 << 20) Assert.Equal(File.ReadAllBytes(@"\\?\" + BackupLayout.PathOf(backupFolder, e)), File.ReadAllBytes(restored));
        }
        return rows.Count;
    }

    [Fact]
    public void Apps_and_WiFi_are_shown_with_their_commands_and_nothing_is_run()
    {
        _f.BackUp();
        var empty = Directory.CreateDirectory(Path.Combine(_f.Root, "empty-path")).FullName;     // neither winget nor netsh can be found
        var (exit, output) = RunConstrained(Path.Combine(_f.Backup, MoveFiles.Script), "-Apps -Wifi -ShowOnly", empty);
        Assert.True(exit == 0, output);
        Assert.Contains($"winget \"import\" \"-i\" \"{_f.Backup}\\apps\\winget-import.json\" \"--ignore-versions\"", output, StringComparison.Ordinal);
        Assert.Contains($"netsh \"wlan\" \"add\" \"profile\" \"filename={_f.Backup}\\secrets\\wifi\\", output, StringComparison.Ordinal);
        Assert.Contains("\"user=current\"", output, StringComparison.Ordinal);
        Assert.DoesNotContain("not recognized", output, StringComparison.OrdinalIgnoreCase);       // nothing was started

        var (none, usage) = RunConstrained(Path.Combine(_f.Backup, MoveFiles.Script), "");
        Assert.Equal(0, none);
        Assert.Contains("Old users in this backup: bob", usage, StringComparison.Ordinal);
        var (bad, wrong) = RunConstrained(Path.Combine(_f.Backup, MoveFiles.Script), $"-User nobody -To '{Path.Combine(_f.Root, "x")}'");
        Assert.Equal(2, bad);
        Assert.Contains("There is no user 'nobody'", wrong, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_f.Root, "x")));
    }
}
