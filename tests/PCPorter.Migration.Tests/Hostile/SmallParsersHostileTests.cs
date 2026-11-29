using System.Reflection;
using System.Text;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: the smaller parsers of backup and old-drive data: the Start layout export (backup and restore side), a
/// scheduled task's XML the restore disables, the "facts" HOW_TO_RESTORE lists, and UserAssist's keys. Each returns
/// "not one" (null, nothing) for anything it does not know, never throws, and stays bounded.
/// </summary>
public sealed class SmallParsersHostileTests
{
    const string Layout = """{"pinnedList":[{"desktopAppLink":"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\App.lnk"},{"packagedAppId":"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"}]}""";

    static IEnumerable<byte[]> HostileJson(string good) =>
        Bounded.Truncations(good).Select(Encoding.UTF8.GetBytes).Concat(Bounded.Garbage(seed: 11)).Concat(new[]
        {
            "{\"pinnedList\": {}}", "{\"pinnedList\": [null, 5, [], {\"desktopAppLink\": 5}, {\"packagedAppId\": \"\"}]}", "[]", "null",
            new string('[', 100_000), "{\"pinnedList\": [" + string.Join(",", Enumerable.Repeat("{\"packagedAppId\": \"a\"}", 50_000)) + "]}",
            "{\"pinnedList\": [{\"packagedAppId\": \"" + new string('a', 1_000_000) + "\"}]}",
        }.Select(Encoding.UTF8.GetBytes));

    [Fact]
    public void Start_layout_exports_are_read_or_refused_never_thrown()
    {
        Assert.Equal(2, PinsGroup.Pins(Encoding.UTF8.GetBytes(Layout))!.Count);
        Assert.NotNull(PinsRestore.Policy(Encoding.UTF8.GetBytes(Layout)));
        Bounded.Each(HostileJson(Layout), b => PinsGroup.Pins(b), 16 * Bounded.MB);
        Bounded.Each(HostileJson(Layout), b => PinsRestore.Policy(b), 16 * Bounded.MB);
        Assert.Null(PinsRestore.Policy(Encoding.UTF8.GetBytes("{\"pinnedList\": [{\"packagedAppId\": \"a\\u0001b\"}]}")));
    }

    static readonly MethodInfo Disabled = typeof(StartupRestore).GetMethod("Disabled", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void A_task_XML_from_the_backup_is_disabled_or_refused_never_thrown()
    {
        string? Run(string xml) => (string?)Disabled.Invoke(null, [xml]);
        const string Task = "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Settings><Enabled>true</Enabled></Settings></Task>";
        Assert.Contains("<Enabled>false</Enabled>", Run(Task));
        var cases = Bounded.Truncations(Task).Concat(Bounded.Garbage(seed: 12).Select(b => Encoding.Latin1.GetString(b))).Concat(
        [
            "<!DOCTYPE lol [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\"><!ENTITY c \"&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;\">]><Task>&c;</Task>",
            "<!DOCTYPE x SYSTEM \"file:///C:/Windows/win.ini\"><Task/>",
            "<Task>" + string.Concat(Enumerable.Repeat("<a>", 50_000)) + string.Concat(Enumerable.Repeat("</a>", 50_000)) + "</Task>",
            "<Task><Settings>" + new string('x', 4_000_000) + "</Settings></Task>",
            "<NotATask/>", "", "<Task xmlns=\"x\"><Settings/><Settings/></Task>",
        ]);
        Bounded.Each(cases, xml =>
        {
            try { Run(xml); }
            catch (TargetInvocationException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException!); }
        }, 64 * Bounded.MB);
    }

    static readonly MethodInfo WithoutKey = typeof(Migration.Items.SecretsItem).GetMethod("WithoutKey", BindingFlags.NonPublic | BindingFlags.Static)!;
    static readonly MethodInfo Wlan = typeof(Migration.Items.SecretsItem).GetMethod("Wlan", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void A_WLAN_profile_from_the_old_drive_is_cleaned_or_refused_within_bounds()
    {
        const string Profile = "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><name>Home</name><MSM><security>"
            + "<authEncryption><authentication>WPA2PSK</authentication></authEncryption><sharedKey><keyMaterial>01000000D08C</keyMaterial></sharedKey></security></MSM></WLANProfile>";
        var clean = (byte[]?)WithoutKey.Invoke(null, [Encoding.UTF8.GetBytes(Profile)]);
        Assert.DoesNotContain("keyMaterial", Encoding.UTF8.GetString(clean!));
        var deep = "<WLANProfile><name>Home</name>" + string.Concat(Enumerable.Repeat("<a>", 100_000)) + "<sharedKey/>" + string.Concat(Enumerable.Repeat("</a>", 100_000)) + "</WLANProfile>";
        var cases = Bounded.Truncations(Profile).Concat([deep, "<!DOCTYPE x [<!ENTITY a \"b\">]><WLANProfile>&a;</WLANProfile>", "", "garbage"]).Select(Encoding.UTF8.GetBytes);
        Bounded.Each(cases, b =>
        {
            try { WithoutKey.Invoke(null, [b]); Wlan.Invoke(null, [b]); }
            catch (TargetInvocationException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException!); }
        }, 16 * Bounded.MB);
        Assert.Null(WithoutKey.Invoke(null, [Encoding.UTF8.GetBytes(deep)]));
    }

    static readonly MethodInfo Facts = typeof(ManualRestore).GetMethod("Facts", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void Settings_facts_for_HOW_TO_RESTORE_are_listed_or_skipped_never_thrown()
    {
        List<string> Run(string? json) => ((IEnumerable<string>)Facts.Invoke(null, [json])!).ToList();
        const string Good = """{"facts":{"themeName":"Dark"},"users":[{"user":"bob","facts":{"pointerScheme":"Windows Black"}}]}""";
        Assert.Equal(2, Run(Good).Count);
        var cases = Bounded.Truncations(Good).Concat(Bounded.Garbage(seed: 13).Select(b => Encoding.Latin1.GetString(b))).Concat(
        [
            "{\"facts\": []}", "{\"users\": {}}", "{\"users\": [null, 5, {\"facts\": 5}, {\"user\": 5, \"facts\": {\"a\": 1}}]}", new string('[', 100_000),
            "{\"facts\": {" + string.Join(",", Enumerable.Range(0, 50_000).Select(i => $"\"k{i}\": \"v\"")) + "}}",
        ]);
        Bounded.Each(cases, json => Run(json), 32 * Bounded.MB);
        Assert.True(Run("{\"facts\": {" + string.Join(",", Enumerable.Range(0, 50_000).Select(i => $"\"k{i}\": \"v\"")) + "}}").Count <= 40);
    }

    [Fact]
    public void UserAssist_reads_a_bounded_number_of_keys_and_skips_values_of_other_types()
    {
        const string Root = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";
        var spec = RegSpec.Root();
        for (int i = 0; i < 200; i++)
            spec.Key($@"{Root}\{{{Guid.NewGuid()}}}\Count", k => k.Bin(UserAssist.Rot13($@"C:\App{i}.exe"), new byte[72]));
        spec.Key($@"{Root}\{{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}}\Count", k => k.Str(UserAssist.Rot13(@"C:\Text.exe"), "not binary"));
        IReadOnlyList<UserAssistEntry> read = [];
        Bounded.Allows(() => read = UserAssist.Read(spec.ToFake(), "C:", null), 16 * Bounded.MB);
        Assert.InRange(read.Count, 1, 64);                                    // only the first 64 GUID keys are read
        Assert.DoesNotContain(read, e => e.Name == @"C:\Text.exe");
    }
}
