using System.Text.Json;
using PCPorter.Collectors.Health;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Items;

/// <summary>Task 2.11: the move plan preview of the fixture (users and sizes, apps, what is skipped and why with sizes, disk health, time, space).</summary>
public sealed class MovePlanPreviewTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-preview");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    /// <summary>A 2 TB exFAT backup drive with 128 KB clusters (the usual USB drive).</summary>
    sealed class ExFatDrive(long free) : IVolumeProbe
    {
        public VolumeFacts? Read(string path) => new(@"E:\", "exFAT", 128 * 1024, free, 2_000_000_000_000, 0x1234, false);
    }

    static void Plant(OldPcDrive drive, string oldPcPath, int bytes)
    {
        var p = drive.At(oldPcPath);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[bytes]);
    }

    [Fact]
    public void The_fixture_preview_shows_who_and_what_moves_and_what_is_left_out_with_sizes()
    {
        using var drive = OldPcDrive.Create();
        drive.AddBackupEdgeCases();
        Plant(drive, @"C:\Users\bob\AppData\Local\Temp\big.tmp", 1000);                    // a cache (with the fixture's two 4-byte programs): skipped as a folder, sized
        Plant(drive, @"C:\Users\bob\AppData\Local\Temp\js\data_2", 500);
        Plant(drive, @"C:\Users\bob\AppData\Roaming\Code\User\settings.json", 20);
        var before = drive.Fingerprint();

        IReadOnlyList<(IBackupItem, IReadOnlyList<PlanEntry>)> inventories;
        using (var source = BackupSource.OldDrive(drive.Root, FilesItem.Selection(), runningWindowsDrive: @"Z:\"))
            inventories = MovePlanPreview.Inventory(source, [new FilesItem(probe: new ExFatDrive(500L << 30)), new AppsItem(), new SecretsItem()],
                Path.Combine(_dir.FullName, "backup"), workFolder: Path.Combine(_dir.FullName, "work"));
        Assert.Equal(before, drive.Fingerprint());                                         // the preview only looks

        var disk = new PhysicalDiskInfo("0", "Old SSD", "SSD", "SATA", 256_000_000_000, "Warning", 97, 45, 30000);
        var preview = MovePlanPreview.Build(inventories, [disk], new VolumeFacts(@"E:\", "exFAT", 128 * 1024, 500L << 30, 2_000_000_000_000, 0x1234, false), bytesPerSecond: 100e6);

        var bob = preview.Users.Single(u => u.Name == "bob");
        Assert.True(bob.Bytes > OldPcDrive.SparseSize);                                     // the 4 GB capture is in Videos
        Assert.Contains(preview.Users, u => u.Name == "Public");
        Assert.Contains(preview.Apps, a => a is { Name: "jq", Probably: true, Selected: false });

        var caches = preview.Skipped.Single(s => s is { Category: "caches" } && s.What.StartsWith(@"C:\Users\bob", StringComparison.Ordinal));
        Assert.Equal(1508, caches.Bytes);                                                  // the gap: skipped folders now have a size
        Assert.Contains("1 folder(s) with 4 file(s)", caches.What, StringComparison.Ordinal);
        var cloud = preview.Skipped.Single(s => s.Category == "cloud");
        Assert.Equal(new FileInfo(drive.At(@"C:\Users\bob\Documents\cloud-only.docx")).Length, cloud.Bytes);
        var quarantine = preview.Skipped.Single(s => s.Category == "quarantine" && s.What.StartsWith(@"C:\Users\bob", StringComparison.Ordinal));
        Assert.True(quarantine.Bytes > 0);
        Assert.Contains(preview.Skipped, s => s is { Category: "app-data", Bytes: > 0 });   // AppData\Local without a rule
        Assert.Contains(preview.Skipped, s => s.Category == "app-rule");                   // Firefox's profile: moved by the browsers step

        // Cluster-aware: on 128 KB clusters every small file takes 128 KB, plus 5% to spare.
        int files = preview.Items[MigrationIds.Files].Where(e => e.Key.StartsWith(FilesItem.RootKey, StringComparison.Ordinal)).Sum(e => e.Count ?? 0);
        Assert.True(preview.RequiredBytes >= (long)files * 128 * 1024);
        Assert.True(preview.Fits);
        Assert.Equal("Warning", preview.OldDisks.Single().Health);
        Assert.Contains(preview.Notes, n => n.StartsWith("The old disk reports a problem", StringComparison.Ordinal));
        Assert.True(preview.EstimatedTime > TimeSpan.FromSeconds(OldPcDrive.SparseSize / 100e6));

        // AppData\Local holds the ESE web cache, whose size depends on the Windows build that wrote it: not part of the golden.
        var json = ItemJson.Write(preview with { Items = new Dictionary<string, IReadOnlyList<PlanEntry>>(), Skipped = [.. preview.Skipped.Select(s => s.Category == "app-data" ? s with { Bytes = 0 } : s)] })
            .Replace(JsonEncodedText.Encode(drive.Root.TrimEnd('\\')).ToString(), "<drive>");
        Golden.Check("move-plan-preview.json", json);
    }

    [Fact]
    public void A_backup_drive_that_is_too_small_is_said_before_anything_is_copied()
    {
        var files = new List<PlanEntry> { new(MigrationIds.Files, FilesItem.RootKey + @"users\bob", @"C:\Users\bob", 10L << 30, Count: 2), new(MigrationIds.Files, FilesItem.SpaceKey, "Space", 10L << 30, false) };
        var preview = MovePlanPreview.Build([(new FilesItem(), files)], target: new VolumeFacts(@"E:\", "NTFS", 4096, 8L << 30, 16L << 30, 1, false));
        Assert.False(preview.Fits);
        Assert.Equal(TargetDrive.Required(10L << 30), preview.RequiredBytes);
        Assert.Contains(preview.Notes, n => n.StartsWith("The backup needs about", StringComparison.Ordinal));
    }
}
