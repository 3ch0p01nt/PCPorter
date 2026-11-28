using System.Text.Json;
using System.Text.RegularExpressions;
using PCPorter.Collectors.Apps;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.3: apps.json, reliable vs "probably" winget ids, the import file, skips, antivirus, user-only packages.</summary>
public sealed class AppsItemTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-apps-item");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    static InstalledApp App(string name, AppKind kind = AppKind.Win32, string? winget = null, string? method = null, string? source = "winget",
        string scope = "Machine") =>
        InstalledApp.Create(name, "1.0", "Maker", "x64", scope, kind, "reg:" + name) with
        {
            WingetId = winget, WingetSource = winget is null ? null : source, MatchMethod = method ?? (winget is null ? "None" : "NameMatch"),
            UrlInfoAbout = "https://maker.example/" + name.Replace(' ', '-'),
        };

    static readonly InstalledApp[] Sample =
    [
        App("7-Zip", winget: "7zip.7zip", method: "ProductCode"),
        App("Family Photos", winget: "SmallShop.FamilyPhotos", method: "InstalledByWinget"),
        App("jq", winget: "jqlang.jq"),                                                            // name match: probably
        App("Spotify", winget: "Spotify.Spotify", method: "InstalledByWinget", scope: "User:bob"),
        App("WhatsApp", AppKind.Store, winget: "9NKSQGP7F2NH", method: "InstalledByWinget", source: "msstore") with { PackageFamilyName = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm" },
        App("Microsoft Visual C++ 2015-2022 Redistributable (x64)", AppKind.Runtime),
        App("Realtek Audio Driver", AppKind.Driver),
        App("Dell SupportAssist"),
        App("Norton 360"),
        App("Portal 2", AppKind.Game),
        App("Old Thing"),
        App("Hidden Part") with { Hidden = true },
    ];

    [Fact]
    public void Each_app_gets_its_way_back_with_reliable_and_probable_matches_apart()
    {
        var plan = AppsItem.Plan(Sample).ToDictionary(a => a.Name);
        Assert.Equal((AppPlan.Winget, true, true), (plan["7-Zip"].Plan, plan["7-Zip"].Winget!.Reliable, plan["7-Zip"].Selected));
        Assert.True(plan["Family Photos"].Winget!.Reliable);
        Assert.Equal((AppPlan.Winget, false), (plan["jq"].Plan, plan["jq"].Winget!.Reliable));
        Assert.Contains("probably", plan["jq"].Reason);
        Assert.True(plan["Spotify"].UserOnly);
        Assert.Equal((true, true), (plan["Family Photos"].Selected, plan["Spotify"].Selected));
        Assert.True(plan["WhatsApp"].Selected);
        Assert.False(plan["7-Zip"].UserOnly);
        Assert.Equal(AppPlan.Store, plan["WhatsApp"].Plan);
        foreach (var skipped in new[] { "Microsoft Visual C++ 2015-2022 Redistributable (x64)", "Realtek Audio Driver", "Dell SupportAssist", "Hidden Part" })
            Assert.Equal((AppPlan.Skip, false), (plan[skipped].Plan, plan[skipped].Selected));
        Assert.Equal(AppPlan.Checklist, plan["Norton 360"].Plan);              // antivirus: never installed automatically
        Assert.Contains("seat", plan["Norton 360"].Reason);
        Assert.StartsWith("https://", plan["Norton 360"].Link);
        Assert.Equal(AppPlan.Launcher, plan["Portal 2"].Plan);
        Assert.Equal((AppPlan.Vendor, "https://maker.example/Old-Thing"), (plan["Old Thing"].Plan, plan["Old Thing"].Link));
    }

    [Fact]
    public void A_probable_match_is_shown_and_marked_but_unticked_until_the_owner_opts_in()
    {
        var jq = AppsItem.Plan(Sample).Single(a => a.Name == "jq");
        Assert.Equal((AppPlan.Winget, false, false), (jq.Plan, jq.Winget!.Reliable, jq.Selected));
        Assert.Contains("tick it", jq.Reason);
        var store = AppsItem.Plan([App("Paint Pro", AppKind.Store, winget: "9ABCDEF", source: "msstore")]).Single();
        Assert.Equal((AppPlan.Store, false), (store.Plan, store.Selected));
    }

    [Fact]
    public void The_import_file_is_in_winget_export_format_with_reliable_matches_only()
    {
        var json = AppsItem.ImportFile(AppsItem.Plan(Sample), new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("https://aka.ms/winget-packages.schema.2.0.json", root.GetProperty("$schema").GetString());
        Assert.Equal("2026-11-28T12:00:00.000Z", root.GetProperty("CreationDate").GetString());
        var sources = root.GetProperty("Sources").EnumerateArray().ToDictionary(
            s => s.GetProperty("SourceDetails").GetProperty("Name").GetString()!,
            s => s.GetProperty("Packages").EnumerateArray().Select(p => p.GetProperty("PackageIdentifier").GetString()).ToList());
        Assert.Equal(["7zip.7zip", "SmallShop.FamilyPhotos", "Spotify.Spotify"], sources["winget"]);          // jq (name match) left out
        Assert.Equal(["9NKSQGP7F2NH"], sources["msstore"]);
        // What winget's own import reads: the same parser the inventory uses for winget export files.
        Assert.Equal(4, WingetMatcher.ParseExport(json).Count);
    }

    [Fact]
    public void The_fixture_backup_writes_apps_json_and_the_import_file()
    {
        using var drive = OldPcDrive.Create();
        var before = drive.Fingerprint();
        var backup = Path.Combine(_dir.FullName, "backup");
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, [new AppsItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick });
        Assert.True(result.Items.Single().Ok, result.Items.Single().Error);
        Assert.Equal(before, drive.Fingerprint());

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(backup));
        var payload = store.Payload(AppsItem.Folder, AppsItem.AppsKey)!;
        Assert.Equal(payload, File.ReadAllText(Path.Combine(backup, AppsItem.Folder, AppsItem.AppsFileName)));
        var apps = ItemJson.Read<AppsPayload>(payload).Apps;
        Assert.True(apps.Single(a => a.Name.StartsWith("7-Zip", StringComparison.Ordinal)).Winget!.Reliable);
        Assert.False(apps.Single(a => a.Name == "jq").Winget!.Reliable);
        Golden.Check("apps-payload.json", Scrub(payload, drive.Root));
        Golden.Check("winget-import.json", Scrub(File.ReadAllText(Path.Combine(backup, AppsItem.Folder, AppsItem.ImportFileName)), drive.Root));
    }

    static string Scrub(string text, string driveRoot) =>
        Regex.Replace(text.Replace(JsonEncodedText.Encode(driveRoot.TrimEnd('\\')).ToString(), "<drive>"), @"""CreationDate"": ""[^""]+""", @"""CreationDate"": ""<time>""");
}
