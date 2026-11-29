using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.4a: appearance restore (and the settings restore every group shares). Values into the signed-in user's
/// hive, the wallpaper, theme and lock screen picture into the paired profile, scaling only reported, a tampered
/// value left alone; undo byte-identical; refreshing the desktop and the lock screen only when PCPorter runs as the
/// signed-in user (otherwise the same registry writes and nothing acts as the caller); another account's settings
/// wait for Finish my move.
/// </summary>
public sealed class AppearanceRestoreTests : IDisposable
{
    const string Desktop = @"Control Panel\Desktop", Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    static readonly string Wall = Profile + @"\" + SettingsWrite.SettingsFiles + @"\wallpaper.jpg";
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Appearance(bool tampered = false)
    {
        var wallpaper = _h.Keep("wallpaper", @"settings\appearance\bob\wallpaper.jpg", OldPcDrive.JpegBytes);
        var theme = _h.Keep("theme", @"settings\appearance\bob\Lake.theme", "[Theme]\r\nDisplayName=Lake\r\n"u8.ToArray());
        var lockPicture = _h.Keep("lock screen picture", @"settings\appearance\bob\lockscreen.jpg", OldPcDrive.JpegBytes);
        List<SettingValue> values =
        [
            Text(Desktop, "WallPaper", @"C:\Users\bob\Pictures\lake.jpg"),
            Text(Desktop, "WallpaperStyle", "10"),
            Number(Desktop, "LogPixels", 120),
            Text(@"Software\Microsoft\Windows\CurrentVersion\Themes", "CurrentTheme", @"C:\Users\bob\AppData\Local\Microsoft\Windows\Themes\Lake.theme"),
            Number(Personalize, "AppsUseLightTheme", 0),
            new(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", RegType.Binary, Data: "mev/AEzC/wA="),
            Number(@"Software\Microsoft\Windows\CurrentVersion\Lock Screen\Creative", "RotatingLockScreenEnabled", 0),
        ];
        if (tampered) values.Add(Text(@"Software\Microsoft\Windows\CurrentVersion\Run", "evil", @"C:\evil.exe"));
        var user = new SettingsUser("bob", Bob, values) { Files = [wallpaper, theme, lockPicture], Facts = new Dictionary<string, string> { ["scaling"] = "125%" } };
        _h.Payload("appearance", ItemJson.Write(new SettingsPayload("appearance", [user], [], [])));
    }

    [Fact]
    public void Appearance_is_restored_into_the_signed_in_user_s_hive_with_its_files_in_the_paired_profile()
    {
        Appearance();
        var fake = new FakeTargetSystem(Me).PlantValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"));
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);

        Assert.Equal(Wall, TextOf(fake, Desktop, "WallPaper"));
        Assert.Equal(OldPcDrive.JpegBytes, fake.Content(Wall));
        Assert.Equal("10", TextOf(fake, Desktop, "WallpaperStyle"));
        Assert.Equal(TargetValue.DWord(0), fake.GetValue(RegistryRoot.User, Personalize, "AppsUseLightTheme"));
        Assert.Equal(new TargetValue(RegType.Binary, Convert.FromBase64String("mev/AEzC/wA=")), fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette"));
        Assert.Equal(Profile + @"\" + SettingsWrite.SettingsFiles + @"\currenttheme.theme", TextOf(fake, @"Software\Microsoft\Windows\CurrentVersion\Themes", "CurrentTheme"));
        Assert.Null(fake.GetValue(RegistryRoot.User, Desktop, "LogPixels"));                        // scaling: reported only
        Assert.Contains("125%", ran.Action("appearance:bob").Note, StringComparison.Ordinal);
        Assert.Equal([CallerOps.Wallpaper, CallerOps.LockScreen], fake.CallerOperations.Select(o => o.Name));
        Assert.Equal(Wall, fake.CallerOperations[0].Args[0]);
        Assert.DoesNotContain(fake.Writes, w => w.Target.StartsWith("Machine", StringComparison.Ordinal) || w.Target.StartsWith("UserClasses", StringComparison.Ordinal));
    }

    [Fact]
    public void Undo_brings_back_the_new_PC_s_appearance_byte_for_byte()
    {
        Appearance();
        var fake = new FakeTargetSystem(Me).PlantValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"));
        var before = fake.Snapshot();
        var ran = _h.Run(fake);
        Assert.True(_h.Undo(ran, fake).Complete);
        Assert.Empty(before.Diff(fake.Snapshot()));
    }

    [Fact]
    public void When_PCPorter_runs_as_another_account_the_same_values_go_to_the_signed_in_user_and_nothing_acts_as_the_caller()
    {
        Appearance();
        var fake = new FakeTargetSystem(Me, callerIsUser: false);
        var ran = _h.Run(fake);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(Wall, TextOf(fake, Desktop, "WallPaper"));
        Assert.Empty(fake.CallerOperations);
        Assert.DoesNotContain(fake.Operations, o => o.Kind == TargetOpKind.ActsAsCaller);
        var note = ran.Action("appearance:bob").Note!;
        Assert.Contains("next time you sign in", note, StringComparison.Ordinal);
        Assert.Contains("Lock screen", note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_outside_the_group_from_a_tampered_backup_is_left_alone()
    {
        Appearance(tampered: true);
        var fake = new FakeTargetSystem(Me);
        var ran = _h.Run(fake);
        Assert.Null(fake.GetValue(RegistryRoot.User, @"Software\Microsoft\Windows\CurrentVersion\Run", "evil"));
        Assert.Contains("not part of this group", ran.Action("appearance:bob").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wallpaper_file_that_changed_in_the_backup_is_not_used()
    {
        Appearance();
        _h.Backup.AddStored(@"settings\appearance\bob\wallpaper.jpg", [0x4D, 0x5A, 1, 2]);           // replaced after the backup
        var fake = new FakeTargetSystem(Me).PlantValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"));
        var ran = _h.Run(fake);
        Assert.Equal(@"C:\Windows\Web\img0.jpg", TextOf(fake, Desktop, "WallPaper"));
        Assert.Null(fake.Content(Wall));
        Assert.Contains("not the file that was saved", ran.Action("appearance:bob").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_account_s_settings_wait_for_Finish_my_move()
    {
        Appearance();
        _h.Backup.AddFile(@"users\bob\Documents\a.txt", [1]);
        _h.Backup.AddUser("S-1-5-21-9-9-9-1002", "ann").AddFile(@"users\ann\Documents\big.bin", new byte[100]);          // ann is the main user now
        var fake = new FakeTargetSystem(Me);
        var accounts = new[] { new NewPcAccount(Me, "dennis", Profile), new NewPcAccount("S-1-5-21-1-2-3-1002", "bob", @"C:\Users\bob") };
        var step = new SettingsItem().Preview(_h.Context(fake, accounts), default).Single(a => a.Key == "appearance:bob");
        Assert.True(step is { Locked: true, Selected: false });
        var ran = _h.Run(fake, pick: a => a.Key == "appearance:bob", accounts: accounts);
        Assert.Contains("Finish my move", ran.Action("appearance:bob").Note, StringComparison.Ordinal);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public void On_the_redirected_target_appearance_lands_in_the_private_hive_and_undo_leaves_it_as_before()
    {
        Appearance();
        using var real = RealTargetSystem.Redirected(Path.Combine(_h.Folder, "pc"), Me);
        var before = real.SnapshotLines();
        var ran = _h.Run(real);
        Assert.Equal(0, ran.Result.Failed);
        Assert.Equal(Wall, TextOf(real, Desktop, "WallPaper"));
        Assert.Equal(OldPcDrive.JpegBytes, File.ReadAllBytes(Path.Combine(_h.Folder, "pc", "files", "C", Wall[3..])));
        Assert.Equal(2, real.CallerOperations.Count);
        Assert.True(_h.Undo(ran, real).Complete);
        Assert.Equal(before, real.SnapshotLines());
    }

    [Fact]
    public void Caller_operations_take_full_local_paths_only() =>
        Assert.Throws<TargetRefusedException>(() => CallerOps.SetWallpaper(@"\\server\share\wall.jpg"));
}
