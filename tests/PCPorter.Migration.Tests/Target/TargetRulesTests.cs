using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Target;

/// <summary>Hard rule 10 and spike 0.8: registry paths are relative to a root, machine writes only at the allowlist.</summary>
public sealed class TargetRulesTests
{
    [Fact]
    public void The_machine_allowlist_is_exactly_the_set_in_hard_rule_10()
    {
        Assert.Equal(
        [
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore",
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts",
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment",
            @"SOFTWARE\Policies\Microsoft\Windows\Explorer",
        ], TargetRules.MachineKeys);
    }

    [Theory]
    [InlineData("S-1-5-21-3623811015-3361044348-30300820-1013", true)]      // a local or Microsoft account
    [InlineData("S-1-12-1-1111111111-2222222222-3333333333-4444444444", true)] // an Entra ID (work or school) account
    [InlineData("S-1-5-18", false)]                                          // SYSTEM
    [InlineData("S-1-5-21-1-2-3-1001_Classes", false)]
    [InlineData(@"S-1-5-21-1-2-3-1001\..\x", false)]
    [InlineData("S-1-12-1", false)]
    [InlineData("", false)]
    public void Only_a_person_s_account_id_names_the_user_to_restore_for(string sid, bool expected) =>
        Assert.Equal(expected, RealTargetSystem.IsUserSid(sid));

    [Theory]
    [InlineData(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore")]
    [InlineData(@"software\microsoft\windows nt\currentversion\fonts")]
    [InlineData(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment")]
    public void Allowlisted_machine_keys_can_be_written(string key)
    {
        var t = new FakeTargetSystem();
        t.SetValue(RegistryRoot.Machine, key, "x", TargetValue.DWord(0));
        Assert.Equal(TargetValue.DWord(0), t.GetValue(RegistryRoot.Machine, key, "x"));
    }

    [Theory]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestoreX")]
    [InlineData(@"SYSTEM\CurrentControlSet\Services\Evil")]
    public void Other_machine_keys_are_refused_for_writes_but_can_be_read(string key)
    {
        var t = new FakeTargetSystem();
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.Machine, key, "x", TargetValue.DWord(1)));
        Assert.Throws<TargetRefusedException>(() => t.DeleteKey(RegistryRoot.Machine, key));
        Assert.Null(t.GetValue(RegistryRoot.Machine, key, "x"));
        t.SetValue(RegistryRoot.User, @"Software\Contoso", "x", TargetValue.DWord(1));       // the user's own hive: any key
    }

    [Theory]
    [InlineData(@"HKEY_USERS\S-1-5-21-1\Software\x")]
    [InlineData(@"HKCU\Software\x")]
    [InlineData(@"\Software\x")]
    [InlineData(@"Software\..\..\x")]
    [InlineData(@"Software\\x")]
    [InlineData("Software/x")]
    [InlineData("")]
    public void Absolute_or_climbing_registry_paths_are_refused(string key) =>
        Assert.Throws<TargetRefusedException>(() => new FakeTargetSystem().SetValue(RegistryRoot.User, key, "v", TargetValue.DWord(1)));

    [Theory]
    [InlineData(@"\\server\share\a.txt")]
    [InlineData(@"\\?\C:\a.txt")]
    [InlineData(@"C:\Users\..\Windows\a.txt")]
    [InlineData(@"relative\a.txt")]
    [InlineData(@"C:\a.txt:stream")]
    public void Non_local_or_climbing_file_paths_are_refused(string path) =>
        Assert.Throws<TargetRefusedException>(() => new FakeTargetSystem().WriteFile(path, new MemoryStream([1])));
}
