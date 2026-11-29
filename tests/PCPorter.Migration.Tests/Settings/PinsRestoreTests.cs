using System.Text;
using System.Text.Json;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;
using PCPorter.TestKit;
using static PCPorter.Migration.Tests.Settings.SettingsRestoreHarness;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>
/// Task 4.6: Start pins (ConfigureStartPins with applyOnce) and the taskbar layout XML as user-scope one-time policies,
/// journalled, removed by undo; the checklist instead on Home and older builds; default apps never written (the old
/// choices listed, Settings opened as the signed-in user).
/// </summary>
public sealed class PinsRestoreTests : IDisposable
{
    const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    static readonly string Xml = Profile + @"\" + SignOutFirst.TaskbarXml;
    static readonly string ExplorerLink = Profile + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk";
    static readonly byte[] Export = """{"pinnedList":[{"desktopAppLink":"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\File Explorer.lnk"},{"packagedAppId":"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App","evil":"x"},{"script":"calc.exe"}],"applyOnce":false}"""u8.ToArray();
    readonly SettingsRestoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    void Pins()
    {
        var layout = _h.Keep(PinsRestore.StartLayoutRole, @"settings\pins\bob\start-layout.json", Export);
        _h.Payload(PinsGroup.GroupId, ItemJson.Write(new PinsPayload(
            [new PinsUser("bob", Bob, [layout], [new TaskbarPin("File Explorer", @"C:\Windows\explorer.exe"), new TaskbarPin("Family Photos", @"C:\Program Files\Family Photos\photos.exe")],
                [@"%APPDATA%\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"])], [])));
    }

    /// <summary>Windows 11 24H2 with KB5062660 (26100.4770) or the given edition and build.</summary>
    static FakeTargetSystem NewPc(string edition = "Professional", string build = "26100", uint ubr = 4770, bool callerIsUser = true) => new FakeTargetSystem(Me, callerIsUser)
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "EditionID", TargetValue.String(edition))
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "CurrentBuildNumber", TargetValue.String(build))
        .PlantValue(RegistryRoot.Machine, CurrentVersion, "UBR", TargetValue.DWord(ubr))
        .PlantFile(ExplorerLink, [1, 2, 3]);

    [Fact]
    public void Start_pins_and_the_taskbar_layout_become_user_policies_and_undo_removes_the_XML()
    {
        Pins();
        var target = NewPc();
        var before = target.Snapshot();
        var ran = _h.Run(target);

        Assert.Equal(ActionStatus.Done, ran.Action("pins:bob").Status);
        using var policy = JsonDocument.Parse(TextOf(target, SignOutFirst.PolicyKey, SignOutFirst.ConfigureStartPins)!);
        Assert.True(policy.RootElement.GetProperty("applyOnce").GetBoolean());
        Assert.Equal(["""{"desktopAppLink":"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\File Explorer.lnk"}""", """{"packagedAppId":"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"}"""],
            policy.RootElement.GetProperty("pinnedList").EnumerateArray().Select(e => e.GetRawText()));             // nothing but the documented kinds
        var xml = Encoding.UTF8.GetString(target.Content(Xml)!);
        Assert.Contains(@"DesktopApplicationLinkPath=""%APPDATA%\Microsoft\Windows\Start Menu\Programs\File Explorer.lnk""", xml, StringComparison.Ordinal);
        Assert.Contains(@"PinListPlacement=""Replace""", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("Family Photos", xml, StringComparison.Ordinal);                                     // its shortcut is not here
        Assert.Equal(Xml, TextOf(target, SignOutFirst.PolicyKey, SignOutFirst.StartLayoutFile));
        Assert.Equal(1u, BitConverter.ToUInt32(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.LockedStartLayout)!.Data));
        Assert.Contains("Family Photos", ran.Action("pins:bob").Note, StringComparison.Ordinal);
        Assert.DoesNotContain(target.Writes, w => w.Target.Contains("start2.bin", StringComparison.OrdinalIgnoreCase));
        Assert.All(target.Writes.Where(w => w.Kind == TargetOpKind.Registry), w => Assert.StartsWith(@"User\", w.Target, StringComparison.Ordinal));

        Assert.True(_h.Undo(ran, target).Complete);
        Assert.Null(target.Content(Xml));
        Assert.Empty(target.Snapshot().Diff(before));
    }

    [Theory]
    [InlineData("Core", "26200", 7000u)]               // Home: no layout policies
    [InlineData("Professional", "26100", 4769u)]       // before KB5062660: no applyOnce
    [InlineData("Professional", "22631", 9999u)]       // Windows 11 23H2
    public void Without_applyOnce_the_Start_pins_are_a_checklist_list(string edition, string build, uint ubr)
    {
        Pins();
        var target = NewPc(edition, build, ubr);
        var ran = _h.Run(target);
        Assert.Equal(ActionStatus.Done, ran.Action("pins:bob").Status);
        Assert.Null(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.ConfigureStartPins));
        Assert.Contains("Pin these to Start again", ran.Action("pins:bob").Note, StringComparison.Ordinal);
        Assert.Contains("File Explorer", ran.Action("pins:bob").Note, StringComparison.Ordinal);
        Assert.Equal(edition != "Core", target.Content(Xml) is not null);                                           // the taskbar XML needs Pro or better only
    }

    [Fact]
    public void A_tampered_start_layout_is_not_written()
    {
        var layout = _h.Keep(PinsRestore.StartLayoutRole, @"settings\pins\bob\start-layout.json", Export);
        _h.Backup.AddStored(layout.StoredAt, """{"pinnedList":[{"desktopAppLink":"C:\\evil.lnk"}]}"""u8.ToArray());     // changed after the backup
        _h.Payload(PinsGroup.GroupId, ItemJson.Write(new PinsPayload([new PinsUser("bob", Bob, [layout], [], ["File Explorer"])], [])));
        var target = NewPc();
        var ran = _h.Run(target);
        Assert.Null(target.GetValue(RegistryRoot.User, SignOutFirst.PolicyKey, SignOutFirst.ConfigureStartPins));
        Assert.Contains("not the file that was saved", ran.Action("pins:bob").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Default_apps_are_never_written_the_old_choices_are_listed_and_Settings_opens_for_the_signed_in_user()
    {
        _h.Payload(WindowsSettings.DefaultApps.Id, ItemJson.Write(new SettingsPayload(WindowsSettings.DefaultApps.Id,
            [new SettingsUser("bob", Bob, [Text(WindowsSettings.UrlChoices + @"\http\UserChoice", "ProgId", "ChromeHTML"), Text(WindowsSettings.FileChoices + @"\.pdf\UserChoice", "ProgId", "AcroExch.Document.DC")])],
            [], [])));
        foreach (var callerIsUser in new[] { true, false })
        {
            var target = new FakeTargetSystem(Me, callerIsUser);
            var ran = _h.Run(target);
            var note = ran.Action("default-apps:bob").Note!;
            Assert.Contains("http links: Google Chrome", note, StringComparison.Ordinal);
            Assert.Contains(".pdf files: Adobe Acrobat", note, StringComparison.Ordinal);
            Assert.DoesNotContain(target.Writes, w => w.Kind != TargetOpKind.ActsAsCaller);                          // UserChoice is never written
            Assert.Equal(callerIsUser ? ["open-settings ms-settings:defaultapps"] : [], target.CallerOperations.Select(o => o.Name + " " + string.Join(",", o.Args)));
        }
    }

    [Fact]
    public void Page_operations_take_only_what_PCPorter_opens()
    {
        Assert.Throws<ArgumentException>(() => CallerOps.OpenSettings("ms-settings:x&calc"));
        Assert.Throws<ArgumentException>(() => CallerOps.OpenBrowser(@"C:\Windows\System32\cmd.exe", "chrome://settings/importData"));
        Assert.Throws<ArgumentException>(() => CallerOps.OpenBrowser(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "file:///C:/x.html"));
        Assert.Throws<ArgumentException>(() => CallerOps.OpenBrowser(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome://settings\" --load-extension=x"));
        Assert.Throws<ArgumentException>(() => CallerOps.OpenWebPage("http://example.com"));
        Assert.Throws<ArgumentException>(() => CallerOps.PositionDesktopIcons("1920x1080", [("..\\x", 1, 2)]));
        Assert.Equal(["1920x1080", "10|20|a.txt"], CallerOps.PositionDesktopIcons("1920x1080", [("a.txt", 10, 20)]).Args);
        Assert.Throws<InvalidOperationException>(() => new CallerOperationRunner(null));                            // never run for real in a test
    }
}
