using System.Text;
using System.Text.Json;
using PCPorter.Collectors.Sources;
using PCPorter.Forensics.BrowserHistory;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: the browsers item reads an old drive's Bookmarks (Chromium JSON), Firefox's extensions.json and each
/// Chrome extension's manifest.json and messages.json. Hostile ones end as a note or a JsonException for the
/// bookmarks of that profile, never as an exception the backup does not catch, and the other profiles still back up.
/// </summary>
public sealed class BrowsersHostileTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-hostile-browsers");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    static readonly BrowserProfile Profile = new("bob", "Chrome", BrowserFamily.Chromium, "Default", @"C:\x");

    static string Nested(int depth) =>
        "{\"roots\":{\"bookmark_bar\":" + string.Concat(Enumerable.Repeat("{\"type\":\"folder\",\"name\":\"f\",\"children\":[", depth)) + "{\"type\":\"url\",\"url\":\"https://x.example/\"}"
        + string.Concat(Enumerable.Repeat("]}", depth)) + "}}";

    [Fact]
    public void Chromium_bookmarks_only_throw_JsonException_and_stay_bounded()
    {
        const string Good = """{"roots":{"bookmark_bar":{"type":"folder","name":"Bar","children":[{"type":"url","name":"A","url":"https://a.example/","date_added":"13340000000000000"}]},"other":{"children":[]}}}""";
        Assert.Single(ChromiumBookmarks.Parse(Profile, Encoding.UTF8.GetBytes(Good)));
        string[] shapes =
        [
            "{\"roots\":[]}", "{\"roots\":null}", "[]", "null", "{\"roots\":{\"bookmark_bar\":{\"children\":{}}}}",
            "{\"roots\":{\"bookmark_bar\":{\"children\":[null, 5, \"x\", [], {\"type\":5}, {\"type\":\"url\",\"url\":5}, {\"type\":\"url\",\"url\":\"\"}]}}}",
            "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"url\":\"https://a/\",\"date_added\":\"99999999999999999999999\"}]}}}",
            "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"url\":\"https://a/\",\"date_added\":\"-5\"}]}}}",
            "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"url\":\"https://a/\",\"date_added\":\"9223372036854775807\"}]}}}",
            "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"folder\",\"name\":null,\"children\":[{\"type\":\"url\",\"url\":\"https://a/\"}]}]}}}",
            Nested(150), Nested(10_000), new string('[', 100_000),
        ];
        var cases = shapes.Select(Encoding.UTF8.GetBytes).Concat(Bounded.Truncations(Good).Select(Encoding.UTF8.GetBytes)).Concat(Bounded.Garbage(seed: 9));
        Bounded.Each(cases, b => ChromiumBookmarks.Parse(Profile, b), 4 * Bounded.MB, typeof(JsonException));

        var wide = "{\"roots\":{\"bookmark_bar\":{\"children\":[" + string.Join(",", Enumerable.Repeat("{\"type\":\"url\",\"name\":\"n\",\"url\":\"https://x.example/\"}", 100_000)) + "]}}}";
        var (thrown, _) = Bounded.Measure(() => Assert.Equal(100_000, ChromiumBookmarks.Parse(Profile, Encoding.UTF8.GetBytes(wide)).Count), 40L * wide.Length);
        Assert.Null(thrown);
    }

    public static TheoryData<string, string> HostileFiles => new()
    {
        { OldPcDrive.ChromeProfile + @"\Bookmarks", "{\"roots\":{\"bookmark_bar\":" },
        { OldPcDrive.ChromeProfile + @"\Bookmarks", new string('{', 5000) },
        { OldPcDrive.ChromeProfile + @"\Bookmarks", "{\"roots\":{\"bookmark_bar\":{\"children\":[null,{\"type\":\"url\",\"url\":7}]}}}" },
        { OldPcDrive.EdgeProfile + @"\Bookmarks", "\0\0\0garbage" },
        { OldPcDrive.FirefoxProfile + @"\extensions.json", "{\"addons\": {}}" },
        { OldPcDrive.FirefoxProfile + @"\extensions.json", "{\"addons\": [null, 5, [], {\"id\": 5}, {\"id\": \"a\", \"type\": \"extension\", \"location\": \"app-profile\", \"sourceURI\": \"https://[bad\", \"defaultLocale\": []}]}" },
        { OldPcDrive.FirefoxProfile + @"\extensions.json", "{\"addons\": [{\"id\": \"" + new string('i', 100_000) + "\", \"type\": \"extension\", \"location\": \"app-profile\", \"sourceURI\": \"https://addons.mozilla.org/x\"}]}" },
        { OldPcDrive.FirefoxProfile + @"\extensions.json", new string('[', 100) },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": 5, \"version\": [], \"update_url\": {}}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": \"__MSG_appName__\", \"default_locale\": \"..\\\\..\\\\..\\\\..\\\\..\\\\..\"}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": \"__MSG_appName__\", \"default_locale\": \"C:\"}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": \"__MSG_appName__\", \"default_locale\": \"e\\u0000n\"}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": \"__MSG_appName__\", \"default_locale\": \"" + new string('e', 5000) + "\"}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\manifest.json", "{\"name\": \"__MSG___\", \"default_locale\": \"en\"}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\_locales\en\messages.json", "{\"appName\": {\"message\": 5}, \"x\": null}" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\_locales\en\messages.json", "[{\"appName\": 1}]" },
        { OldPcDrive.ChromeProfile + $@"\Extensions\{OldPcDrive.StoreExtension}\0.10_0\_locales\en\messages.json", "{\"appName\":" },
    };

    [Fact]
    public void A_hostile_browser_file_is_a_note_and_the_other_profiles_still_back_up()
    {
        // One fake old drive for every case (making one takes seconds): each file is set, backed up, then put back.
        using var drive = OldPcDrive.Create();
        drive.AddBrowserExtras();
        var rules = RuleSet.Default();
        using var source = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        int run = 0;
        foreach (var row in HostileFiles)
        {
            var (oldPcPath, content) = ((string)row[0], (string)row[1]);
            var file = drive.At(oldPcPath);
            var original = File.ReadAllBytes(file);
            File.WriteAllText(file, content);
            BrowsersPayload payload = null!;
            var folder = Path.Combine(BackupFolder, (run++).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Bounded.Allows(() =>
            {
                var context = new BackupContext(source.OldPc, source, folder, rules, new ExcludeRules(rules), TimeProvider.System) { WorkFolder = Path.Combine(_dir.FullName, "work") };
                Directory.CreateDirectory(folder);
                using var store = BackupStore.Open(BackupLayout.Db(folder));
                var item = new BrowsersItem();
                using (source.Confine())
                {
                    var found = item.Inventory(context, CancellationToken.None);
                    item.Backup(context, store, found, CancellationToken.None);
                }
                payload = ItemJson.Read<BrowsersPayload>(store.Payload(BrowsersItem.ItemId, BrowsersItem.PayloadKey)!);
            }, 64 * Bounded.MB);
            Assert.True(payload.Profiles.Count >= 3, $"{oldPcPath}: only {payload.Profiles.Count} profiles");
            File.WriteAllBytes(file, original);
        }
    }
}
