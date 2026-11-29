using System.Text.Json;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.7: bookmarks HTML per profile, extensions with store links, the guided password export pickup; browser stores never read.</summary>
public sealed class BrowsersItemTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-browsers");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    /// <summary>Runs the item's Inventory and Backup on the fake old drive, recording every file read.</summary>
    (BrowsersPayload Payload, string Json, List<string> Reads) Run(OldPcDrive drive)
    {
        var reads = new List<string>();
        using var source = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var rules = RuleSet.Default();
        var context = new BackupContext(source.OldPc, source, BackupFolder, rules, new ExcludeRules(rules), TimeProvider.System) { WorkFolder = Path.Combine(_dir.FullName, "work") };
        Directory.CreateDirectory(BackupFolder);
        using var store = BackupStore.Open(BackupLayout.Db(BackupFolder));
        var item = new BrowsersItem();
        using (source.Confine())
        using (SourceFiles.Observe((kind, path) => { if (kind == "read") lock (reads) reads.Add(path); }))
        {
            var found = item.Inventory(context, CancellationToken.None);
            item.Backup(context, store, found, CancellationToken.None);
        }
        var json = store.Payload(BrowsersItem.ItemId, BrowsersItem.PayloadKey)!;
        return (ItemJson.Read<BrowsersPayload>(json), json, reads);
    }

    [Fact]
    public void Each_profile_gets_a_bookmarks_file_and_its_extensions_without_touching_password_stores()
    {
        using var drive = OldPcDrive.Create();
        drive.AddBrowserExtras();
        var before = drive.Fingerprint();
        var (p, json, reads) = Run(drive);
        Assert.Equal(before, drive.Fingerprint());

        // Never decrypted, never even opened: Login Data, Cookies, key4.db, logins.json.
        Assert.Contains(reads, r => r.EndsWith(@"Default\Bookmarks", StringComparison.OrdinalIgnoreCase));     // the reads are seen
        foreach (var bait in OldPcDrive.BaitFiles)
            Assert.DoesNotContain(reads, r => r.EndsWith(bait[3..], StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(OldPcDrive.Canary, json, StringComparison.Ordinal);

        Assert.Equal(["Firefox", "Google Chrome", "Microsoft Edge"], p.Profiles.Select(x => x.Browser));
        var chrome = p.Profiles[1];
        Assert.Equal(("Bob", 2, "chrome://settings/importData"), (chrome.Profile, chrome.Bookmarks, chrome.ImportPage));
        var html = File.ReadAllText(Path.Combine(BackupFolder, chrome.BookmarksFile!));
        Assert.StartsWith("<!DOCTYPE NETSCAPE-Bookmark-file-1>", html, StringComparison.Ordinal);
        Assert.Contains("<DT><H3 PERSONAL_TOOLBAR_FOLDER=\"true\">Bookmarks bar</H3>", html, StringComparison.Ordinal);
        Assert.Contains("<DT><H3>Travel</H3>", html, StringComparison.Ordinal);
        Assert.Contains("<A HREF=\"https://flights.example/\"", html, StringComparison.Ordinal);

        var slides = chrome.Extensions.Single(e => e.Id == OldPcDrive.StoreExtension);
        Assert.Equal(("Slides", "0.10", true, $"https://chromewebstore.google.com/detail/{OldPcDrive.StoreExtension}"), (slides.Name, slides.Version, slides.FromStore, slides.StoreLink));
        var helper = chrome.Extensions.Single(e => e.Id == OldPcDrive.HandInstalledExtension);
        Assert.Equal((false, null), (helper.FromStore, helper.StoreLink));
        Assert.StartsWith("Not from a store", helper.Flag);

        var firefox = p.Profiles[0];
        Assert.Equal(1, firefox.Bookmarks);
        Assert.Contains("https://shop.example/teapot", File.ReadAllText(Path.Combine(BackupFolder, firefox.BookmarksFile!)), StringComparison.Ordinal);
        Assert.Equal(["uBlock Origin", "Shop Helper"], firefox.Extensions.Select(e => e.Name));     // built-in add-ons and themes left out
        Assert.Equal("https://addons.mozilla.org/firefox/addon/uBlock0%40raymondhill.net/", firefox.Extensions[0].StoreLink);
        Assert.NotNull(firefox.Extensions[1].Flag);

        var edge = File.ReadAllText(Path.Combine(BackupFolder, p.Profiles[2].BookmarksFile!));
        Assert.Contains("HREF=\"https://bank.example/?a=1&amp;b=2\"", edge, StringComparison.Ordinal);
        Assert.Contains(">Bank &amp; &lt;Co&gt;</A>", edge, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", edge, StringComparison.Ordinal);
        Assert.Contains(p.Notes, n => n.StartsWith("1 bookmark(s) of Microsoft Edge", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(_dir.FullName, "work")) && Directory.EnumerateFileSystemEntries(Path.Combine(_dir.FullName, "work")).Any());

        Golden.Check("browsers-payload.json", json.Replace(JsonEncodedText.Encode(drive.Root.TrimEnd('\\')).ToString(), "<drive>"));
        Golden.Check("bookmarks-chrome.html", html);
    }

    [Fact]
    public void The_owners_password_export_is_moved_into_secrets_and_deleted_from_downloads()
    {
        var downloads = Directory.CreateDirectory(Path.Combine(_dir.FullName, "Downloads")).FullName;
        var since = DateTimeOffset.UtcNow.AddMinutes(-5);
        var export = Path.Combine(downloads, "Chrome Passwords.csv");
        File.WriteAllText(export, "name,url,username,password,note\r\nbank,https://bank.example/,bob," + OldPcDrive.Canary + ",\r\n");
        var bytes = File.ReadAllBytes(export);
        var old = Path.Combine(downloads, "Edge Passwords.csv");
        File.WriteAllText(old, "name,url,username,password\r\n");
        File.SetLastWriteTimeUtc(old, since.UtcDateTime.AddDays(-30));                   // an export from before this guided step
        File.WriteAllText(Path.Combine(downloads, "budget.csv"), "url,username,password\r\n");     // not named like an export
        File.WriteAllText(Path.Combine(downloads, "my passwords.csv"), "site,notes\r\n");          // named like one, but not a password list

        var notes = new List<string>();
        var picked = BrowsersItem.PickUpPasswordExports(downloads, BackupFolder, "bob", since, notes);

        var moved = picked.Single();
        Assert.Equal(("bob", "Chrome or Edge", Path.Combine("secrets", "browsers", "bob", "Chrome Passwords.csv")), (moved.User, moved.Source, moved.StoredAt));
        Assert.False(File.Exists(export));                                                // deleted for good
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(BackupFolder, moved.StoredAt)));
        Assert.True(File.Exists(old) && File.Exists(Path.Combine(downloads, "budget.csv")) && File.Exists(Path.Combine(downloads, "my passwords.csv")));
        Assert.Empty(notes);
        Assert.Equal(SecretKind.PasswordExport, SecretPaths.Classify(moved.StoredAt)!.Kind);

        // The item's payload lists it (the guided step runs before the item's Backup).
        using var drive = OldPcDrive.Create();
        var (p, json, _) = Run(drive);
        Assert.Equal(moved with { StoredAt = moved.StoredAt }, p.PasswordExports.Single());
        Assert.DoesNotContain(OldPcDrive.Canary, json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("name,url,username,password,note", "Chrome or Edge")]
    [InlineData("\"url\",\"username\",\"password\",\"httpRealm\",\"formActionOrigin\",\"guid\"", "Firefox")]
    [InlineData("folder,favorite,type,name,notes,fields,reprompt,login_uri,login_username,login_password,login_totp", "Bitwarden")]
    [InlineData("name,url,username", null)]
    [InlineData("", null)]
    public void A_password_export_is_recognised_by_its_header(string header, string? source) => Assert.Equal(source, BrowsersItem.SourceOf(header));
}
