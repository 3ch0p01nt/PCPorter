using PCPorter.Collectors.Apps;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Apps;

/// <summary>Task 2.4: UserAssist last-used parser (ROT13, counts, FILETIME, v5 and v3) and "apps you no longer use".</summary>
public sealed class UserAssistTests
{
    const string ExeCounts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}\Count";
    static readonly DateTime Jan2024 = new(2024, 1, 15, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void Rot13_turns_only_ascii_letters()
    {
        Assert.Equal(@"C:\Program Files\7-Zip\7zFM.exe", UserAssist.Rot13(@"P:\Cebtenz Svyrf\7-Mvc\7mSZ.rkr"));
        Assert.Equal("Résumé 履歴書 {123}", UserAssist.Rot13(UserAssist.Rot13("Résumé 履歴書 {123}")));
    }

    [Fact]
    public void Version_5_values_give_the_path_the_run_count_and_the_last_run_with_known_folders_expanded()
    {
        var hive = RegSpec.Root().Key(ExeCounts, k => k
            .Bin(OldPcDrive.Rot13(@"{6D809377-6AF0-444B-8957-A3773F02200E}\7-Zip\7zFM.exe"), OldPcDrive.UserAssistV5(12, Jan2024))
            .Bin(OldPcDrive.Rot13(@"{5CD7AEE2-2219-4A67-B85D-6C9CE15660CB}\Microsoft VS Code\Code.exe"), OldPcDrive.UserAssistV5(40, Jan2024.AddDays(300)))
            .Bin(OldPcDrive.Rot13("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"), OldPcDrive.UserAssistV5(2, Jan2024))
            .Bin(OldPcDrive.Rot13("UEME_CTLSESSION"), new byte[1612])
            .Bin(OldPcDrive.Rot13("UEME_CTLCUACount:ctor"), new byte[16]));
        var entries = UserAssist.Read(hive.ToFake(), "C:", @"C:\Users\bob").ToDictionary(e => e.Name);

        Assert.Equal(3, entries.Count);
        var zip = entries[@"C:\Program Files\7-Zip\7zFM.exe"];
        Assert.Equal((@"C:\Program Files\7-Zip\7zFM.exe", 12, new DateTimeOffset(Jan2024)), (zip.Path, zip.RunCount, zip.LastRun));
        Assert.Equal(40, entries[@"C:\Users\bob\AppData\Local\Programs\Microsoft VS Code\Code.exe"].RunCount);
        Assert.Null(entries["Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"].Path);           // an app id, not a file
    }

    [Fact]
    public void Version_3_values_count_from_five()
    {
        var data = new byte[16];
        BitConverter.GetBytes(7u).CopyTo(data, 4);
        BitConverter.GetBytes(Jan2024.ToFileTimeUtc()).CopyTo(data, 8);
        var e = UserAssist.Parse(OldPcDrive.Rot13(@"C:\old\app.exe"), data, "C:", null)!;
        Assert.Equal((2, new DateTimeOffset(Jan2024)), (e.RunCount, e.LastRun));
    }

    [Fact]
    public void Hostile_values_never_throw_or_hang()
    {
        var rng = new Random(42);
        for (int i = 0; i < 5000; i++)
        {
            var data = new byte[rng.Next(0, 200)];
            rng.NextBytes(data);
            var name = new string(Enumerable.Range(0, rng.Next(0, 60)).Select(_ => (char)rng.Next(0, 0xFFFF)).ToArray());
            UserAssist.Parse(name, data, "C:", rng.Next(2) == 0 ? null : @"C:\Users\x");
            UserAssist.Parse("{" + name, data, "C:", null);
        }
        var maxTime = OldPcDrive.UserAssistV5(uint.MaxValue, DateTime.UtcNow);
        BitConverter.GetBytes(long.MaxValue).CopyTo(maxTime, 60);
        var e = UserAssist.Parse("x", maxTime, "C:", null)!;
        Assert.Null(e.LastRun);                                     // beyond year 9999: unknown, not an exception
        Assert.Equal(int.MaxValue, e.RunCount);
        BitConverter.GetBytes(-5L).CopyTo(maxTime, 60);
        Assert.Null(UserAssist.Parse("x", maxTime, "C:", null)!.LastRun);
        Assert.Null(UserAssist.Parse("x", new byte[40], "C:", null));                        // unknown layout
        Assert.Equal("{6D809377-6AF0-444B-8957-A3773F02200E", UserAssist.Parse(OldPcDrive.Rot13("{6D809377-6AF0-444B-8957-A3773F02200E"), new byte[72], "C:", null)!.Name);

        var many = RegSpec.Root().Key(ExeCounts, k =>
        {
            for (int i = 0; i < UserAssist.MaxEntries + 500; i++) k.Bin("n" + i, new byte[72]);
            k.Bin(new string('a', 5000), new byte[72]);
        });
        Assert.Equal(UserAssist.MaxEntries, UserAssist.Read(many.ToFake(), "C:", null).Count);
        Assert.Empty(UserAssist.Read(null, "C:", null));
        Assert.Empty(UserAssist.Read(RegSpec.Root().ToFake(), "C:", null));
    }

    static InstalledApp App(string name, string? location, string? uninstall = null) =>
        InstalledApp.Create(name, "1", "Maker", "x64", "Machine", AppKind.Win32, "reg:" + name, location) with
        {
            WingetId = "Maker." + name, WingetSource = "winget", MatchMethod = "ProductCode", UninstallString = uninstall,
        };

    [Fact]
    public void Apps_last_run_over_a_year_ago_are_unticked_and_unknown_ones_are_left_alone()
    {
        var now = new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        UserAssistEntry Run(string path, int count, DateTimeOffset when) => new(path, path, count, when);
        var usage = new[]
        {
            Run(@"C:\Program Files\Old\old.exe", 3, now.AddMonths(-13)),
            Run(@"C:\Program Files\Fresh\fresh.exe", 5, now.AddMonths(-11)),
            Run(@"C:\Program Files\Fresh\helper.exe", 2, now.AddMonths(-20)),
            Run(@"C:\Program Files\Uninst\app.exe", 1, now.AddYears(-3)),
            Run(@"C:\Program Files\Other.exe", 9, now.AddYears(-3)),
        };
        var plan = AppsItem.Plan(
        [
            App("Old", @"C:\Program Files\Old"), App("Fresh", @"C:\Program Files\Fresh\"), App("Uninst", null, @"""C:\Program Files\Uninst\unins000.exe"" /S"),
            App("Never", @"C:\Program Files\Never"), App("Wide", @"C:\Program Files"),
        ], usage, now).ToDictionary(a => a.Name);

        Assert.Equal((true, false, 3), (plan["Old"].NotUsedInAYear, plan["Old"].Selected, plan["Old"].RunCount));
        Assert.Contains("Not used on the old PC since", plan["Old"].Reason);
        Assert.Equal((false, true, 7, now.AddMonths(-11)), (plan["Fresh"].NotUsedInAYear, plan["Fresh"].Selected, plan["Fresh"].RunCount, plan["Fresh"].LastUsed));
        Assert.True(plan["Uninst"].NotUsedInAYear);                         // found through its uninstaller's folder
        Assert.Equal((null, true), (plan["Never"].NotUsedInAYear, plan["Never"].Selected));
        Assert.Null(plan["Wide"].LastUsed);                                 // C:\Program Files is not one app's folder
    }
}
