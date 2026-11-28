using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

/// <summary>Gate 1 from code: the fake old drive backed up to a temp NTFS folder by the whole job; the drive unchanged.</summary>
public sealed class BackupJobTests : IDisposable
{
    readonly OldPcDrive _drive = OldPcDrive.Create();
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-job");
    string Backup => Path.Combine(_dir.FullName, "backup");

    public void Dispose()
    {
        _drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    PreflightInput Input() => new()
    {
        BackupFolder = Backup,
        EstimateBytes = 1 << 20,
        Kind = SourceKind.OldDrive,
        OldDriveRoot = _drive.Root,
        Location = CaseLocation.Check(Backup, scannedRoot: _drive.Root),
        Power = new PowerStatus(false, null, null),
    };

    sealed class PayloadItem : IBackupItem
    {
        public string Id => "dummy";
        public ItemCategory Category => ItemCategory.Checklist;
        public int Files;
        public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) => [];
        public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
        {
            Files = store.Entries(MigrationIds.Files, EntryStatus.Copied).Count;       // runs after the copy
            store.SavePayload(Id, "summary", $$"""{"users":{{context.Source.Roots.Count}}}""");
            return ItemResult.Ok;
        }
    }

    sealed class BrokenItem(bool inInventory) : IBackupItem
    {
        public string Id => inInventory ? "broken-inventory" : "broken";
        public ItemCategory Category => ItemCategory.Checklist;
        public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) => inInventory ? throw new IOException("unreadable") : [];
        public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct) =>
            inInventory ? throw new InvalidOperationException("must not run") : throw new InvalidDataException("bad data");
    }

    [Fact]
    public void Gate_1_the_old_drive_is_backed_up_end_to_end_and_left_unchanged()
    {
        var before = _drive.Fingerprint();
        var item = new PayloadItem();
        BackupJobResult result;
        using (var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
            result = BackupJob.Run(source, Input(), [item], o => o with { RetryWait = (_, _) => { } });

        Assert.True(result.Preflight.CanStart, string.Join("; ", result.Preflight.Findings.Select(f => f.Message)));
        Assert.True(result.Complete);
        Assert.True(result.Run!.Verify!.Ok);
        Assert.True(item.Files > 0);
        Assert.Equal(before, _drive.Fingerprint());

        using var store = BackupStore.OpenReadOnly(BackupLayout.Db(Backup));          // the file as the new PC opens it
        Assert.Equal("""{"users":2}""", store.Payload("dummy", "summary"));
        Assert.Equal("olddrive", store.GetMeta("source_kind"));
        Assert.Equal("done", store.GetMeta("last_run_state"));
        Assert.NotEmpty(store.Quarantine());
        Assert.Empty(store.Entries(status: EntryStatus.Planned));
    }

    [Fact]
    public void A_refused_preflight_writes_nothing()
    {
        using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var result = BackupJob.Run(source, Input() with { OldDriveLocked = true });
        Assert.False(result.Preflight.CanStart);
        Assert.Null(result.Run);
        Assert.False(Directory.Exists(Backup));
    }

    [Fact]
    public void A_failing_item_is_reported_and_the_others_still_run()
    {
        var good = new PayloadItem();
        using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        var result = BackupJob.Run(source, Input(), [new BrokenItem(false), new BrokenItem(true), good], o => o with { Verify = VerifyMode.Quick });
        Assert.False(result.Complete);
        Assert.Equal([("broken", false), ("broken-inventory", false), ("dummy", true)], result.Items.Select(i => (i.Id, i.Ok)));
        Assert.Equal(["bad data", "unreadable"], result.Items.Take(2).Select(i => i.Error));
    }

    [Fact]
    public void A_second_job_on_a_backup_that_is_being_written_is_refused()
    {
        Directory.CreateDirectory(Backup);
        using var other = BackupStore.Open(BackupLayout.Db(Backup));
        using var source = BackupSource.OldDrive(_drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\");
        Assert.Throws<BackupInUseException>(() => BackupJob.Run(source, Input(), [], o => o with { Verify = VerifyMode.Quick }));
    }
}
