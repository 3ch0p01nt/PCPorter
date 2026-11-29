using System.Text;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.5: mapped drives (the signed-in user's hive), network printers (caller operations, only as the signed-in
/// user), the hosts file merged (flagged lines never), Wi-Fi networks (machine-wide; the profile with its password
/// is never logged or kept in the journal) and VPN phonebooks merged; all undone; routed correctly when PCPorter runs
/// as another account.
/// </summary>
public sealed class NetworkRestoreTests : IDisposable
{
    const string Hosts = @"C:\Windows\System32\drivers\etc\hosts";
    const string WifiKey = "Canary-Wifi-Key-7319";
    static readonly string Phonebook = Profile + @"\" + NetworkGroup.UserPhonebook;
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    sealed class FakeWifi : IWifiProfiles
    {
        public Dictionary<string, byte[]> Profiles { get; } = [];
        public bool Exists(string name) => Profiles.ContainsKey(name);
        public void Add(byte[] profileXml)
        {
            var name = System.Text.RegularExpressions.Regex.Match(Encoding.UTF8.GetString(profileXml), "<name>([^<]+)</name>").Groups[1].Value;
            Profiles[name] = profileXml;
        }
        public void Delete(string name) => Profiles.Remove(name);
    }

    static byte[] WlanXml(string name, string? key) => Encoding.UTF8.GetBytes(
        $"<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><name>{name}</name><MSM><security><authEncryption><authentication>WPA2PSK</authentication></authEncryption>" +
        (key is null ? "" : $"<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{key}</keyMaterial></sharedKey>") + "</security></MSM></WLANProfile>");

    void Network()
    {
        _h.Payload("network", ItemJson.Write(new NetworkPayload(
            [new MappedDrive("bob", "S", @"\\nas\share", "bob"), new MappedDrive("bob", "C", @"\\nas\c", null), new MappedDrive("ann", "T", @"\\nas\ann", null)],
            [new PrinterEntry(@"\\print\hp", "bob", true, null, null), new PrinterEntry("Canon local", null, false, "USB001", "Canon"), new PrinterEntry(@"\\print\ann", "ann", true, null, null)],
            [new VpnEntry("Work", "bob", "vpn.example.com", "IKEv2")],
            [new HostsEntry("10.0.0.5", ["nas.home"], false, null), new HostsEntry("10.0.0.6", ["google.com"], true, "Points google.com elsewhere: not carried over."),
             new HostsEntry("1.2.3.4", ["windowsupdate.com"], false, null) /* tampered: claims not flagged */, new HostsEntry("127.0.0.1", ["dev.local"], false, null)],
            [])));
        _h.Keep("wifi", @"secrets\wifi\Home.xml", WlanXml("Home", WifiKey));
        _h.Keep("wifi", @"secrets\wifi\Cafe.xml", WlanXml("Cafe", null));
        _h.Backup.AddStored(@"secrets\vpn\bob\rasphone.pbk", "[Work]\r\nPhoneNumber=vpn.example.com\r\nVpnStrategy=7\r\n[Home VPN]\r\nPhoneNumber=home.example.com\r\n"u8.ToArray());
        _h.Backup.AddPayload(MigrationIds.Secrets, SecretsItem.PayloadKey, ItemJson.Write(new SecretsPayload(true,
            [new WifiProfile("Home", "wpa2psk", true, @"secrets\wifi\Home.xml"), new WifiProfile("Cafe", "wpa2psk", false, @"secrets\wifi\Cafe.xml"), new WifiProfile("Office", "wpa2psk", true, @"secrets\wifi\Office.xml")],
            [], [], [new VpnPhonebook("bob", @"secrets\vpn\bob\rasphone.pbk")], [], [])));
    }

    static FakeTargetSystem NewPc(bool callerIsUser) => new FakeTargetSystem(Me, callerIsUser)
        .PlantFile(Hosts, "# Copyright (c) Microsoft Corp.\r\n127.0.0.1 dev.local\r\n"u8.ToArray())
        .PlantFile(Phonebook, "[Home VPN]\r\nPhoneNumber=other.example.com\r\n"u8.ToArray());

    (SettingsRestoreHarness.Ran Ran, FakeWifi Wifi) Run(ITargetSystem target)
    {
        var wifi = new FakeWifi();
        wifi.Profiles["Office"] = [1];                                                        // this PC knows it already
        var settings = new SettingsItem();
        var secrets = new SecretsItem(wifi: wifi);
        var context = _h.Context(target);
        var selected = settings.Preview(context, default).Concat(secrets.Preview(context, default)).Where(a => a.Selected).ToList();
        var paths = RestorePaths.Under(Path.Combine(_h.Folder, "run-" + Guid.NewGuid().ToString("N")));
        var result = new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [settings, secrets], Selected = selected, Paths = paths, WriterPrivilege = () => new NoPrivilege(),
        }).Run();
        return (new SettingsRestoreHarness.Ran(result, paths, context, settings), wifi);
    }

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    UndoResult Undo(SettingsRestoreHarness.Ran ran, ITargetSystem target, FakeWifi wifi) =>
        RestoreRuns.Undo(ran.Paths, ran.Result.RunId, target, new UndoServices { Items = [new SettingsItem(), new SecretsItem(wifi: wifi)], Context = ran.Context with { Target = target } });

    [Fact]
    public void Drives_printers_hosts_Wi_Fi_and_VPN_come_back_for_the_signed_in_user_and_undo_takes_them_all_back()
    {
        Network();
        var fake = NewPc(callerIsUser: true);
        var before = fake.Snapshot();
        var (ran, wifi) = Run(fake);
        Assert.True(ran.Result.Failed == 0, string.Join("; ", ran.Result.Actions.Where(a => a.Status == ActionStatus.Failed).Select(a => a.Note)));

        Assert.Equal(@"\\nas\share", TextOf(fake, @"Network\S", "RemotePath"));
        Assert.Equal(TargetValue.DWord(1), fake.GetValue(RegistryRoot.User, @"Network\S", "ConnectionType"));
        Assert.False(fake.KeyExists(RegistryRoot.User, @"Network\C"));                         // C: is this PC's own
        Assert.False(fake.KeyExists(RegistryRoot.User, @"Network\T"));                         // ann's
        Assert.Equal([CallerOps.PrinterAdd], fake.CallerOperations.Select(o => o.Name));
        Assert.Equal(@"\\print\hp", fake.CallerOperations[0].Args[0]);
        var note = ran.Action("network").Note!;
        Assert.Contains("Canon local", note, StringComparison.Ordinal);
        Assert.Contains("google.com", note, StringComparison.Ordinal);

        var hosts = Encoding.UTF8.GetString(fake.Content(Hosts)!);
        Assert.Contains("10.0.0.5 nas.home", hosts, StringComparison.Ordinal);
        Assert.DoesNotContain("google.com", hosts, StringComparison.Ordinal);
        Assert.DoesNotContain("windowsupdate.com", hosts, StringComparison.Ordinal);            // judged again, whatever the payload says
        Assert.Single(hosts.Split('\n'), l => l.Contains("dev.local", StringComparison.Ordinal));

        Assert.Equal(["Cafe", "Home", "Office"], wifi.Profiles.Keys.Order(StringComparer.Ordinal));
        Assert.Contains(WifiKey, Encoding.UTF8.GetString(wifi.Profiles["Home"]), StringComparison.Ordinal);
        Assert.Equal([1], wifi.Profiles["Office"]);                                            // left as it is
        var pbk = Encoding.UTF8.GetString(fake.Content(Phonebook)!);
        Assert.Contains("[Work]", pbk, StringComparison.Ordinal);
        Assert.Contains("other.example.com", pbk, StringComparison.Ordinal);                   // this PC's own Home VPN is kept
        Assert.DoesNotContain("home.example.com", pbk, StringComparison.Ordinal);

        Assert.True(Undo(ran, fake, wifi).Complete);
        Assert.Equal(["Office"], wifi.Profiles.Keys);
        Assert.Equal([CallerOps.PrinterAdd, CallerOps.PrinterRemove], fake.CallerOperations.Select(o => o.Name));
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void When_PCPorter_runs_as_another_account_drives_and_Wi_Fi_still_come_back_and_printers_wait_for_Finish_my_move()
    {
        Network();
        var fake = NewPc(callerIsUser: false);
        var (ran, wifi) = Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(@"\\nas\share", TextOf(fake, @"Network\S", "RemotePath"));              // HKEY_USERS\<signed-in SID>: right either way
        Assert.Contains("Home", wifi.Profiles.Keys);                                            // machine-wide
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);
        Assert.Contains(@"Printer \\print\hp: added when you sign in", ran.Action("network").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Wi_Fi_password_is_never_in_the_journal_the_notes_or_an_unmarked_undo_copy()
    {
        Network();
        var fake = NewPc(callerIsUser: true);
        var (ran, _) = Run(fake);
        Assert.DoesNotContain(ran.Result.Actions, a => (a.Note ?? "").Contains(WifiKey, StringComparison.Ordinal) || a.Json.Contains(WifiKey, StringComparison.Ordinal));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(ran.Paths.RunFolder(ran.Result.RunId), "*", SearchOption.AllDirectories)
                     .Concat(Directory.Exists(ran.Paths.UndoFolder(ran.Result.RunId)) ? Directory.EnumerateFiles(ran.Paths.UndoFolder(ran.Result.RunId)) : []))
        {
            var bytes = File.ReadAllBytes(file);
            Assert.False(Encoding.UTF8.GetString(bytes).Contains(WifiKey, StringComparison.Ordinal) || Encoding.Unicode.GetString(bytes).Contains(WifiKey, StringComparison.Ordinal), file);
        }
        using var journal = RestoreJournal.Open(ran.Paths.RunFolder(ran.Result.RunId));
        Assert.All(journal.Rows().Where(r => r.Step.Kind == JournalStep.File && r.Step.Target.EndsWith("rasphone.pbk", StringComparison.OrdinalIgnoreCase)), r => Assert.True(r.Secret));
    }

    [Theory]
    [InlineData(@"\\print\hp", true)]
    [InlineData(@"\\print\hp\..\x", false)]
    [InlineData(@"print\hp", false)]
    [InlineData(@"\\print", false)]
    [InlineData("\\\\pr\nint\\hp", false)]
    public void Only_shared_printer_names_are_added(string name, bool ok)
    {
        if (ok) Assert.Equal(name, CallerOps.AddPrinter(name).Args[0]);
        else Assert.Throws<ArgumentException>(() => CallerOps.AddPrinter(name));
    }

    [Fact]
    public void Wi_Fi_is_never_changed_inside_a_test_run() => Assert.Throws<InvalidOperationException>(() => new NetshWifiProfiles(_h.Folder));

    [Fact]
    public void On_the_redirected_target_drives_hosts_and_VPN_are_restored_and_undone()
    {
        Network();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        real.WriteFile(Hosts, new MemoryStream("127.0.0.1 dev.local\r\n"u8.ToArray()));
        var before = real.SnapshotLines();
        var (ran, wifi) = Run(real);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(@"\\nas\share", TextOf(real, @"Network\S", "RemotePath"));
        Assert.Contains("10.0.0.5 nas.home", File.ReadAllText(Path.Combine(_h.Folder, "pc", "files", "C", Hosts[3..])), StringComparison.Ordinal);
        Assert.Contains("[Work]", File.ReadAllText(Path.Combine(_h.Folder, "pc", "files", "C", Phonebook[3..])), StringComparison.Ordinal);
        Assert.True(Undo(ran, real, wifi).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }
}
