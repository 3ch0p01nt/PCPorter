using PCPorter.Core.Case;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>Task 2.6a: wallpaper (file copied), theme, accent, lock screen picture, scaling as a fact.</summary>
public sealed class AppearanceSettingsTests
{
    [Fact]
    public void Appearance_is_read_from_bobs_hive_with_the_wallpaper_theme_and_lock_screen_copied()
    {
        using var f = new SettingsFixture();
        var before = f.Drive.Fingerprint();
        var json = f.Read(WindowsSettings.Appearance);
        Assert.Equal(before, f.Drive.Fingerprint());

        var bob = ItemJson.Read<SettingsPayload>(json).Users.Single();
        Assert.Equal((OldPcDrive.BobSid, "bob"), (bob.Sid, bob.User));
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Control Panel\Desktop", Name: "WallPaper", Text: OldPcDrive.Wallpaper });
        Assert.Contains(bob.Values, v => v is { Name: "AccentColorMenu", Text: "4292311040" });
        Assert.Contains(bob.Values, v => v is { Name: "AccentPalette", Data: "mev/AEzC/wA=" });
        Assert.Contains(bob.Values, v => v is { Key: @"HKCU\Software\Microsoft\Windows\CurrentVersion\Lock Screen\Creative", Name: "RotatingLockScreenEnabled" });
        Assert.DoesNotContain(bob.Values, v => v.Name is "MenuShowDelay" or "Window" or "Composition");      // not picked
        Assert.Equal(["wallpaper", "theme", "lock screen picture"], bob.Files!.Select(x => x.Role));
        foreach (var file in bob.Files!)
            Assert.Equal(file.Size, new FileInfo(Path.Combine(f.BackupFolder, file.StoredAt)).Length);
        Assert.Equal(OldPcDrive.JpegBytes, File.ReadAllBytes(Path.Combine(f.BackupFolder, bob.Files![0].StoredAt)));
        Assert.Equal(("Lake", "125%"), (bob.Facts!["theme"], bob.Facts["scaling"]));
        Golden.Check("settings-appearance.json", f.Scrub(json));
    }

    [Fact]
    public void A_wallpaper_that_is_not_a_picture_is_not_kept()
    {
        using var f = new SettingsFixture();
        File.WriteAllBytes(f.Drive.At(OldPcDrive.Wallpaper), [0x4D, 0x5A, 0x90, 0x00]);
        var notes = new List<string>();
        var bob = ItemJson.Read<SettingsPayload>(f.Read(WindowsSettings.Appearance, notes)).Users.Single();
        Assert.DoesNotContain(bob.Files!, x => x.Role == "wallpaper");
        Assert.Contains(notes, n => n.Contains("wallpaper of bob", StringComparison.Ordinal) && n.Contains("not the kind of file", StringComparison.Ordinal));
    }

    [Fact]
    public void The_settings_item_saves_one_payload_per_group_in_a_fixture_backup()
    {
        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        var dir = Directory.CreateTempSubdirectory("pcporter-settings-item");
        try
        {
            var backup = Path.Combine(dir.FullName, "backup");
            BackupJobResult result;
            using (var source = BackupSource.OldDrive(drive.Root, BackupSelection.Default, runningWindowsDrive: @"Z:\"))
                result = BackupJob.Run(source, new PreflightInput
                {
                    BackupFolder = backup, EstimateBytes = 1 << 20, Kind = SourceKind.OldDrive, OldDriveRoot = drive.Root,
                    Location = CaseLocation.Check(backup, scannedRoot: drive.Root), Power = new PowerStatus(false, null, null),
                }, [new SettingsItem()], o => o with { RetryWait = (_, _) => { }, Verify = VerifyMode.Quick }, workFolder: Path.Combine(dir.FullName, "work"));
            Assert.True(result.Items.Single().Ok, result.Items.Single().Error);

            using var store = BackupStore.OpenReadOnly(BackupLayout.Db(backup));
            foreach (var group in WindowsSettings.Groups)
                Assert.NotNull(store.Payload(SettingsItem.ItemId, group.Id));
            var appearance = ItemJson.Read<SettingsPayload>(store.Payload(SettingsItem.ItemId, "appearance")!);
            Assert.True(File.Exists(Path.Combine(backup, appearance.Users.Single(u => u.User == "bob").Files![0].StoredAt)));
        }
        finally { TempTree.Remove(dir.FullName); }
    }
}
