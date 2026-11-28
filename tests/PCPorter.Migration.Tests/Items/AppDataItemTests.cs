using PCPorter.Core.Case;
using PCPorter.Core.IO;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Rules;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.5b: every rule of the 7.3 first set and the game save rules against the fixture drive.</summary>
public sealed class AppDataItemTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-appdata");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    static readonly RuleSet Rules = RuleSet.Combine(RuleSet.BuiltIn(),
        GameRules.From([.. LudusaviManifest.Bundled(), .. LudusaviManifest.Parse(OldPcDrive.FixtureGames)]));

    public AppDataItemTests() => _drive.AddAppData();

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    [Theory]
    [InlineData("<winAppData>/StardewValley/Saves", @"%AppData%\StardewValley\Saves")]
    [InlineData("<winLocalAppData>/Colossal Order/Saves/", @"%LocalAppData%\Colossal Order\Saves")]
    [InlineData("<winLocalAppDataLow>/Innersloth/Among Us", @"%LocalLow%\Innersloth\Among Us")]
    [InlineData("<home>/AppData/LocalLow/Team Cherry/*.dat", @"%LocalLow%\Team Cherry\*.dat")]
    [InlineData("<home>/AppData/Local/Game", @"%LocalAppData%\Game")]
    [InlineData("<home>/AppData/Roaming/Game", @"%AppData%\Game")]
    [InlineData("<winDocuments>/My Games/Terraria", @"%UserProfile%\Documents\My Games\Terraria")]
    [InlineData("<winAppData>/Game/<storeUserId>/save.dat", @"%AppData%\Game\*\save.dat")]
    [InlineData("<base>/Saves", null)]
    [InlineData("<root>/x", null)]
    [InlineData("<winProgramData>/Game", null)]
    [InlineData("<winPublic>/Game", null)]
    [InlineData("<winAppData>/Game/<game>/x", null)]
    [InlineData("<winAppData>/Game/save?.dat", null)]
    [InlineData("<homeX>/Game", null)]
    public void Manifest_paths_become_profile_rule_paths(string manifest, string? rule) => Assert.Equal(rule, GameRules.RulePath(manifest));

    [Fact]
    public void Games_become_checked_rules_with_unique_ids_and_only_HKCU_registry()
    {
        var set = GameRules.From(LudusaviManifest.Parse("""
            "Game: One":
              files:
                <winAppData>/One:
              registry:
                HKEY_CURRENT_USER/Software/One:
                HKEY_LOCAL_MACHINE/SOFTWARE/One:
            "Game  One!":
              files:
                <winAppData>/One2:
            Install Only:
              files:
                <base>/saves:
            Bad Key:
              registry:
                HKEY_CURRENT_USER/Software/Microsoft/Windows/CurrentVersion/Run:
            Old Name:
              alias: Game One
            """));
        Assert.Equal(["game-game-one", "game-game-one-2"], set.Rules.Select(r => r.Id));
        Assert.Equal([@"HKCU\Software\One"], set.Rules[0].Registry);
        Assert.Contains(set.Problems, p => p.Contains("Bad Key") && p.Contains("not allowed"));
        Assert.Empty(GameRules.Bundled().Problems);
        Assert.Empty(RuleSet.Default().Problems);
    }

    AppDataPayload Payload(BackupStore store, string ruleId) =>
        ItemJson.Read<AppDataPayload>(store.Payload(AppDataItem.ItemId, ruleId) ?? throw new Xunit.Sdk.XunitException($"No payload for {ruleId}."));

    static IEnumerable<string> Files(AppDataPayload p) => p.Users.Single().Files.Select(f => f.ProfilePath);
    static string? SkipReason(AppDataPayload p, string path) => p.Users.Single().Skipped.SingleOrDefault(s => s.ProfilePath == path)?.Reason;

    BackupStore BackUp(bool quarantine = true)
    {
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = BackupFolder, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = _drive.Root,
                Location = CaseLocation.Check(BackupFolder, scannedRoot: _drive.Root), Power = new PowerStatus(false, null, null),
            }, [new AppDataItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick, Quarantine = quarantine }, rules: Rules);
        Assert.True(result.Items.Single().Ok, result.Items.Single().Error);
        return BackupStore.OpenReadOnly(BackupLayout.Db(BackupFolder));
    }

    bool InBackup(string area, string profilePath) => File.Exists(LongPath.Prefix(Path.Combine(BackupFolder, area, "users", "bob", profilePath)));

    [Fact]
    public void Each_rule_records_its_files_and_leaves_out_what_it_must()
    {
        var before = _drive.Fingerprint();
        using var store = BackUp();
        Assert.Equal(before, _drive.Fingerprint());

        var outlook = Payload(store, "outlook");
        Assert.Equal([@"AppData\Local\Microsoft\Outlook\archive.pst", @"AppData\Roaming\Microsoft\Signatures\Work.htm", @"Documents\Outlook Files\bob.pst"], Files(outlook).Order());
        Assert.Contains("offline copy", SkipReason(outlook, @"AppData\Local\Microsoft\Outlook\bob@example.com.ost"));
        Assert.False(InBackup(MigrationIds.Files, @"AppData\Local\Microsoft\Outlook\bob@example.com.ost"));       // never an OST
        Assert.Equal(["OUTLOOK.EXE"], outlook.Processes);
        Assert.True(outlook.RestoreAfterInstall);

        var thunderbird = Payload(store, "thunderbird");
        Assert.Contains(@"AppData\Roaming\Thunderbird\Profiles\abcd.default\Mail\Local Folders\Inbox", Files(thunderbird));
        Assert.DoesNotContain(Files(thunderbird), f => f.Contains("Crash Reports"));
        Assert.Contains(thunderbird.Users.Single().Skipped, s => s.ProfilePath == @"AppData\Roaming\Thunderbird\Crash Reports");

        Assert.Equal([@"Documents\OneNote Notebooks\Home\Recipes.one"], Files(Payload(store, "onenote")));
        var office = Payload(store, "office");
        Assert.Equal([@"AppData\Roaming\Microsoft\UProof\CUSTOM.DIC", @"Documents\Custom Office Templates\Letter.dotx"], Files(office).Order());
        Assert.StartsWith(Copier.QuarantinePrefix, SkipReason(office, @"AppData\Roaming\Microsoft\Templates\Normal.dotm"));   // macros: quarantine
        Assert.Equal([@"Documents\PowerToys\Backup\settings_133.ptb"], Files(Payload(store, "powertoys")));
        Assert.Equal([".gitconfig"], Files(Payload(store, "git")));
        var ssh = Payload(store, "ssh").Users.Single().Files;
        Assert.Equal([@".ssh\config", @".ssh\id_ed25519"], ssh.Select(f => f.ProfilePath).Order());
        Assert.All(ssh, f => Assert.StartsWith(@"secrets\", f.StoredAt));                                  // secrets only in secrets\
        var vlc = Payload(store, "vlc");
        Assert.Equal([@"AppData\Roaming\vlc\ml.xspf", @"AppData\Roaming\vlc\vlcrc"], Files(vlc).Order());
        Assert.StartsWith(Copier.QuarantinePrefix, SkipReason(vlc, @"AppData\Roaming\vlc\party.xspf"));
        Assert.Equal([@"Music\Playlists\Road trip.wpl"], Files(Payload(store, "media-playlists")));

        // Game saves from the manifest: in the profile, in Documents, and in LocalLow (taken only because a rule lists it).
        Assert.Equal([@"Saved Games\Contoso Quest\slot1.sav"], Files(Payload(store, "game-contoso-quest")));
        Assert.Equal([@"Documents\My Games\Racer\profile.cfg"], Files(Payload(store, "game-racer")));
        var knight = Payload(store, "game-hollow-knight");
        Assert.Equal([@"AppData\LocalLow\Team Cherry\Hollow Knight\user1.dat"], Files(knight));
        Assert.False(InBackup(MigrationIds.Files, @"AppData\LocalLow\Team Cherry\Hollow Knight\output_log.txt"));
        Assert.False(InBackup(MigrationIds.Files, @"AppData\LocalLow\Other Studio\Other Game\cache.bin"));
        var key = knight.Users.Single().Registry.Single();
        Assert.Equal(@"HKCU\Software\Team Cherry\Hollow Knight", key.Key);
        Assert.Equal(["Language", "Screenmanager Resolution Width_h182942802"], key.Values.Select(v => v.Name).Order());
        Assert.Equal(Convert.ToBase64String([1, 2, 3]), key.SubKeys.Single().Values.Single().Data);

        // Every recorded file is really in the backup where the payload says.
        foreach (var id in new[] { "outlook", "thunderbird", "office", "ssh", "vlc", "game-hollow-knight" })
            Assert.All(Payload(store, id).Users.Single().Files, f => Assert.True(File.Exists(LongPath.Prefix(Path.Combine(BackupFolder, f.StoredAt))), f.StoredAt));
        Assert.Null(store.Payload(AppDataItem.ItemId, "chrome"));             // nothing of it on the old PC: no payload
    }

    [Fact]
    public void A_program_is_never_app_data_even_with_the_quarantine_off()
    {
        using var store = BackUp(quarantine: false);
        Assert.True(InBackup(MigrationIds.Files, @"AppData\Roaming\vlc\party.xspf"));                   // copied as a file...
        Assert.Contains("starts like a program", SkipReason(Payload(store, "vlc"), @"AppData\Roaming\vlc\party.xspf"));   // ...never restored as VLC's
        Assert.DoesNotContain(@"AppData\Roaming\vlc\party.xspf", Files(Payload(store, "vlc")));
    }
}
