using System.Security.AccessControl;
using System.Security.Principal;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.3: the Defender pre-scan (the trusted MpCmdRun only, passive/off handled, findings blocked) and the online
/// re-check of opted-in signed files. MpCmdRun never runs here: the runner is a fake.
/// </summary>
public sealed class DefenderPreScanTests : IDisposable
{
    const string Ns = @"root\Microsoft\Windows\Defender";
    const string Backup = @"E:\PCPorter\OLDPC_20261128T100000Z_abc123";

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-defender");
    readonly List<(string Exe, string Args)> _started = [];
    readonly HashSet<string> _userWritable = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _notMicrosoft = new(StringComparer.OrdinalIgnoreCase);
    ProcessResult _answer = new(0, "Scan starting...\r\nScan finished.\r\nScanning E:\\PCPorter found no threats.\r\n", false);

    string ProgramData => Path.Combine(_dir.FullName, "ProgramData");
    string ProgramFiles => Path.Combine(_dir.FullName, "Program Files");
    string Newest => Path.Combine(ProgramData, "Microsoft", "Windows Defender", "Platform", "4.18.24090.11-0", "MpCmdRun.exe");
    string Older => Path.Combine(ProgramData, "Microsoft", "Windows Defender", "Platform", "4.18.23110.3-0", "MpCmdRun.exe");
    string Fallback => Path.Combine(ProgramFiles, "Windows Defender", "MpCmdRun.exe");

    public DefenderPreScanTests()
    {
        foreach (var exe in new[] { Newest, Older, Fallback })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllBytes(exe, [0x4D, 0x5A]);
        }
        Directory.CreateDirectory(Path.Combine(ProgramData, "Microsoft", "Windows Defender", "Platform", "not-a-version"));
    }

    public void Dispose() => TempTree.Remove(_dir.FullName);

    DefenderTools Tools(FakeWmiClient? wmi = null) => new(
        wmi ?? Wmi("Normal"),
        new Runner(this),
        new Signatures(this),
        new Ownership(this))
    {
        ProgramData = ProgramData,
        ProgramFiles = ProgramFiles,
        Timeout = TimeSpan.FromMinutes(5),
    };

    static FakeWmiClient Wmi(string mode, bool enabled = true) =>
        new FakeWmiClient().Add(Ns, "MSFT_MpComputerStatus", new Dictionary<string, object?> { ["AMRunningMode"] = mode, ["AntivirusEnabled"] = enabled });

    sealed class Runner(DefenderPreScanTests t) : IExternalRunner
    {
        public ProcessResult Run(string exe, IReadOnlyList<string> args, TimeSpan timeout)
        {
            t._started.Add((exe, string.Join(' ', args)));
            return t._answer;
        }
    }

    sealed class Signatures(DefenderPreScanTests t) : ISignatureChecker
    {
        public SignatureInfo Check(string path) => t._notMicrosoft.Contains(path)
            ? new SignatureInfo(SignatureStatus.Valid, "Contoso Ltd", false)
            : new SignatureInfo(SignatureStatus.Valid, "Microsoft Windows Publisher", true);
    }

    sealed class Ownership(DefenderPreScanTests t) : IAdminOwnership
    {
        public bool IsAdminOnly(string path) => !t._userWritable.Contains(path);
    }

    const string TwoThreats = """
        Scan starting...
        Scan finished.
        Scanning E:\PCPorter\OLDPC_20261128T100000Z_abc123 found 2 threats.

        <===========================LIST OF DETECTED THREATS==========================>
        ----------------------------- Threat information ------------------------------
        Threat                  : Virus:DOS/EICAR_Test_File
        Resources               : 2 total
            file                : E:\PCPorter\OLDPC_20261128T100000Z_abc123\files\users\bob\Downloads\eicar.txt
            file                : E:\PCPorter\OLDPC_20261128T100000Z_abc123\files\users\bob\Downloads\tools.zip->eicar.com
        -------------------------------------------------------------------------------
        ----------------------------- Threat information ------------------------------
        Threat                  : Trojan:Win32/Wacatac.B!ml
        Resources               : 1 total
            file                : E:\PCPorter\OLDPC_20261128T100000Z_abc123\secrets\wifi\Home.xml
        -------------------------------------------------------------------------------
        """;

    [Fact]
    public void The_newest_trusted_MpCmdRun_scans_the_backup_without_removing_anything()
    {
        var r = DefenderPreScan.Scan(Backup, Tools());
        Assert.Equal(PreScanState.Clean, r.State);
        Assert.True(r.CanRestore);
        Assert.False(r.NeedsOwnScan);
        var (exe, args) = Assert.Single(_started);
        Assert.Equal(Newest, exe);
        Assert.Equal($@"-Scan -ScanType 3 -File {Backup} -DisableRemediation", args);
    }

    [Fact]
    public void Findings_are_named_and_block_their_rows_archives_included()
    {
        _answer = new ProcessResult(2, TwoThreats.Replace("\n", "\r\n"), false);
        var r = DefenderPreScan.Scan(Backup + "\\", Tools());
        Assert.Equal(PreScanState.Findings, r.State);
        Assert.True(r.CanRestore);                                                 // the rest restores; the findings are blocked
        Assert.Equal(
            [
                ("Virus:DOS/EICAR_Test_File", Backup + @"\files\users\bob\Downloads\eicar.txt"),
                ("Virus:DOS/EICAR_Test_File", Backup + @"\files\users\bob\Downloads\tools.zip"),
                ("Trojan:Win32/Wacatac.B!ml", Backup + @"\secrets\wifi\Home.xml"),
            ],
            r.Findings.Select(f => (f.Threat, f.Path)));
        Assert.EndsWith($"-File {Backup} -DisableRemediation", _started.Single().Args);

        var reader = new FakeBackupReader(Backup)
            .AddFile(@"users\bob\Downloads\eicar.txt", [1]).AddFile(@"users\bob\Downloads\tools.zip", [2]).AddFile(@"users\bob\Documents\letter.txt", [3]);
        Assert.Equal([(MigrationIds.Files, @"users\bob\Downloads\eicar.txt"), (MigrationIds.Files, @"users\bob\Downloads\tools.zip")],
            r.Blocked(reader).Order());
        Assert.True(r.Blocks(Backup + @"\SECRETS\wifi\Home.xml"));
        Assert.Throws<InvalidOperationException>(() => r.ConfirmOwnScan());
    }


    [Theory]
    [InlineData("Passive Mode", true)]
    [InlineData("SxS Passive Mode", true)]
    [InlineData("EDR Block Mode", true)]
    [InlineData("Normal", false)]
    public void When_Defender_is_not_in_charge_the_owner_confirms_their_own_scan(string mode, bool enabled)
    {
        var r = DefenderPreScan.Scan(Backup, Tools(Wmi(mode, enabled)));
        Assert.Equal(PreScanState.NotActive, r.State);
        Assert.Empty(_started);
        Assert.True(r.NeedsOwnScan);
        Assert.False(r.CanRestore);
        Assert.Contains("I scanned the backup with my antivirus", r.Message, StringComparison.Ordinal);
        var confirmed = r.ConfirmOwnScan();
        Assert.True(confirmed.CanRestore);
        Assert.False(confirmed.ScannedByDefender);
    }

    [Fact]
    public void Defender_missing_or_unreadable_counts_as_not_in_charge()
    {
        Assert.Equal(DefenderState.Off, DefenderPreScan.ReadState(new FakeWmiClient()));
        Assert.Equal(DefenderState.Unknown, DefenderPreScan.ReadState(new FakeWmiClient().Fail(Ns, "MSFT_MpComputerStatus", WmiOutcome.AccessDenied)));
        Assert.Equal(PreScanState.NotActive, DefenderPreScan.Scan(Backup, Tools(new FakeWmiClient())).State);
        Assert.Empty(_started);
    }

    [Fact]
    public void An_MpCmdRun_a_user_could_change_or_not_signed_by_Microsoft_is_never_started()
    {
        _userWritable.Add(Newest);
        _notMicrosoft.Add(Older);
        DefenderPreScan.Scan(Backup, Tools());
        Assert.Equal(Fallback, Assert.Single(_started).Exe);                         // the next trusted one

        _started.Clear();
        _userWritable.Add(Fallback);
        var r = DefenderPreScan.Scan(Backup, Tools());
        Assert.Equal(PreScanState.Failed, r.State);
        Assert.Empty(_started);
        Assert.Contains("non-administrator", r.Message, StringComparison.Ordinal);
        Assert.True(r.ConfirmOwnScan().CanRestore);                                 // the owner can still scan with their own
    }

    [Fact]
    public void A_scan_that_times_out_or_fails_is_not_clean()
    {
        _answer = new ProcessResult(-1, "", true);
        Assert.Equal(PreScanState.Failed, DefenderPreScan.Scan(Backup, Tools()).State);
        _answer = new ProcessResult(unchecked((int)0x80508023), "", false);
        var failed = DefenderPreScan.Scan(Backup, Tools());
        Assert.Equal(PreScanState.Failed, failed.State);
        Assert.False(failed.CanRestore);
        _answer = new ProcessResult(2, "Scan finished. found 1 threats.", false);
        Assert.Equal(PreScanState.Failed, DefenderPreScan.Scan(Backup, Tools()).State);     // threats it does not name
    }

    [Fact]
    public void The_real_ownership_check_trusts_Windows_files_and_not_the_users_own()
    {
        Assert.True(AdminOwnership.Instance.IsAdminOnly(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        Assert.False(AdminOwnership.Instance.IsAdminOnly(Newest));                   // made by this (test) user
        Assert.False(AdminOwnership.Instance.IsAdminOnly(Path.Combine(_dir.FullName, "missing.exe")));
    }

    [Fact]
    public void A_folder_above_may_let_users_add_entries_as_C_ProgramData_does_but_not_delete_or_rename_them()
    {
        // C:\ProgramData as Windows ships it: owner SYSTEM; Users read, and (this folder and subfolders) create files and folders.
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        DirectorySecurity ProgramData()
        {
            var sec = new DirectorySecurity();
            sec.SetOwner(system);
            const InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { system, admins })
                sec.AddAccessRule(new(sid, FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new(users, FileSystemRights.ReadAndExecute, both, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new(users, FileSystemRights.WriteData | FileSystemRights.AppendData
                | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes,
                InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            return sec;
        }
        Assert.True(AdminOwnership.Ok(ProgramData(), parent: true));                // above PCPorter's own folder: fine
        Assert.False(AdminOwnership.Ok(ProgramData(), parent: false));              // as the folder an EXE is in: no
        var deletable = ProgramData();
        deletable.AddAccessRule(new(users, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
        Assert.False(AdminOwnership.Ok(deletable, parent: true));                  // could delete or rename what is inside
    }

    // ---- opted-in quarantined files ----

    sealed class Revocation(Func<string, RevocationResult> answer) : IRevocationChecker
    {
        public List<string> Checked { get; } = [];
        public RevocationResult Check(string path) { Checked.Add(path); return answer(path); }
    }

    static QuarantineRow Q(string path, string signature = "valid", bool optedIn = true) => new(path, 100, new string('a', 64), "extension", signature, "Contoso Ltd", optedIn);

    [Fact]
    public void Opted_in_signed_files_need_a_clean_Defender_scan_and_an_online_signature_with_no_revoked_certificate()
    {
        var reader = new FakeBackupReader(@"D:\", BackupReaderKind.OldDrive)
            .AddQuarantine(Q(@"D:\Users\bob\tool.exe"), present: true).AddQuarantine(Q(@"D:\Users\bob\revoked.exe"), present: true)
            .AddQuarantine(Q(@"D:\Users\bob\unsigned.exe", "unsigned"), present: true).AddQuarantine(Q(@"D:\Users\bob\gone.exe"))
            .AddQuarantine(Q(@"D:\Users\bob\infected.exe"), present: true).AddQuarantine(Q(@"D:\Users\bob\other.exe", optedIn: false), present: true);
        var scan = new PreScanResult(PreScanState.Findings, [new DefenderFinding("Trojan:Win32/X", @"d:\users\bob\INFECTED.exe")], "found");
        var revocation = new Revocation(p => p.EndsWith("revoked.exe", StringComparison.Ordinal) ? new RevocationResult(false, "a certificate in its chain was revoked") : new RevocationResult(true, null));

        var verdicts = OptInCheck.Check(reader, scan, revocation).ToDictionary(v => Path.GetFileName(v.Row.SourcePath), v => v);
        Assert.Equal(["gone.exe", "infected.exe", "revoked.exe", "tool.exe", "unsigned.exe"], verdicts.Keys.Order());
        Assert.True(verdicts["tool.exe"].Allowed);
        Assert.False(verdicts["revoked.exe"].Allowed);
        Assert.Contains("revoked", verdicts["revoked.exe"].Why, StringComparison.Ordinal);
        Assert.False(verdicts["unsigned.exe"].Allowed);
        Assert.False(verdicts["gone.exe"].Allowed);
        Assert.False(verdicts["infected.exe"].Allowed);
        Assert.Equal([@"D:\Users\bob\tool.exe", @"D:\Users\bob\revoked.exe"], revocation.Checked);     // only those that passed the rest
    }

    [Fact]
    public void The_owners_own_scan_is_not_enough_for_a_program()
    {
        var reader = new FakeBackupReader(@"D:\", BackupReaderKind.OldDrive).AddQuarantine(Q(@"D:\Users\bob\tool.exe"), present: true);
        var own = new PreScanResult(PreScanState.NotActive, [], "not active").ConfirmOwnScan();
        var revocation = new Revocation(_ => new RevocationResult(true, null));
        var v = Assert.Single(OptInCheck.Check(reader, own, revocation));
        Assert.False(v.Allowed);
        Assert.Contains("Defender did not scan it", v.Why, StringComparison.Ordinal);
        Assert.Empty(revocation.Checked);
    }
}
