using System.Text.Json;
using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>
/// The IMigrationItem contract (task 2.1) with a dummy wallpaper item: inventory before the copy, backup after it with
/// the selection, a preview that writes nothing, a restore through the target only, and an undo that returns the fake
/// PC byte for byte.
/// </summary>
public sealed class MigrationItemContractTests : IDisposable
{
    const string Desktop = @"Control Panel\Desktop";
    const string Picture = @"C:\Users\bob\Pictures\wall.jpg";

    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-items");
    string BackupFolder => Path.Combine(_dir.FullName, "backup");

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Backs up two wallpapers (one unticked by default); restores the chosen one as a registry value and a file.</summary>
    sealed class WallpaperItem : IMigrationItem
    {
        public string Id => "wallpaper";
        public ItemCategory Category => ItemCategory.Settings;
        public RestorePhase Phase => RestorePhase.Settings;
        public int CopiedRowsSeenByInventory = -1;
        public IReadOnlyList<PlanEntry>? Selected;

        public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
        {
            CopiedRowsSeenByInventory = Directory.Exists(context.BackupFolder) ? 1 : 0;       // the copy has not started
            Assert.NotNull(context.RequireOldPc().Users.SingleOrDefault(u => u.UserName == "bob"));
            return [new PlanEntry(Id, "current", "Current wallpaper"), new PlanEntry(Id, "old", "Older wallpaper", Selected: false)];
        }

        public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
        {
            Selected = selected;
            Assert.NotEmpty(store.Entries(MigrationIds.Files, EntryStatus.Copied));                // runs after the copy
            store.SavePayload(Id, "settings", JsonSerializer.Serialize(new { file = "wall.jpg", bytes = Convert.ToBase64String([1, 2, 3]) }));
            return new ItemResult(["one wallpaper"]);
        }

        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
        {
            var json = context.Backup.Payload(Id, "settings") ?? throw new InvalidDataException("no payload");
            context.Target.FileExists(Picture);                        // a preview may look
            return [new RestoreAction(Id, "wallpaper", "Set the wallpaper", json)];
        }

        public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
        {
            var t = context.Target;
            var created = new List<string>();
            for (var d = Path.GetDirectoryName(Picture); d is { Length: > 3 } && !t.FolderExists(d); d = Path.GetDirectoryName(d)) created.Add(d);
            var before = new Saved(t.GetValue(RegistryRoot.User, Desktop, "WallPaper")?.Data, t.KeyExists(RegistryRoot.User, Desktop),
                t.FileExists(Picture) ? Read(t, Picture) : null, created);
            using var doc = JsonDocument.Parse(action.Json);
            t.WriteFile(Picture, new MemoryStream(Convert.FromBase64String(doc.RootElement.GetProperty("bytes").GetString()!)));
            t.SetValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(Picture));
            return ActionResult.Done(new UndoRecord(Id, action.Key, JsonSerializer.Serialize(before)));
        }

        public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct)
        {
            var t = context.Target;
            var before = JsonSerializer.Deserialize<Saved>(undo.Json)!;
            if (before.File is null) t.DeleteFile(Picture); else t.WriteFile(Picture, new MemoryStream(before.File));
            foreach (var d in before.CreatedFolders) t.DeleteEmptyFolder(d);         // deepest first
            if (!before.KeyExisted) t.DeleteKey(RegistryRoot.User, Desktop);
            else if (before.Value is null) t.DeleteValue(RegistryRoot.User, Desktop, "WallPaper");
            else t.SetValue(RegistryRoot.User, Desktop, "WallPaper", new TargetValue(Collectors.Sources.RegType.String, before.Value));
        }

        static byte[] Read(ITargetSystem t, string path)
        {
            using var s = t.OpenRead(path);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        sealed record Saved(byte[]? Value, bool KeyExisted, byte[]? File, List<string> CreatedFolders);
    }

    sealed class Named(string id) : IBackupItem
    {
        public string Id => id;
        public ItemCategory Category => ItemCategory.Checklist;
        public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) => [];
        public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct) => ItemResult.Ok;
    }

    PreflightInput Input() => new()
    {
        BackupFolder = BackupFolder,
        EstimateBytes = 1 << 20,
        Kind = SourceKind.OldDrive,
        OldDriveRoot = _drive.Root,
        Location = CaseLocation.Check(BackupFolder, scannedRoot: _drive.Root),
        Power = new PowerStatus(false, null, null),
    };

    WallpaperItem BackUp()
    {
        var item = new WallpaperItem();
        using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var result = BackupJob.Run(source, Input(), [item], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick });
        Assert.True(result.Complete, string.Join("; ", result.Items.Select(i => i.Error)));
        Assert.Equal(["one wallpaper"], result.Items.Single().Notes);
        return item;
    }

    [Theory]
    [InlineData("Files")]
    [InlineData("meta")]
    [InlineData("")]
    [InlineData("a b")]
    public void The_registry_refuses_invalid_and_reserved_ids(string id) =>
        Assert.Throws<ArgumentException>(() => new ItemRegistry([new Named(id)]));

    [Fact]
    public void The_registry_refuses_two_items_with_one_id_and_finds_restore_halves()
    {
        Assert.Throws<ArgumentException>(() => new ItemRegistry([new Named("apps"), new Named("apps")]));
        var registry = new ItemRegistry([new Named("apps"), new WallpaperItem()]);
        Assert.Equal(["apps", "wallpaper"], registry.Items.Select(i => i.Id));
        Assert.Null(registry.RestoreItem("apps"));                 // backup half only
        Assert.IsType<WallpaperItem>(registry.RestoreItem("wallpaper"));
    }

    [Fact]
    public void Inventory_runs_before_the_copy_and_backup_after_it_with_the_default_selection()
    {
        var item = BackUp();
        Assert.Equal(0, item.CopiedRowsSeenByInventory);
        Assert.Equal(["current"], item.Selected!.Select(e => e.Key));
    }

    [Fact]
    public void A_preview_writes_nothing_and_restore_then_undo_leaves_the_target_byte_identical()
    {
        BackUp();
        var target = new FakeTargetSystem()
            .PlantFile(@"C:\Users\bob\Pictures\wall.jpg", [9, 9])
            .PlantValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"))
            .PlantValue(RegistryRoot.User, Desktop, "TileWallpaper", TargetValue.DWord(0));
        var before = target.Snapshot();
        using var reader = new Migration.Restore.FolderBackupReader(BackupFolder);
        var context = new RestoreContext(reader, target);
        var item = new WallpaperItem();

        var actions = item.Preview(context, default);
        Assert.Empty(target.Writes);
        Assert.NotEmpty(target.Operations);

        var result = item.Restore(context, Assert.Single(actions), default);
        Assert.True(result.Ok);
        Assert.False(target.Snapshot().Same(before));
        item.Undo(context, result.Undo!, default);
        Assert.Empty(target.Snapshot().Diff(before));
    }

    [Fact]
    public void Undo_on_an_empty_target_removes_what_restore_created()
    {
        BackUp();
        var target = new FakeTargetSystem();
        var before = target.Snapshot();
        using var reader = new Migration.Restore.FolderBackupReader(BackupFolder);
        var context = new RestoreContext(reader, target);
        var item = new WallpaperItem();
        var result = item.Restore(context, item.Preview(context, default).Single(), default);
        Assert.Contains(@"+ folder c:\users\bob\pictures", before.Diff(target.Snapshot()));
        item.Undo(context, result.Undo!, default);
        Assert.Empty(target.Snapshot().Diff(before));                 // the folders it made are gone too
    }

    [Fact]
    public void An_operation_acting_as_the_caller_is_refused_when_PCPorter_runs_as_another_account()
    {
        var op = new CallerOperation("Add-Printer", [@"\\print\hp"]);
        new FakeTargetSystem(callerIsUser: true).ActAsCaller(op);
        var other = new FakeTargetSystem(callerIsUser: false);
        Assert.Throws<InvalidOperationException>(() => other.ActAsCaller(op));
        Assert.Empty(other.CallerOperations);
        Assert.Equal(TargetOpKind.ActsAsCaller, Assert.Single(other.Writes).Kind);       // the attempt is recorded
    }
}
