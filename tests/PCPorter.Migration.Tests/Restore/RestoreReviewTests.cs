using System.Text.Json;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.5: the review tree from every item's preview (item &gt; group &gt; entry, safe defaults, sizes, conflicts,
/// reasons) and <c>--plan-only</c>, which writes nothing to the new PC (hard rule 9).
/// </summary>
public sealed class RestoreReviewTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    static readonly IReadOnlyList<NewPcAccount> Accounts = [new(Me, "dennis", @"C:\Users\dennis")];

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-review");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    static IReadOnlyList<IBackupItem> AllItems() =>
    [
        new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(), new SettingsItem(), new BrowsersItem(),
        new SecretsItem(), new ChecklistItem(), new DesktopPhotoItem(),
    ];

    void BackUpTheFixture()
    {
        using var drive = OldPcDrive.Create();
        drive.AddBackupEdgeCases();
        drive.AddSettings();
        drive.AddBrowserExtras();
        drive.AddSecrets();
        drive.AddAppData();
        drive.AddGameLibraries();
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = Backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(Backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, AllItems(), o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
    }

    static IReadOnlyList<IRestorePreview> Previews() => AllItems().OfType<IRestorePreview>().ToList();

    [Fact]
    public void Every_item_has_a_preview()
    {
        var missing = AllItems().Where(i => i is not IRestorePreview).Select(i => i.Id).ToList();
        Assert.Empty(missing);
        var registry = new ItemRegistry(AllItems());
        Assert.All(AllItems(), i => Assert.NotNull(registry.Preview(i.Id)));
    }

    [Fact]
    public void Plan_only_on_the_fixture_backup_builds_the_whole_review_and_writes_nothing()
    {
        BackUpTheFixture();
        var target = new FakeTargetSystem(Me);
        var before = target.Snapshot();
        RestoreReview review;
        using (var reader = new FolderBackupReader(Backup))
            review = RestorePlanOnly.Review(reader, target, Accounts, Previews());

        Assert.Empty(target.Writes);                                                 // hard rule 9
        Assert.NotEmpty(target.Operations);                                         // it did look
        Assert.True(before.Same(target.Snapshot()));
        Assert.All(review.Items, i => Assert.Null(i.Error));

        var bob = Assert.Single(review.Pairs);
        Assert.Equal((PairMode.Pair, Me), (bob.Mode, bob.Account!.Sid));

        var files = review.Items.Single(i => i.Id == MigrationIds.Files);
        var docs = files.Groups.Single(g => g.Key == @"users\bob\Documents");
        Assert.Equal("bob: Documents", docs.Label);
        var aux = docs.Entries.Single(e => e.Key == @"users\bob\Documents\aux.txt");
        Assert.Equal(@"C:\Users\dennis\Documents\aux.txt", aux.Label);             // the original name, into the paired user's folder
        Assert.True(aux.Selected);
        Assert.Equal(FileConflict.None, aux.Conflict);
        Assert.True(docs.Bytes > 0);
        var quarantine = files.Groups.Single(g => g.Key == FilesItem.QuarantineRule);
        Assert.All(quarantine.Entries, e => Assert.True(e is { Selected: false, Locked: true }));
        Assert.Contains(quarantine.Entries, e => e.Label.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase));

        var secrets = review.Items.Single(i => i.Id == MigrationIds.Secrets);
        Assert.Contains(secrets.Groups.Single(g => g.Key == "files").Entries, e => e.Label == @"C:\Users\dennis\.ssh\id_ed25519");
        Assert.Contains(secrets.Groups.Single(g => g.Key == SecretsItem.WifiFolder).Entries, e => e.Reason?.Contains("enter it again", StringComparison.Ordinal) == true);

        var checklist = review.Items.Single(i => i.Id == ChecklistItem.ItemId);
        Assert.All(checklist.Groups.SelectMany(g => g.Entries), e => Assert.True(e is { Selected: false, Locked: true }));
        Assert.NotEmpty(review.Items.Single(i => i.Id == SettingsItem.ItemId).Groups);
        Assert.NotEmpty(review.Items.Single(i => i.Id == AppsItem.Folder).Groups);
        Assert.NotEmpty(review.Items.Single(i => i.Id == AppDataItem.ItemId).Groups);
        Assert.NotEmpty(review.Items.Single(i => i.Id == GameLibrariesItem.ItemId).Groups);
        Assert.NotEmpty(review.Items.Single(i => i.Id == BrowsersItem.ItemId).Groups);

        using var doc = JsonDocument.Parse(review.ToJson());
        Assert.Equal(1, doc.RootElement.GetProperty("format").GetInt32());
        Assert.Equal(9, doc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal("pair", doc.RootElement.GetProperty("pairs")[0].GetProperty("mode").GetString());
    }

    // ---- the parts, on a small fake backup ----

    static FakeBackupReader Small() => new FakeBackupReader()
        .AddUser("S-1-5-21-9-9-9-1001", "bob")
        .AddFile(@"users\bob\Documents\same.txt", "same"u8.ToArray())
        .AddFile(@"users\bob\Documents\changed.txt", "old pc"u8.ToArray())
        .AddFile(@"users\bob\Documents\new.txt", "new"u8.ToArray())
        .AddFile(@"users\bob\Downloads\eicar.txt", "X5O!P"u8.ToArray())
        .AddFile(@"drives\D\Photos\2019\beach.jpg", [1, 2, 3])
        .AddFile(@"drives\C\Projects\app\main.c", [4]);

    static RestoreReview Review(FakeBackupReader reader, FakeTargetSystem target, PreScanResult? scan = null, IReadOnlyList<NewPcAccount>? accounts = null) =>
        RestorePlanOnly.Review(reader, target, accounts ?? Accounts, [new FilesItem()], scan);

    [Fact]
    public void Identical_files_are_unticked_and_different_ones_are_kept_both()
    {
        var target = new FakeTargetSystem(Me)
            .PlantFile(@"C:\Users\dennis\Documents\same.txt", "same"u8.ToArray())
            .PlantFile(@"C:\Users\dennis\Documents\changed.txt", "edited on the new PC"u8.ToArray());
        var entries = Review(Small(), target).Items.Single().Groups.SelectMany(g => g.Entries).ToDictionary(e => e.Key);
        Assert.Equal((FileConflict.Identical, false), (entries[@"users\bob\Documents\same.txt"].Conflict, entries[@"users\bob\Documents\same.txt"].Selected));
        var changed = entries[@"users\bob\Documents\changed.txt"];
        Assert.Equal((FileConflict.Different, true), (changed.Conflict, changed.Selected));
        Assert.Contains("changed (old PC).txt", changed.Reason, StringComparison.Ordinal);
        Assert.Equal((FileConflict.None, true), (entries[@"users\bob\Documents\new.txt"].Conflict, entries[@"users\bob\Documents\new.txt"].Selected));
        Assert.Equal(@"C:\Projects\app\main.c", entries[@"drives\C\Projects\app\main.c"].Label);
        Assert.Equal(@"C:\From old PC\D\Photos\2019\beach.jpg", entries[@"drives\D\Photos\2019\beach.jpg"].Label);
        Assert.Empty(target.Writes);
    }

    [Fact]
    public void Another_drive_s_data_goes_back_to_the_same_letter_when_the_new_PC_has_that_drive()
    {
        var target = new FakeTargetSystem(Me).PlantDrive('D');
        var beach = Review(Small(), target).Items.Single().Groups.SelectMany(g => g.Entries).Single(e => e.Key == @"drives\D\Photos\2019\beach.jpg");
        Assert.Equal(@"D:\Photos\2019\beach.jpg", beach.Label);
        Assert.Contains(target.Operations, o => o.Verb == "drive-exists" && o.Target == "D:");
        Assert.Empty(target.Writes);
    }

    [Fact]
    public void A_drive_letter_that_is_the_backup_itself_is_not_written_into()
    {
        var reader = new FakeBackupReader(@"D:\PCPorter\OLDPC_20261128T100000Z_abc123").AddUser("S-1-5-21-9-9-9-1001", "bob")
            .AddFile(@"drives\D\Photos\beach.jpg", [1]);
        var beach = Review(reader, new FakeTargetSystem(Me).PlantDrive('D')).Items.Single().Groups.SelectMany(g => g.Entries).Single();
        Assert.Equal(@"C:\From old PC\D\Photos\beach.jpg", beach.Label);
    }

    [Fact]
    public void Defender_findings_are_blocked_in_the_review()
    {
        var reader = Small();
        var scan = new PreScanResult(PreScanState.Findings,
            [new DefenderFinding("Virus:DOS/EICAR_Test_File", Path.Combine(reader.ScanRoot, @"files\users\bob\Downloads\eicar.txt"))], "found");
        var e = Review(reader, new FakeTargetSystem(Me), scan).Items.Single().Groups.SelectMany(g => g.Entries).Single(x => x.Key.EndsWith("eicar.txt", StringComparison.Ordinal));
        Assert.True(e is { Selected: false, Locked: true });
        Assert.Contains("Defender", e.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Files_of_an_old_user_paired_with_another_account_wait_for_finish_my_move()
    {
        var reader = Small().AddUser("S-1-5-21-9-9-9-1002", "ann").AddFile(@"users\ann\Documents\homework.docx", new byte[9]);
        var accounts = new List<NewPcAccount>(Accounts) { new("S-1-5-21-1-2-3-1002", "ann", @"C:\Users\ann") };
        var review = Review(reader, new FakeTargetSystem(Me), accounts: accounts);
        var homework = review.Items.Single().Groups.Single(g => g.Key == @"users\ann\Documents").Entries.Single();
        Assert.True(homework is { Selected: false, Locked: true });
        Assert.Contains("Finish my move", homework.Reason, StringComparison.Ordinal);
        Assert.Equal(PairMode.FinishMyMove, review.Pairs.Single(p => p.Old.Name == "ann").Mode);
    }

    sealed class Broken : IRestorePreview
    {
        public string Id => "broken";
        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct) => throw new InvalidDataException("bad payload");
    }

    [Fact]
    public void An_item_whose_preview_fails_shows_why_and_the_rest_of_the_review_stands()
    {
        var review = RestorePlanOnly.Review(Small(), new FakeTargetSystem(Me), Accounts, [new Broken(), new FilesItem()]);
        Assert.Equal("bad payload", review.Items[0].Error);
        Assert.Null(review.Items[1].Error);
        Assert.Contains("\"error\": \"bad payload\"", review.ToJson(), StringComparison.Ordinal);
    }
}
