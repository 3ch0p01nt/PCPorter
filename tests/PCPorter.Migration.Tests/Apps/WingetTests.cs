using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Restore;

namespace PCPorter.Migration.Tests.Apps;

/// <summary>
/// Task 4.2a: the winget runner (spike 0.6, plan 8.1): the exit-code table, one install per package with the spike's
/// arguments, a retry for busy or broken downloads only, the pending-restart check after exit 0, time limits, and
/// winget located only in the admin-owned App Installer folder. winget itself is never started.
/// </summary>
public sealed class WingetTests
{
    /// <summary>Answers with the next exit codes in turn and records every call.</summary>
    public sealed class FakeWinget(params int[] codes) : IWingetProcess
    {
        int _next;
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public string Output { get; init; } = "";
        public bool TimeOut { get; init; }
        public Action? During { get; init; }

        public ProcessResult Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add(args);
            During?.Invoke();
            if (TimeOut) return new ProcessResult(-1, "", true);
            var code = codes.Length == 0 ? 0 : codes[Math.Min(_next++, codes.Length - 1)];
            return new ProcessResult(code, Output, false);
        }
    }

    public sealed class FakeFlags : IRebootFlags
    {
        public HashSet<string> Set { get; } = [];
        public IReadOnlySet<string> Pending() => Set.ToHashSet();
    }

    static int C(uint code) => unchecked((int)code);

    /// <summary>The spike's verified table (docs/spikes/winget-elevated.md), row by row.</summary>
    public static TheoryData<uint, WingetOutcome, bool> Table => new()
    {
        { 0x00000000, WingetOutcome.Installed, true },
        { 0x8A150061, WingetOutcome.AlreadyInstalled, true },
        { 0x8A15002B, WingetOutcome.AlreadyInstalled, true },
        { 0x8A15010D, WingetOutcome.AlreadyInstalled, true },
        { 0x8A15010E, WingetOutcome.AlreadyInstalled, true },
        { 0x8A150109, WingetOutcome.InstalledRestartToFinish, true },
        { 0x8A15010A, WingetOutcome.RestartFirst, false },
        { 0x8A15010B, WingetOutcome.RestartStarted, false },
        { 0x8A150010, WingetOutcome.NoApplicableInstaller, false },
        { 0x8A150011, WingetOutcome.Security, false },
        { 0x8A15002D, WingetOutcome.Security, false },
        { 0x8A150060, WingetOutcome.Security, false },
        { 0x8A15003F, WingetOutcome.Security, false },
        { 0x8A15005E, WingetOutcome.Security, false },
        { 0x8A150056, WingetOutcome.NeedsUser, false },
        { 0x8A15007D, WingetOutcome.NeedsUser, false },
        { 0x8A150014, WingetOutcome.NotFound, false },
        { 0x8A150016, WingetOutcome.Bug, false },
        { 0x8A150041, WingetOutcome.Bug, false },
        { 0x8A150046, WingetOutcome.Bug, false },
        { 0x8A150101, WingetOutcome.InUse, false },
        { 0x8A150103, WingetOutcome.InUse, false },
        { 0x8A150111, WingetOutcome.InUse, false },
        { 0x8A150102, WingetOutcome.Transient, false },
        { 0x8A15006D, WingetOutcome.Transient, false },
        { 0x8A150008, WingetOutcome.Transient, false },
        { 0x8A15002E, WingetOutcome.Transient, false },
        { 0x8A150086, WingetOutcome.Transient, false },
        { 0x8A150107, WingetOutcome.NoNetwork, false },
        { 0x8A150105, WingetOutcome.DiskFull, false },
        { 0x8A15010C, WingetOutcome.Cancelled, false },
        { 0x8A15010F, WingetOutcome.Blocked, false },
        { 0x8A15003A, WingetOutcome.Blocked, false },
        { 0x8A15001B, WingetOutcome.Blocked, false },
        { 0x8A15001C, WingetOutcome.Blocked, false },
        { 0x8A150113, WingetOutcome.NotSupported, false },
        { 0x8A150005, WingetOutcome.Cancelled, false },
    };

    [Theory, MemberData(nameof(Table))]
    public void Every_exit_code_of_the_spike_s_table_means_what_the_table_says(uint code, WingetOutcome outcome, bool pass)
    {
        var c = ExitCodeMap.Of(C(code));
        Assert.Equal((code, outcome, pass), (c.Code, c.Outcome, c.Pass));
        Assert.False(string.IsNullOrWhiteSpace(c.Message));
        Assert.Equal(outcome == WingetOutcome.Transient, c.RetryOnce);
    }

    [Fact]
    public void The_map_holds_exactly_the_table_and_an_unknown_code_fails_with_its_hex_code()
    {
        Assert.Equal(Table.Count, ExitCodeMap.All.Count);
        var unknown = ExitCodeMap.Of(C(0x8A15FFFF));
        Assert.Equal((WingetOutcome.Failed, false), (unknown.Outcome, unknown.Pass));
        Assert.Contains("0x8A15FFFF", unknown.Message, StringComparison.Ordinal);
        Assert.Equal(WingetOutcome.Failed, ExitCodeMap.Of(1).Outcome);
    }

    [Fact]
    public void One_install_per_package_with_the_spike_s_arguments_and_never_force_or_ignore_hash()
    {
        var process = new FakeWinget(0);
        var r = new WingetInstaller(process, new FakeFlags()).InstallForMachine("7zip.7zip", "winget");
        Assert.True(r.Ok);
        Assert.Equal(["install", "--id", "7zip.7zip", "--exact", "--source", "winget", "--scope", "machine", "--no-upgrade", "--silent",
            "--disable-interactivity", "--accept-package-agreements", "--accept-source-agreements"], Assert.Single(process.Calls));

        var user = new FakeWinget(0);
        Assert.True(new WingetInstaller(user, new FakeFlags()).InstallForUser("9NKSQGP7F2NH", "msstore").UserScope);
        Assert.DoesNotContain("--scope", Assert.Single(user.Calls));
        foreach (var args in process.Calls.Concat(user.Calls))
            Assert.DoesNotContain(args, a => a is "--force" or "--ignore-security-hash" or "--allow-reboot" or "import");
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("--force")]
    [InlineData("x;calc")]
    [InlineData("x\" --force \"")]
    [InlineData("")]
    public void A_package_id_that_is_not_one_argument_is_refused(string id) =>
        Assert.Throws<ArgumentException>(() => WingetInstaller.InstallArgs(id, "winget", true));

    [Fact]
    public void Only_the_winget_and_msstore_sources_are_used() =>
        Assert.Throws<ArgumentException>(() => WingetInstaller.InstallArgs("7zip.7zip", "https://evil.example/source", true));

    [Fact]
    public void A_busy_or_broken_download_is_tried_once_more_and_then_fails_with_Retry()
    {
        var once = new FakeWinget(C(0x8A150102), 0);
        var r = new WingetInstaller(once, new FakeFlags()).InstallForMachine("7zip.7zip", "winget");
        Assert.Equal((true, 2), (r.Ok, r.Attempts));

        var twice = new FakeWinget(C(0x8A150008), C(0x8A150008), 0);
        r = new WingetInstaller(twice, new FakeFlags()).InstallForMachine("7zip.7zip", "winget");
        Assert.Equal((WingetOutcome.Transient, 2), (r.Outcome, r.Attempts));
        Assert.Equal(2, twice.Calls.Count);
    }

    [Theory]
    [InlineData(0x8A150011u)]
    [InlineData(0x8A150010u)]
    [InlineData(0x8A150056u)]
    public void Security_scope_and_elevation_failures_are_never_retried(uint code)
    {
        var process = new FakeWinget(C(code), 0);
        var r = new WingetInstaller(process, new FakeFlags()).InstallForMachine("7zip.7zip", "winget");
        Assert.False(r.Ok);
        Assert.Single(process.Calls);
    }

    [Fact]
    public void Exit_0_with_a_new_pending_restart_flag_is_installed_but_needs_a_restart()
    {
        var flags = new FakeFlags();
        flags.Set.Add("wu");                                                    // already pending before: not this install's
        var process = new FakeWinget(0) { During = () => flags.Set.Add("rename:3") };
        var r = new WingetInstaller(process, flags).InstallForMachine("Some.Msi", "winget");
        Assert.Equal((true, WingetOutcome.InstalledRestartToFinish), (r.Ok, r.Outcome));

        var quiet = new WingetInstaller(new FakeWinget(0), flags).InstallForMachine("Some.Msi", "winget");
        Assert.Equal(WingetOutcome.Installed, quiet.Outcome);
    }

    [Fact]
    public void A_hanging_installer_is_stopped_at_its_time_limit_and_fails_with_Retry()
    {
        var r = new WingetInstaller(new FakeWinget { TimeOut = true }, new FakeFlags(), new WingetOptions { InstallTimeout = TimeSpan.FromMinutes(30) })
            .InstallForMachine("7zip.7zip", "winget");
        Assert.Equal((false, WingetOutcome.TimedOut), (r.Ok, r.Outcome));
        Assert.Contains("30 minutes", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Its_output_is_logged_redacted()
    {
        var log = new List<string>();
        new WingetInstaller(new FakeWinget(0) { Output = "Installer log: password=Hunter2Secret!" }, new FakeFlags(), log: log.Add).InstallForMachine("7zip.7zip", "winget");
        Assert.DoesNotContain("Hunter2Secret", Assert.Single(log), StringComparison.Ordinal);
    }

    [Fact]
    public void A_winget_without_the_options_PCPorter_passes_is_too_old()
    {
        Assert.True(new WingetInstaller(new FakeWinget(0) { Output = "v1.29.380 --no-upgrade --disable-interactivity" }, new FakeFlags()).Check().Ready);
        var old = new WingetInstaller(new FakeWinget(0) { Output = "v1.2.10271 --scope --silent" }, new FakeFlags()).Check();
        Assert.False(old.Ready);
        Assert.Contains("App Installer", old.Problem, StringComparison.Ordinal);
        Assert.False(new WingetInstaller(new FakeWinget { TimeOut = true }, new FakeFlags()).Check().Ready);
    }

    const string ProgramFiles = @"C:\Program Files", LocalAppData = @"C:\Users\bob\AppData\Local";

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.379.0_x64__8wekyb3d8bbwe\winget.exe", true)]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.379.0_arm64__8wekyb3d8bbwe\WINGET.EXE", true)]
    [InlineData(@"C:\Users\bob\AppData\Local\Microsoft\WindowsApps\winget.exe", false)]                 // the user-writable alias
    [InlineData(@"C:\Users\bob\AppData\Local\Microsoft\WindowsApps\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\winget.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Evil.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\winget.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__evilpublisher\winget.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\sub\winget.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\..\..\..\Temp\winget.exe", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\other.exe", false)]
    [InlineData(@"\\server\share\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\winget.exe", false)]
    [InlineData(@"C:\Temp\winget.exe", false)]
    public void Winget_is_only_started_from_the_admin_owned_App_Installer_folder(string exe, bool allowed) =>
        Assert.Equal(allowed, AppInstallerLocator.IsAllowedPath(exe, ProgramFiles, LocalAppData));

    sealed class Signatures(SignatureInfo info) : ISignatureChecker { public SignatureInfo Check(string path) => info; }
    sealed class Ownership(bool adminOnly) : IAdminOwnership { public bool IsAdminOnly(string path) => adminOnly; }

    [Fact]
    public void Winget_is_never_started_inside_a_test_run() =>
        Assert.Throws<InvalidOperationException>(() => new WingetProcess(new AppInstallerLocator(new Signatures(new(SignatureStatus.Valid, "Microsoft Corporation", true)), new Ownership(true))));
}
