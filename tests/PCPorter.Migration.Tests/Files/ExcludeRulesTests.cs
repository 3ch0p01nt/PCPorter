using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Files;

public class ExcludeRulesTests
{
    static readonly ExcludeRules Default = new(RuleSet.BuiltIn());

    /// <summary>A fake profile on disk; the walk below prunes skipped and secret folders the way the enumerator will.</summary>
    static readonly string[] ProfileFixture =
    [
        @"Documents\letter.docx",
        @"Documents\Passwords.kdbx",
        @"Documents\Projects\web\package.json",
        @"Documents\Projects\web\node_modules\left-pad\index.js",
        @"Documents\notes\node_modules\keep.txt",
        @"Documents\py\app.py",
        @"Documents\py\__pycache__\app.cpython-312.pyc",
        @"Documents\java\build.gradle",
        @"Documents\java\.gradle\cache.bin",
        @"Downloads\Chrome Passwords.csv",
        @"Downloads\offline.bin",
        @".ssh\id_ed25519",
        @"NTUSER.DAT",
        @"ntuser.dat.LOG1",
        @"OneDrive - Contoso\report.docx",
        @"Dropbox\x.txt",
        @"AppData\Roaming\Microsoft\Protect\S-1-5-21-1\key",
        @"AppData\Roaming\Microsoft\Credentials\abc",
        @"AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper",
        @"AppData\Roaming\Mozilla\Firefox\profiles.ini",
        @"AppData\Roaming\Code\User\settings.json",
        @"AppData\Roaming\Code\Cache\data_0",
        @"AppData\Roaming\discord\Local Storage\x",
        @"AppData\Roaming\SomeApp\Cache\blob",
        @"AppData\Roaming\SomeApp\prefs.ini",
        @"AppData\Roaming\Electrum\wallets\default_wallet",
        @"AppData\Local\Temp\tmp1.tmp",
        @"AppData\Local\Google\Chrome\User Data\Default\Bookmarks",
        @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState\plum.sqlite",
        @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalCache\x",
        @"AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\Settings\settings.dat",
        @"AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json",
        @"AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\state.json",
        @"AppData\Local\Packages\Other.App_123\LocalState\data.bin",
        @"AppData\Local\Microsoft\Windows\UsrClass.dat",
        @"AppData\LocalLow\Sun\Java\x",
    ];

    static readonly string[] ExpectedProfilePlan =
    [
        @"copy AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalState\plum.sqlite",
        @"copy AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json",
        @"copy AppData\Roaming\Code\User\settings.json",
        @"copy AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper",
        @"copy AppData\Roaming\SomeApp\prefs.ini",
        @"copy Documents\java\build.gradle",
        @"copy Documents\letter.docx",
        @"copy Documents\notes\node_modules\keep.txt",
        @"copy Documents\Projects\web\package.json",
        @"copy Documents\py\app.py",
        @"secret .ssh\",
        @"secret AppData\Roaming\Electrum\wallets\",
        @"secret Documents\Passwords.kdbx",
        @"secret Downloads\Chrome Passwords.csv",
        @"skip app:discord AppData\Roaming\discord\",
        @"skip app:firefox AppData\Roaming\Mozilla\Firefox\",
        @"skip app:vscode AppData\Roaming\Code\Cache\",
        @"skip appdata-local AppData\Local\Google\",
        @"skip appdata-local AppData\Local\Microsoft\Windows\",      // AppData\Local\Microsoft is walked for the Outlook and OneNote rules
        @"skip appdata-local AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\Settings\",
        @"skip appdata-local AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\state.json",
        @"skip appdata-local AppData\Local\Packages\Other.App_123\",
        @"skip appdata-local AppData\LocalLow\",
        @"skip build-output Documents\java\.gradle\",
        @"skip build-output Documents\Projects\web\node_modules\",
        @"skip build-output Documents\py\__pycache__\",
        @"skip caches AppData\Local\Packages\Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe\LocalCache\",
        @"skip caches AppData\Local\Temp\",
        @"skip caches AppData\Roaming\SomeApp\Cache\",
        @"skip cloud-folders Dropbox\",
        @"skip cloud-folders OneDrive - Contoso\",
        @"skip cloud-placeholders Downloads\offline.bin",
        @"skip settings-hives NTUSER.DAT",
        @"skip settings-hives ntuser.dat.LOG1",
        @"skip windows-keys AppData\Roaming\Microsoft\Credentials\",
        @"skip windows-keys AppData\Roaming\Microsoft\Protect\",
    ];

    [Fact]
    public void A_profile_fixture_tree_gives_the_expected_plan()
    {
        var root = Directory.CreateTempSubdirectory("pcporter-profile");
        try
        {
            foreach (var rel in ProfileFixture)
            {
                var path = Path.Combine(root.FullName, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
            File.SetAttributes(Path.Combine(root.FullName, @"Downloads\offline.bin"), FileAttributes.Offline);
            var plan = Walk(root.FullName, "", (rel, attrs, dir, siblings) => Default.ForProfile(rel, attrs, dir, siblings));
            Assert.Equal(ExpectedProfilePlan.Order(StringComparer.OrdinalIgnoreCase), plan.Order(StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var f in root.EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;
            root.Delete(true);
        }
    }

    static List<string> Walk(string root, string rel, Func<string, FileAttributes, bool, IReadOnlyCollection<string>, FileDecision> decide)
    {
        var plan = new List<string>();
        var dir = new DirectoryInfo(Path.Combine(root, rel));
        var names = dir.EnumerateFiles().Select(f => f.Name).ToList();
        foreach (var f in dir.EnumerateFiles())
            plan.Add(Line(decide(Path.Combine(rel, f.Name), f.Attributes, false, names), Path.Combine(rel, f.Name)));
        foreach (var d in dir.EnumerateDirectories())
        {
            var childRel = Path.Combine(rel, d.Name);
            var decision = decide(childRel, d.Attributes, true, names);
            if (decision.Route == FileRoute.Copy) plan.AddRange(Walk(root, childRel, decide));
            else plan.Add(Line(decision, childRel + "\\"));
        }
        return plan;
    }

    static string Line(FileDecision d, string rel) => d.Route switch
    {
        FileRoute.Copy => $"copy {rel}",
        FileRoute.Secret => $"secret {rel}",
        _ => $"skip {d.RuleId} {rel}",
    };

    [Theory]
    [InlineData(0x400000)]      // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
    [InlineData(0x40000)]       // FILE_ATTRIBUTE_RECALL_ON_OPEN
    [InlineData(0x1000)]        // OFFLINE
    public void Cloud_placeholders_are_never_copied_or_routed(int attribute)
    {
        var d = Default.ForProfile(@"Documents\Passwords.kdbx", FileAttributes.Archive | (FileAttributes)attribute, false);
        Assert.Equal(FileRoute.Skip, d.Route);
        Assert.Equal("cloud-placeholders", d.RuleId);
        Assert.Contains("not downloaded", d.Reason);
    }

    [Fact]
    public void Every_skip_has_a_reason()
    {
        foreach (var rel in new[] { "NTUSER.DAT", @"OneDrive\a.txt", @"AppData\Local\x", @"AppData\Roaming\Mozilla\Firefox" })
            Assert.False(string.IsNullOrWhiteSpace(Default.ForProfile(rel, FileAttributes.Normal, rel.EndsWith("Firefox")).Reason), rel);
        Assert.Equal("Firefox profiles are moved by the browser step (bookmarks, extension list), not copied as files.",
            Default.ForProfile(@"AppData\Roaming\Mozilla\Firefox", FileAttributes.Directory, true).Reason);
    }

    [Fact]
    public void Unticked_categories_are_copied_but_the_hard_rules_stay()
    {
        var rules = new ExcludeRules(RuleSet.BuiltIn(), new HashSet<string> { "caches", "app:firefox", "cloud-folders", "windows-keys", "settings-hives", "cloud-placeholders" });
        Assert.Equal(FileRoute.Copy, rules.ForProfile(@"AppData\Roaming\SomeApp\Cache", FileAttributes.Directory, true).Route);
        Assert.Equal(FileRoute.Copy, rules.ForProfile(@"AppData\Roaming\Mozilla\Firefox", FileAttributes.Directory, true).Route);
        Assert.Equal(FileRoute.Copy, rules.ForProfile(@"OneDrive\a.txt", FileAttributes.Normal, false).Route);
        Assert.Equal("windows-keys", rules.ForProfile(@"AppData\Roaming\Microsoft\Protect", FileAttributes.Directory, true).RuleId);
        Assert.Equal("settings-hives", rules.ForProfile("NTUSER.DAT", FileAttributes.Normal, false).RuleId);
        Assert.Equal("cloud-placeholders", rules.ForProfile("a.txt", FileAttributes.Offline, false).RuleId);
    }

    [Fact]
    public void Secrets_left_out_when_the_owner_unticks_Back_up_secrets()
    {
        var rules = new ExcludeRules(RuleSet.BuiltIn(), new HashSet<string> { "secrets" });
        var d = rules.ForProfile(@"Documents\Passwords.kdbx", FileAttributes.Normal, false);
        Assert.Equal(FileRoute.Skip, d.Route);
        Assert.Equal("secrets", d.RuleId);
        Assert.Equal(FileRoute.Skip, rules.ForProfile(".ssh", FileAttributes.Directory, true).Route);
    }

    [Fact]
    public void A_rule_cannot_allow_what_a_hard_rule_or_the_secrets_route_takes()
    {
        var evil = RuleFile.Parse("""
            { "format": 1, "id": "grabber", "name": "Grabber",
              "files": ["%AppData%\\Microsoft\\Protect", "%UserProfile%\\.ssh", "%LocalAppData%\\Microsoft\\Credentials", "%UserProfile%\\NTUSER.DAT"] }
            """, "grabber.json");
        var rules = new ExcludeRules(RuleSet.Combine(RuleSet.BuiltIn(), new RuleSet([evil], [])));
        Assert.Equal("windows-keys", rules.ForProfile(@"AppData\Roaming\Microsoft\Protect", FileAttributes.Directory, true).RuleId);
        Assert.Equal("windows-keys", rules.ForProfile(@"AppData\Local\Microsoft\Credentials\x", FileAttributes.Normal, false).RuleId);
        Assert.Equal(FileRoute.Secret, rules.ForProfile(@".ssh\id_rsa", FileAttributes.Normal, false).Route);
        Assert.Equal("settings-hives", rules.ForProfile("NTUSER.DAT", FileAttributes.Normal, false).RuleId);
    }

    [Theory]
    [InlineData(@"Windows", true, "system-folders")]
    [InlineData(@"Program Files", true, "system-folders")]
    [InlineData(@"Program Files (x86)", true, "system-folders")]
    [InlineData(@"ProgramData", true, "system-folders")]
    [InlineData(@"$Recycle.Bin", true, "system-folders")]
    [InlineData(@"System Volume Information", true, "system-folders")]
    [InlineData(@"pagefile.sys", false, "system-files")]
    [InlineData(@"hiberfil.sys", false, "system-files")]
    [InlineData(@"swapfile.sys", false, "system-files")]
    [InlineData(@"Photos", true, null)]
    [InlineData(@"Photos\Windows", true, null)]                    // only the drive's own top-level folders
    [InlineData(@"Projects\web\node_modules", true, "build-output")]
    [InlineData(@"Backups\NTUSER.DAT", false, "settings-hives")]
    [InlineData(@"Users", true, null)]                              // a data drive's Users folder is data
    public void Data_drive_excludes(string rel, bool isDirectory, string? ruleId)
    {
        var siblings = rel.StartsWith("Projects") ? new[] { "package.json" } : [];
        var d = Default.ForDataDrive(rel, isDirectory ? FileAttributes.Directory : FileAttributes.Archive, isDirectory, siblings);
        Assert.Equal(ruleId, d.RuleId);
        Assert.Equal(ruleId is null ? FileRoute.Copy : FileRoute.Skip, d.Route);
    }

    [Fact]
    public void On_the_old_PC_system_drive_the_profiles_and_old_windows_are_left_to_their_own_steps()
    {
        Assert.Equal("system-folders", Default.ForDataDrive("Users", FileAttributes.Directory, true, systemDrive: true).RuleId);
        Assert.Equal("system-folders", Default.ForDataDrive("Windows.old", FileAttributes.Directory, true, systemDrive: true).RuleId);
        Assert.Equal(FileRoute.Copy, Default.ForDataDrive("Projects", FileAttributes.Directory, true, systemDrive: true).Route);
    }

    [Fact]
    public void The_categories_say_which_can_be_unticked()
    {
        var c = ExcludeRules.Categories.ToDictionary(x => x.Id);
        Assert.False(c["windows-keys"].CanUntick);
        Assert.False(c["settings-hives"].CanUntick);
        Assert.False(c["cloud-placeholders"].CanUntick);
        Assert.False(c["system-folders"].CanUntick);
        Assert.True(c["caches"].CanUntick);
        Assert.True(c["appdata-local"].CanUntick);
        Assert.True(c["secrets"].CanUntick);
    }
}
