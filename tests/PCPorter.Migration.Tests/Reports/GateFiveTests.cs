using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Gate 5 (plan 14, phase 5): every page and file a move leaves for the owner is there after the fixture's backup and
/// restore, holds no secret (the canary, in UTF-8 and UTF-16) and no emoji, follows the page rules, and is never written
/// into a cloud-synced folder; the goldens are the per-task tests. And the manual fallback restores the fixture's files
/// from a backup whose permissions name only unknown accounts (the old PC's), in Constrained Language Mode, while
/// HOW-TO-RESTORE.txt gives the elevated robocopy /B line for when the drive's permissions refuse a plain copy.
/// </summary>
public sealed class GateFiveTests : IDisposable
{
    const string OldPcAccount = "S-1-5-21-9-9-9-1001";       // no account of this PC
    readonly MoveFixture _f = new();

    public void Dispose()
    {
        // The test gave the folder a protected ACL: hand it back to the inherited one so it can be removed.
        var users = Path.Combine(_f.Backup, "files", "users");
        if (Directory.Exists(users)) Icacls(users, "/reset", "/T", "/C", "/Q");
        _f.Dispose();
    }

    static readonly byte[][] Canaries = [Encoding.UTF8.GetBytes(OldPcDrive.Canary), Encoding.Unicode.GetBytes(OldPcDrive.Canary)];

    [Fact]
    public void Every_page_is_there_without_a_secret_or_an_emoji_and_never_in_a_cloud_folder()
    {
        _f.BackUp();
        var (run, _) = _f.Restore(new FakeTargetSystem(MoveFixture.Me));
        var backupPages = new[] { MoveFiles.Backup, MoveFiles.Checklist, MoveFiles.HowTo, MoveFiles.Script }.Select(n => Path.Combine(_f.Backup, n));
        var runPages = new[] { MoveFiles.Migration, MoveFiles.Checklist, MoveFiles.BeforeYouWipe }.Select(n => Path.Combine(_f.Paths.RunFolder(run.RunId), n));
        foreach (var page in backupPages.Concat(runPages))
        {
            Assert.True(File.Exists(page), $"Missing: {page}");
            var bytes = File.ReadAllBytes(page);
            Assert.False(Canaries.Any(c => bytes.AsSpan().IndexOf(c) >= 0), $"The canary secret is in {page}.");
            var text = Encoding.UTF8.GetString(bytes);
            Assert.Empty(MovePageRules.TextViolations(text));
            if (page.EndsWith(".html", StringComparison.Ordinal)) MovePageRules.AssertHolds(text);
        }

        var cloud = Path.Combine(_f.Root, "OneDrive - Contoso", "Move");
        Assert.Throws<IOException>(() => PCPorter.Reports.ReportKit.Write(cloud, MoveFiles.Checklist, "<p>x</p>"));
        Assert.False(File.Exists(Path.Combine(cloud, MoveFiles.Checklist)));
    }

    static void Icacls(string path, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(path);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(60_000)) { p.Kill(); Assert.Fail("icacls did not finish."); }
        Assert.True(p.ExitCode == 0, $"icacls {string.Join(' ', args)}: {output}");
    }

    static IEnumerable<SecurityIdentifier> Sids(string path) =>
        new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => (SecurityIdentifier)r.IdentityReference);

    [Fact]
    public void The_manual_fallback_restores_the_fixture_files_from_a_backup_whose_permissions_name_unknown_accounts()
    {
        _f.BackUp();
        ManualRestoreTests.LeaveOutLargeFiles(_f.Backup);
        // As on the old PC's NTFS drive: bob's folder is the old account's, with no inherited permissions. This test's
        // own account keeps access (a plain copy, as on exFAT or after taking ownership); the elevated /B line is for when it has none.
        var me = WindowsIdentity.GetCurrent().User!.Value;
        var users = Path.Combine(_f.Backup, "files", "users");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { OldPcAccount, me })        // icacls refuses a SID it cannot name; .NET writes it as is
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(users).SetAccessControl(acl);
        Icacls(Path.Combine(users, "bob"), "/reset", "/T", "/C", "/Q");
        var sample = Directory.EnumerateFiles(Path.Combine(users, "bob"), "*", SearchOption.AllDirectories).First();
        Assert.Contains(new SecurityIdentifier(OldPcAccount), Sids(sample));

        var to = Path.Combine(_f.Root, "newpc-root", "Users", "dennis");
        var (exit, output) = ManualRestoreTests.RunConstrained(Path.Combine(_f.Backup, MoveFiles.Script), $"-User bob -To '{to}'");
        Assert.True(exit == 0, output);
        Assert.Contains("Language mode: ConstrainedLanguage", output, StringComparison.Ordinal);
        Assert.True(ManualRestoreTests.AssertRestored(_f.Backup, to) > 10);
        // robocopy /COPY:DAT copies no permissions: the restored files take the new folder's own, never the old account.
        foreach (var f in Directory.EnumerateFiles(@"\\?\" + to, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(new SecurityIdentifier(OldPcAccount), Sids(f));

        var howTo = File.ReadAllText(Path.Combine(_f.Backup, MoveFiles.HowTo));
        Assert.Contains($"robocopy \"{_f.Backup}\\files\\users\\bob\" \"C:\\Users\\YOUR-NAME\" /E /B /COPY:DAT /DCOPY:T /XJ /R:1 /W:1", howTo, StringComparison.Ordinal);
        Assert.Contains("robocopy /B reads them as an administrator", howTo, StringComparison.Ordinal);
    }
}
