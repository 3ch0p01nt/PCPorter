using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Gate 3 (plan 14, phase 3): the fixture drive backed up, restored into the fake new PC by the real run (restore point,
/// the files part with its conflicts and owners, a test settings item), checked file by file against the backup, then
/// undone: byte-identical to before. Plan-only writes nothing.
/// </summary>
public sealed class GateThreeTests : IDisposable
{
    const string Me = "S-1-5-21-1-2-3-1001";
    static readonly IReadOnlyList<NewPcAccount> Accounts = [new(Me, "dennis", @"C:\Users\dennis")];

    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-gate3");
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
        drive.AddSecrets();
        drive.AddAppData();
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, new PreflightInput
            {
                BackupFolder = Backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                Location = CaseLocation.Check(Backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
            }, AllItems(), o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(_dir.FullName, "work"));
        foreach (var i in result.Items) Assert.True(i.Ok, $"{i.Id}: {i.Error}");
    }

    /// <summary>Stands in for phase 4's settings: one value per action, in the signed-in user's hive.</summary>
    sealed class WallpaperSetting : IRestoreItem
    {
        public string Id => "test-wallpaper";
        public RestorePhase Phase => RestorePhase.Settings;
        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct) => [new(Id, "wallpaper", "Wallpaper", "{}")];
        public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
        {
            context.Target.SetValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper", TargetValue.String(@"C:\Users\dennis\Pictures\wall.jpg"));
            return new ActionResult(true, null, null);
        }
        public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }
    }

    sealed class Points : IRestorePoints
    {
        long _seq = 7;
        public bool ProtectionOn() => true;
        public void TurnOnProtection() { }
        public long? LatestSequence() => _seq;
        public void Create(string description) => _seq++;
    }

    sealed class NoPrivilege : IDisposable { public void Dispose() { } }

    [Fact]
    public void Fixture_backup_restored_into_the_fake_target_then_undone_is_byte_identical_and_plan_only_writes_nothing()
    {
        BackUpTheFixture();
        var target = new FakeTargetSystem(Me)
            .PlantFile(@"C:\Users\dennis\Documents\aux.txt", "the new PC's own aux.txt"u8.ToArray())          // a conflict: both are kept
            .PlantValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"))
            .PlantValue(RegistryRoot.Machine, RestorePointStep.Key, "RPSessionInterval", TargetValue.DWord(1));
        var before = target.Snapshot();
        using var reader = new FolderBackupReader(Backup);

        // Plan-only: the whole review, nothing written (hard rule 9).
        var review = RestorePlanOnly.Review(reader, target, Accounts, AllItems().OfType<IRestorePreview>().ToList());
        Assert.Empty(target.Writes);
        Assert.True(before.Same(target.Snapshot()));

        // The run: the review's ticked file steps and a settings test item.
        var files = new FilesItem();
        var wallpaper = new WallpaperSetting();
        var context = new RestoreContext(reader, target) { Pairs = review.Pairs };
        // The fixture's >4 GB sparse file does not fit the in-memory fake (a 2 GB MemoryStream); the real writer's large files are a smoke check.
        var selected = files.Preview(context, default).Where(a => a.Selected && !a.Locked && a.Bytes < (1L << 30)).Concat(wallpaper.Preview(context, default)).ToList();
        Assert.True(selected.Count > 5);
        var paths = RestorePaths.Under(Path.Combine(_dir.FullName, "newpc"));
        var r = new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [files, wallpaper], Selected = selected, Paths = paths, RestorePoints = new Points(),
            WriterPrivilege = () => new NoPrivilege(),
        }).Run();

        Assert.Equal(RunState.Done, r.State);
        Assert.True(r.Failed == 0, string.Join("; ", r.Actions.Where(a => a.Status == ActionStatus.Failed).Select(a => $"{a.Key}: {a.Note}")));
        Assert.True(r.RestorePoint!.Made);

        // Every restored file has its backup row's content, and the paired account as owner.
        var rows = reader.Entries(MigrationIds.Files, EntryStatus.Copied).ToDictionary(e => e.RelPath);
        using (var journal = RestoreJournal.Open(paths.RunFolder(r.RunId)))
        {
            var written = journal.Rows().Where(x => x.Step.Kind == JournalStep.File && !x.Step.Existed).Select(x => x.Step.Target).ToList();
            Assert.Equal(selected.Count - 1, written.Count);
            // Where each one went (its own name, or "(old PC)" when something else was there: a planted file, or a name
            // that differs only in case from another old file), from the journal.
            var destOf = journal.Rows().Where(x => x.Step is { Kind: JournalStep.File, Existed: false })
                .ToDictionary(x => journal.Actions().Single(a => a.Id == x.ActionId).Key, x => x.Step.Target);
            foreach (var a in selected.Where(a => a.ItemId == MigrationIds.Files))
            {
                var dest = destOf[a.Key];
                Assert.Equal(rows[a.Key].HashXx3, FileHasher.Hash(new MemoryStream(target.Content(dest)!)));
                Assert.Equal(Me, target.OwnerOf(dest));
            }
            Assert.Equal(written.Count, journal.Rows().Count(x => x.Step.Kind == JournalStep.Owner));
        }
        Assert.Equal("the new PC's own aux.txt"u8.ToArray(), target.Content(@"C:\Users\dennis\Documents\aux.txt"));
        Assert.NotNull(target.Content(@"C:\Users\dennis\Documents\aux (old PC).txt"));
        Assert.DoesNotContain(target.Snapshot().Files, f => f.Path.EndsWith(".exe", StringComparison.Ordinal));   // the quarantine stays out
        Assert.Equal(TargetValue.String(@"C:\Users\dennis\Pictures\wall.jpg"), target.GetValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper"));

        // Undo: byte for byte as before (hard rule 12).
        var undo = RestoreRuns.Undo(paths, r.RunId, target, new UndoServices { Items = [files, wallpaper], Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        Assert.Empty(before.Diff(target.Snapshot()));
    }
}
