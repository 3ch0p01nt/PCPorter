using PCPorter.Core.Drives;

namespace PCPorter.Core.Tests.Drives;

public class SaveDrivesTests
{
    static SaveDrive Drive(string root, long freeGb = 100, bool usb = false, bool removable = false, bool windows = false, string? label = null) =>
        new(root, label, freeGb * 1024L * 1024 * 1024, usb, removable, windows);

    [Fact]
    public void A_usb_hard_drive_reported_as_fixed_is_suggested_first_and_the_pcs_own_drives_never()
    {
        var ranked = SaveDrives.Rank(
        [
            Drive(@"C:\", 400),                            // Windows runs from here: about to be reset
            Drive(@"D:\", 900),                            // a second internal disk
            Drive(@"E:\", 20, removable: true, usb: true), // a USB stick
            Drive(@"F:\", 800, usb: true, label: "Backup"),// a USB hard drive: Windows says "Fixed"
            Drive(@"G:\", 300, usb: true, windows: true),  // the old PC's drive in a USB adapter
        ], @"C:\");
        Assert.Equal([@"F:\", @"E:\", @"D:\"], ranked.Select(d => d.Root));
    }

    [Fact]
    public void A_full_drive_is_listed_last_and_never_suggested_first()
    {
        var full = new SaveDrive(@"F:\", "Backup", 20L * 1024 * 1024, Usb: true, Removable: false, HoldsWindows: false);   // 20 MB free
        var ranked = SaveDrives.Rank([full, Drive(@"D:\", 900)], @"C:\");
        Assert.Equal([@"D:\", @"F:\"], ranked.Select(d => d.Root));
    }

    [Theory]
    [InlineData(@"C:\PCPorterCases", true)]
    [InlineData(@"c:\", true)]
    [InlineData(@"E:\Backup", false)]
    [InlineData(@"relative\path", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_warning_shows_only_for_a_folder_on_the_system_drive(string? folder, bool warn) =>
        Assert.Equal(warn, SaveDrives.IsOnSystemDrive(folder, @"C:\"));

    [Fact]
    public void A_subst_letter_of_the_system_drive_still_warns()
    {
        string? Dos(string letter) => letter switch { "S:" => @"\??\C:\Users\bob\Saves", "T:" => @"\??\S:\deeper", "E:" => @"\Device\HarddiskVolume7", _ => null };
        Assert.True(SaveDrives.IsOnSystemDrive(@"S:\Cases", @"C:\", Dos));
        Assert.True(SaveDrives.IsOnSystemDrive(@"T:\Cases", @"C:\", Dos));       // subst of a subst
        Assert.False(SaveDrives.IsOnSystemDrive(@"E:\Cases", @"C:\", Dos));
    }

    [Fact]
    public void The_warning_says_what_happens_and_what_to_do() =>
        Assert.Equal("Results saved on this PC are lost when it is reset: save to your backup drive.", SaveDrives.SystemDriveWarning);

    [Fact]
    public void A_drive_in_the_list_shows_its_label_kind_and_free_space()
    {
        Assert.Equal(@"F:\ Backup (USB drive, 812 GB free)", Drive(@"F:\", 812, usb: true, label: "Backup").ToString());
        Assert.Equal(@"D:\ (drive, 4.5 GB free)", new SaveDrive(@"D:\", "", 4_831_838_208, false, false, false).ToString());
        Assert.Equal(@"E:\ (removable drive, 700 MB free)", new SaveDrive(@"E:\", null, 700L * 1024 * 1024, false, true, false).ToString());
    }

    // Small sizes (a fixture backup, a few settings files) never show as "0 MB" (task 6.5).
    [Theory]
    [InlineData(0L, "0 bytes")]
    [InlineData(1L, "1 byte")]
    [InlineData(300L, "300 bytes")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1025L, "2 KB")]
    [InlineData(1024L * 1024 - 1, "1024 KB")]
    [InlineData(1024L * 1024, "1 MB")]
    [InlineData(5L * 1024 * 1024 + 1, "5 MB")]
    public void Small_sizes_say_bytes_or_KB(long bytes, string shown) => Assert.Equal(shown, SaveDrive.Size(bytes));

    [Fact]
    public void The_live_drive_finder_never_lists_the_system_drive()
    {
        var found = SaveDrives.Find();
        Assert.DoesNotContain(found, d => string.Equals(d.Root, SaveDrives.SystemRoot, StringComparison.OrdinalIgnoreCase));
    }
}
