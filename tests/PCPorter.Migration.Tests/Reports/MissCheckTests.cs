using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.Migration.Tests.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.5: "Did we miss anything?" against the fixture's backup on the fake new PC. A restore that left out one
/// document, one Wi-Fi network, the user's fonts and one app: exactly those are red, each with its Fix (the item's own
/// restore steps); everything else is green. Running the fixes makes them green; only the file the fake never takes
/// (over 1 GB) stays missing. The check only reads.
/// </summary>
public sealed class MissCheckTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    /// <summary>"Installed" = the fake winget was asked to install its id.</summary>
    sealed class Installed(GateFourTests.Tools tools) : IInstalledApps
    {
        public bool? IsInstalled(AppEntry app) =>
            app.Winget is { } w ? tools.Winget.Calls.Any(c => c.Contains(w.Id)) : null;
    }

    /// <summary>What Windows does on Add-Printer: the connection key in the user's hive (the fake only records the call).</summary>
    static void WindowsConnectsPrinters(FakeTargetSystem target)
    {
        foreach (var op in target.CallerOperations.Where(o => o.Name == CallerOps.PrinterAdd))
            target.PlantValue(RegistryRoot.User, @"Printers\Connections\" + op.Args[0].Replace('\\', ','), "Server", TargetValue.String("x"));
    }

    static bool LeftOut(RestoreAction a) =>
        a.Label.EndsWith(@"\Downloads\guide.pdf", StringComparison.OrdinalIgnoreCase) || a.Key == "wifi:CafeFree" || a.Key == "fonts:bob"
        || a.ItemId == AppsItem.Folder && a.Label.StartsWith("7-Zip", StringComparison.Ordinal);

    [Fact]
    public void What_the_restore_left_out_is_red_with_its_fix_and_the_fix_makes_it_green()
    {
        _f.BackUp();
        var target = new FakeTargetSystem(MoveFixture.Me);
        var (run, tools) = _f.Restore(target, LeftOut);
        WindowsConnectsPrinters(target);
        Assert.Equal(0, run.Failed);
        var apps = new Installed(tools);
        var wifi = new WifiFake(tools);

        MissCheckResult Check()
        {
            using var reader = new FolderBackupReader(_f.Backup);
            var context = new RestoreContext(reader, target) { Pairs = UserPairing.Default(reader, MoveFixture.Accounts, target) };
            var before = target.Snapshot();
            var result = MissCheck.Run(context, wifi, apps);
            Assert.Empty(target.Snapshot().Diff(before));                                   // it only reads
            return result;
        }

        var first = Check();
        var red = first.Rows.Where(r => !r.Here).ToList();
        Assert.Equal(["Apps", "Files", "Fonts", "Wi-Fi"], red.Select(r => r.Group).Distinct().Order(StringComparer.Ordinal));
        Assert.Contains(red, r => r.Group == "Wi-Fi" && r.Label == "CafeFree" && r.Fix.Single().Key == "wifi:CafeFree" && r.Setting == "ms-settings:network-wifi");
        Assert.Contains(first.Rows, r => r.Group == "Wi-Fi" && r.Label == "Home WiFi" && r.Here);
        Assert.Contains(red, r => r.Group == "Apps" && r.Label.StartsWith("7-Zip", StringComparison.Ordinal) && r.Fix.Count == 1);
        Assert.Single(red, r => r.Group == "Apps");
        Assert.All(red.Where(r => r.Group == "Fonts"), r => Assert.Equal("fonts:bob", r.Fix.Single().Key));
        var files = red.Where(r => r.Group == "Files").ToList();
        Assert.Equal([@"C:\Users\dennis\Downloads\guide.pdf"], files.SelectMany(r => r.Fix).Where(a => (a.Bytes ?? 0) < 1L << 30).Select(a => a.Label));
        Assert.Single(files.SelectMany(r => r.Fix), a => a.Bytes >= 1L << 30);                    // the fake never takes a file over 1 GB
        Assert.Contains(first.Rows, r => r.Group == "Network drives" && r.Here);

        // Fix: a run of just the red lines' steps (the fake still never takes a file over 1 GB).
        using (var reader = new FolderBackupReader(_f.Backup))
        {
            var context = new RestoreContext(reader, target) { Pairs = UserPairing.Default(reader, MoveFixture.Accounts, target) };
            var fixes = red.SelectMany(r => r.Fix).Where(a => (a.Bytes ?? 0) < 1L << 30).DistinctBy(a => (a.ItemId, a.Key)).ToList();
            var fixRun = new RestoreRun(new RestoreRunOptions
            {
                Context = context, Items = tools.Items(), Selected = fixes, Paths = _f.Paths, WriterPrivilege = () => new GateFourTests.NoPrivilege(),
            }).Run();
            Assert.Equal(0, fixRun.Failed);
            WindowsConnectsPrinters(target);
        }
        var second = Check();
        var still = Assert.Single(second.Rows, r => !r.Here);
        Assert.Equal("Files", still.Group);
        Assert.True(Assert.Single(still.Fix).Bytes >= 1L << 30);                                // only the file the fake does not take
        Assert.Equal(first.Rows.Count, second.Rows.Count);
    }

    sealed class WifiFake(GateFourTests.Tools tools) : IWifiProfiles
    {
        public bool Exists(string name) => tools.Wifi.ContainsKey(name);
        public void Add(byte[] profileXml) => throw new InvalidOperationException("The check never adds a profile.");
        public void Delete(string name) => throw new InvalidOperationException("The check never deletes a profile.");
    }

    [Fact]
    public void Migration_html_shows_the_check_green_and_red_with_its_settings_links()
    {
        _f.BackUp();
        var target = new FakeTargetSystem(MoveFixture.Me);
        var (run, tools) = _f.Restore(target, LeftOut);
        WindowsConnectsPrinters(target);
        MissCheckResult miss;
        using (var reader = new FolderBackupReader(_f.Backup))
        {
            var context = new RestoreContext(reader, target) { Pairs = UserPairing.Default(reader, MoveFixture.Accounts, target) };
            miss = MissCheck.Run(context, new WifiFake(tools), new Installed(tools));
            using var journal = RestoreJournal.Open(_f.Paths.RunFolder(run.RunId));
            RestorePages.Write(_f.Paths.RunFolder(run.RunId), run.RunId, journal, reader, DateTimeOffset.UtcNow, miss);
        }
        var html = File.ReadAllText(Path.Combine(_f.Paths.RunFolder(run.RunId), MoveFiles.Migration));
        MovePageRules.AssertHolds(html);
        var text = MovePageRules.Extract(html, _f.Scrub);
        Assert.Contains($"{miss.Missing} thing(s) of the backup are not on this PC", text, StringComparison.Ordinal);
        Assert.Contains("[To do] Wi-Fi: CafeFree", text, StringComparison.Ordinal);
        Assert.Contains("[Done] Wi-Fi: Home WiFi", text, StringComparison.Ordinal);
        Assert.Contains("<a href=\"ms-settings:network-wifi\">", html, StringComparison.Ordinal);
    }
}
