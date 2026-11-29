using System.Text;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>For restore 4.5 and 4.6: mapped drives, printers, VPN, hosts; Start pins (live Export-StartLayout, start2.bin kept) and taskbar pins.</summary>
public sealed class NetworkPinsSettingsTests
{
    [Fact]
    public void Drives_printers_vpn_and_hosts_are_kept_and_redirects_of_well_known_sites_flagged()
    {
        using var f = new SettingsFixture();
        var json = f.Read(WindowsSettings.Network);
        var p = ItemJson.Read<NetworkPayload>(json);
        Assert.Equal(new MappedDrive("bob", "Z", @"\\nas\photos", @"nas\bob"), p.Drives.Single());
        Assert.Contains(new PrinterEntry(@"\\printsrv\Floor2", "bob", true, null, null), p.Printers);
        Assert.Contains(new PrinterEntry("Office Laser", null, false, "IP_192.168.1.50", "HP Universal Printing PCL 6"), p.Printers);
        Assert.DoesNotContain(p.Printers, x => x.Name.StartsWith("Microsoft Print", StringComparison.Ordinal));        // every Windows has it
        Assert.Equal([new VpnEntry("Work VPN", "bob", "vpn.contoso.example", "IKEv2"), new VpnEntry("Home", "bob", "home.example", null)], p.Vpn);
        Assert.Equal(["nas.home", "ads.example", "www.paypal.com"], p.Hosts.Select(h => h.Names[0]));
        Assert.Equal((true, "Points www.paypal.com elsewhere: not carried over."), (p.Hosts[2].Flagged, p.Hosts[2].Reason));
        Assert.False(p.Hosts[1].Flagged);                                                   // an ad block, not a redirect of a known site
        Golden.Check("settings-network.json", f.Scrub(json));
    }

    [Theory]
    [InlineData("127.0.0.1 localhost", 0, false)]
    [InlineData("1.2.3.4 update.microsoft.com", 1, true)]
    [InlineData("1.2.3.4 notmicrosoft.com", 1, false)]
    [InlineData("not-an-ip microsoft.com", 0, false)]
    [InlineData("1.2.3.4 # only a comment", 0, false)]
    [InlineData("1.2.3.4 a.example B.Google.COM", 1, true)]
    public void Hosts_lines_are_parsed_and_flagged(string line, int entries, bool flagged)
    {
        var list = NetworkGroup.ParseHosts(line);
        Assert.Equal(entries, list.Count);
        Assert.Equal(flagged, list.Any(h => h.Flagged));
    }

    sealed class FakeStartLayout(string? sid, string json) : IStartLayoutExporter
    {
        public List<string> Calls { get; } = [];
        public string? AccountSid => sid;

        public string? Export(string workFolder)
        {
            Calls.Add(workFolder);
            Directory.CreateDirectory(workFolder);
            var file = Path.Combine(workFolder, "layout.json");
            File.WriteAllText(file, json);
            return file;
        }
    }

    const string Layout = """{"pinnedList":[{"desktopAppLink":"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\File Explorer.lnk"},{"packagedAppId":"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"}]}""";

    [Fact]
    public void From_an_old_drive_start2_bin_is_kept_the_taskbar_listed_and_no_export_is_tried()
    {
        var exporter = new FakeStartLayout(OldPcDrive.BobSid, Layout);
        using var f = new SettingsFixture(tools: new SettingsTools(StartLayout: exporter));
        var json = f.Read(WindowsSettings.Pins);
        var bob = ItemJson.Read<PinsPayload>(json).Users.Single();
        Assert.Empty(exporter.Calls);                                                   // offline: Export-StartLayout would read THIS PC
        Assert.Null(bob.StartPins);
        Assert.Equal("start2.bin", Path.GetFileName(bob.Files.Single().StoredAt));
        Assert.Equal([new TaskbarPin("Family Photos", @"C:\Program Files\Family Photos\photos.exe"), new TaskbarPin("File Explorer", @"C:\Windows\explorer.exe")], bob.Taskbar);
        Assert.Contains(ItemJson.Read<PinsPayload>(json).Notes, n => n.Contains("running old PC", StringComparison.Ordinal));
        Golden.Check("settings-pins.json", f.Scrub(json));
    }

    [Fact]
    public void On_the_running_old_PC_the_signed_in_users_start_layout_is_exported_through_the_work_folder()
    {
        var dir = Directory.CreateTempSubdirectory("pcporter-pins");
        try
        {
            var bob = new UserProfile(OldPcDrive.BobSid, "bob", Path.Combine(dir.FullName, "drive", "Users", "bob"), null, @"C:\Users\bob");
            var other = new UserProfile("S-1-5-21-1111-2222-3333-1002", "ann", Path.Combine(dir.FullName, "drive", "Users", "ann"), null, @"C:\Users\ann");
            using var source = new FakeSystemSource(Path.Combine(dir.FullName, "drive"), users: [bob, other], live: true);
            var exporter = new FakeStartLayout(bob.Sid, Layout);
            var work = Path.Combine(dir.FullName, "work");
            var backup = Path.Combine(dir.FullName, "backup");
            var p = WindowsSettings.Pins.ReadPayload(new SettingsContext(source, [bob, other], backup, work, new SettingsTools(StartLayout: exporter)), [], CancellationToken.None);

            var pins = p.Users.Single(u => u.User == "bob");
            Assert.Equal([@"%APPDATA%\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"], pins.StartPins);
            Assert.Equal(Layout, File.ReadAllText(Path.Combine(backup, pins.Files.Single().StoredAt), Encoding.UTF8));
            Assert.StartsWith(work + Path.DirectorySeparatorChar, exporter.Calls.Single(), StringComparison.OrdinalIgnoreCase);   // private work folder, never %TEMP%
            Assert.False(Directory.Exists(exporter.Calls.Single()));                    // the export does not stay behind
            Assert.Null(p.Users.Single(u => u.User == "ann").StartPins);                // Export-StartLayout acts as the caller: only bob's own
        }
        finally { TempTree.Remove(dir.FullName); }
    }

    [Fact]
    public void An_export_that_is_not_a_start_layout_is_not_kept()
    {
        Assert.Null(PinsGroup.Pins(Encoding.UTF8.GetBytes("""{"other":1}""")));
        Assert.Null(PinsGroup.Pins(Encoding.UTF8.GetBytes("not json")));
        Assert.Equal(["x"], PinsGroup.Pins(Encoding.UTF8.GetBytes("""{"pinnedList":[{"desktopAppId":"x"},3]}""")));
    }
}
