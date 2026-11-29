using PCPorter.Collectors.Sources;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Target;

/// <summary>
/// What every <see cref="ITargetSystem"/> does (task 3.1): the in-memory fake and the real target redirected to a temp
/// folder and private hives pass the same tests, so items tested on the fake behave the same on Windows.
/// </summary>
public abstract class TargetSystemContractTests : IDisposable
{
    protected const string Sid = "S-1-5-21-9999-8888-7777-1001";
    const string Desktop = @"Control Panel\Desktop";
    const string Doc = @"C:\Users\bob\Documents\letter.txt";

    /// <summary>A new, empty target; <see cref="Operations"/> lists its calls.</summary>
    protected abstract ITargetSystem Create(bool callerIsUser = true);
    protected abstract IReadOnlyList<TargetOperation> Operations { get; }
    /// <summary>The caller operations the target took (neither target runs them).</summary>
    protected abstract IReadOnlyList<CallerOperation> CallerOperations { get; }
    public virtual void Dispose() { }

    static TargetValue Multi(params string[] items) => new(RegType.MultiString, RegValueDecoder.EncodeMulti(items));

    public static TheoryData<RegistryRoot, string> Roots => new()
    {
        { RegistryRoot.User, Desktop },
        { RegistryRoot.UserClasses, @"Local Settings\Software\Microsoft\Windows\Shell" },
        { RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore" },
    };

    [Theory, MemberData(nameof(Roots))]
    public void Values_of_every_type_round_trip_on_every_root(RegistryRoot root, string key)
    {
        var t = Create();
        var values = new Dictionary<string, TargetValue>
        {
            ["Text"] = TargetValue.String(@"C:\Windows\Web\img0.jpg"),
            ["Expand"] = new(RegType.ExpandString, RegValueDecoder.EncodeString(@"%USERPROFILE%\Pictures")),
            ["Number"] = TargetValue.DWord(0xDEADBEEF),
            ["Big"] = new(RegType.QWord, RegValueDecoder.EncodeQWord(0x1_0000_0002UL)),
            ["List"] = Multi("a", "", "b"),
            ["Blob"] = new(RegType.Binary, [1, 2, 3, 0]),
            ["Nothing"] = new(RegType.None, [9]),
            ["Empty"] = new(RegType.Binary, []),
            [""] = TargetValue.String("default value"),
        };
        foreach (var (name, v) in values) t.SetValue(root, key, name, v);
        foreach (var (name, v) in values) Assert.Equal(v, t.GetValue(root, key, name));
    }

    [Fact]
    public void Missing_values_and_keys_read_as_null_and_paths_are_case_insensitive()
    {
        var t = Create();
        Assert.Null(t.GetValue(RegistryRoot.User, Desktop, "WallPaper"));
        Assert.False(t.KeyExists(RegistryRoot.User, Desktop));
        t.SetValue(RegistryRoot.User, Desktop + @"\Colors", "Background", TargetValue.String("0 0 0"));
        Assert.Null(t.GetValue(RegistryRoot.User, Desktop, "WallPaper"));
        Assert.True(t.KeyExists(RegistryRoot.User, Desktop));                     // the parent of a key made
        Assert.True(t.KeyExists(RegistryRoot.User, @"control panel\DESKTOP\colors"));
        Assert.Equal(TargetValue.String("0 0 0"), t.GetValue(RegistryRoot.User, @"CONTROL PANEL\desktop\Colors", "background"));
    }

    [Fact]
    public void The_three_roots_are_separate()
    {
        var t = Create();
        t.SetValue(RegistryRoot.User, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "X", TargetValue.DWord(1));
        Assert.Null(t.GetValue(RegistryRoot.UserClasses, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "X"));
        Assert.Null(t.GetValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "X"));
        Assert.False(t.KeyExists(RegistryRoot.Machine, "SOFTWARE"));
    }

    [Fact]
    public void Deleting_a_value_keeps_the_key_and_deleting_a_key_removes_everything_under_it()
    {
        var t = Create();
        t.SetValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String("a"));
        t.SetValue(RegistryRoot.User, Desktop, "TileWallpaper", TargetValue.DWord(0));
        t.SetValue(RegistryRoot.User, Desktop + @"\Colors", "Background", TargetValue.String("0 0 0"));
        t.DeleteValue(RegistryRoot.User, Desktop, "WallPaper");
        t.DeleteValue(RegistryRoot.User, Desktop, "Missing");                       // nothing to do
        t.DeleteValue(RegistryRoot.User, @"No\Such\Key", "Missing");
        Assert.Null(t.GetValue(RegistryRoot.User, Desktop, "WallPaper"));
        Assert.Equal(TargetValue.DWord(0), t.GetValue(RegistryRoot.User, Desktop, "TileWallpaper"));
        Assert.True(t.KeyExists(RegistryRoot.User, Desktop));

        t.DeleteKey(RegistryRoot.User, Desktop);
        Assert.False(t.KeyExists(RegistryRoot.User, Desktop));
        Assert.False(t.KeyExists(RegistryRoot.User, Desktop + @"\Colors"));
        t.DeleteKey(RegistryRoot.User, Desktop);                                    // already gone: nothing to do
    }

    [Theory]
    [InlineData(@"HKEY_USERS\S-1-5-21-1\Control Panel")]
    [InlineData(@"HKCU\Control Panel")]
    [InlineData(@"\Control Panel")]
    [InlineData(@"Control Panel\..\..\SAM")]
    [InlineData(@"Control Panel\\Desktop")]
    [InlineData(@"Control/Panel")]
    public void Absolute_climbing_and_empty_key_paths_are_refused(string key)
    {
        var t = Create();
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.User, key, "x", TargetValue.DWord(1)));
        Assert.Throws<TargetRefusedException>(() => t.GetValue(RegistryRoot.User, key, "x"));
        Assert.Throws<TargetRefusedException>(() => t.DeleteKey(RegistryRoot.User, key));
    }

    [Fact]
    public void Machine_keys_off_the_allowlist_can_be_read_but_not_changed()
    {
        var t = Create();
        const string Run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        Assert.Null(t.GetValue(RegistryRoot.Machine, Run, "evil"));
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.Machine, Run, "evil", TargetValue.String(@"C:\x.exe")));
        Assert.Throws<TargetRefusedException>(() => t.DeleteValue(RegistryRoot.Machine, Run, "evil"));
        Assert.Throws<TargetRefusedException>(() => t.DeleteKey(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"));
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestoreX", "v", TargetValue.DWord(0)));
        t.SetValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", TargetValue.DWord(0));
        Assert.False(t.KeyExists(RegistryRoot.Machine, Run));
    }

    [Fact]
    public void Value_names_with_control_characters_are_refused() =>
        Assert.Throws<TargetRefusedException>(() => Create().SetValue(RegistryRoot.User, Desktop, "a\nb", TargetValue.DWord(1)));

    [Fact]
    public void Files_are_written_read_replaced_and_deleted_and_their_folders_made()
    {
        var t = Create();
        Assert.False(t.FileExists(Doc));
        Assert.False(t.FolderExists(@"C:\Users\bob\Documents"));
        t.WriteFile(Doc, new MemoryStream([1, 2, 3]));
        Assert.True(t.FileExists(Doc));
        Assert.True(t.FileExists(@"c:\users\BOB\documents\LETTER.txt"));
        Assert.True(t.FolderExists(@"C:\Users\bob\Documents"));
        Assert.False(t.FolderExists(Doc));
        Assert.False(t.FileExists(@"C:\Users\bob\Documents"));
        Assert.Equal([1, 2, 3], Read(t, Doc));

        t.WriteFile(Doc, new MemoryStream([7]));
        Assert.Equal([7], Read(t, Doc));
        t.DeleteFile(Doc);
        t.DeleteFile(Doc);                                                         // already gone
        Assert.False(t.FileExists(Doc));
        Assert.Throws<FileNotFoundException>(() => t.OpenRead(Doc));
    }

    [Fact]
    public void Only_empty_folders_are_deleted()
    {
        var t = Create();
        t.WriteFile(Doc, new MemoryStream([1]));
        Assert.False(t.DeleteEmptyFolder(@"C:\Users\bob\Documents"));
        Assert.False(t.DeleteEmptyFolder(@"C:\Users\bob"));
        Assert.True(t.FileExists(Doc));
        t.DeleteFile(Doc);
        Assert.True(t.DeleteEmptyFolder(@"C:\Users\bob\Documents"));
        Assert.False(t.FolderExists(@"C:\Users\bob\Documents"));
        Assert.True(t.DeleteEmptyFolder(@"C:\Users\bob\Documents"));               // already gone
    }

    [Theory]
    [InlineData(@"\\server\share\x.txt")]
    [InlineData(@"Users\bob\x.txt")]
    [InlineData(@"C:\Users\bob\..\alice\x.txt")]
    [InlineData(@"C:\Users\bob\\x.txt")]
    [InlineData(@"\\?\C:\Users\bob\x.txt")]
    [InlineData(@"C:\Users\bob\x.txt:stream")]
    [InlineData(@"C:/Users/bob/x.txt")]
    public void Non_local_relative_and_climbing_file_paths_are_refused(string path)
    {
        var t = Create();
        Assert.Throws<TargetRefusedException>(() => t.WriteFile(path, new MemoryStream([1])));
        Assert.Throws<TargetRefusedException>(() => t.FileExists(path));
        Assert.Throws<TargetRefusedException>(() => t.DeleteFile(path));
    }

    [Fact]
    public void Caller_operations_are_refused_when_PCPorter_runs_as_another_account()
    {
        var op = new CallerOperation("Add-Printer", [@"\\print\hp"]);
        var other = Create(callerIsUser: false);
        Assert.False(other.CallerIsUser);
        Assert.Throws<InvalidOperationException>(() => other.ActAsCaller(op));
        Assert.Empty(CallerOperations);
        Assert.Equal(TargetOpKind.ActsAsCaller, Assert.Single(Operations, o => o.Writes).Kind);   // the attempt is recorded
    }

    [Fact]
    public void Caller_operations_are_taken_for_the_signed_in_user()
    {
        var t = Create();
        Assert.Equal(Sid, t.UserSid);
        t.ActAsCaller(new CallerOperation("Add-Printer", [@"\\print\hp"]));
        Assert.Equal("Add-Printer", Assert.Single(CallerOperations).Name);
    }

    [Fact]
    public void Every_call_is_recorded_and_only_changes_count_as_writes()
    {
        var t = Create();
        t.GetValue(RegistryRoot.User, Desktop, "WallPaper");
        t.KeyExists(RegistryRoot.User, Desktop);
        t.FileExists(Doc);
        t.FolderExists(@"C:\Users\bob");
        Assert.Equal(4, Operations.Count);
        Assert.DoesNotContain(Operations, o => o.Writes);

        t.SetValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String("a"));
        t.WriteFile(Doc, new MemoryStream([1]));
        t.DeleteValue(RegistryRoot.User, Desktop, "WallPaper");
        t.DeleteKey(RegistryRoot.User, Desktop);
        t.DeleteFile(Doc);
        t.DeleteEmptyFolder(@"C:\Users\bob\Documents");
        Assert.Equal(["set-value", "write", "delete-value", "delete-key", "delete", "delete-folder"], Operations.Where(o => o.Writes).Select(o => o.Verb));
        Assert.Throws<TargetRefusedException>(() => t.WriteFile(@"\\server\x", new MemoryStream()));
        Assert.Equal(7, Operations.Count(o => o.Writes));                          // refused attempts are recorded too
    }

    /// <summary>Gives the current target a fixed drive with this letter.</summary>
    protected abstract void PlantDrive(char letter);

    /// <summary>The creation and last-write times of a file of the current target, as set.</summary>
    protected abstract (DateTime Created, DateTime Modified) TimesOf(string path);

    [Fact]
    public void File_times_are_set_on_a_file_to_the_tick_and_a_missing_file_is_refused()
    {
        var t = Create();
        var created = new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddTicks(1234567);
        var modified = new DateTime(2024, 3, 2, 1, 0, 59, DateTimeKind.Utc).AddTicks(7654321);
        t.WriteFile(Doc, new MemoryStream([1]));
        t.SetFileTimes(Doc, created, modified);
        Assert.Equal((created, modified), TimesOf(Doc));
        Assert.Equal("set-times", Operations.Last(o => o.Writes).Verb);
        Assert.Throws<FileNotFoundException>(() => t.SetFileTimes(@"C:\Users\bob\Documents\none.txt", created, modified));
        Assert.Throws<TargetRefusedException>(() => t.SetFileTimes(Doc, DateTime.Now, modified));
    }

    [Fact]
    public void C_and_planted_drives_exist_and_others_do_not()
    {
        var t = Create();
        Assert.True(t.DriveExists('C'));
        Assert.True(t.DriveExists('c'));
        Assert.False(t.DriveExists('Q'));
        PlantDrive('Q');
        Assert.True(t.DriveExists('q'));
        Assert.Throws<TargetRefusedException>(() => t.DriveExists('1'));
        Assert.All(Operations, o => Assert.False(o.Writes));
        Assert.Contains(Operations, o => o.Verb == "drive-exists");
    }

    protected static byte[] Read(ITargetSystem t, string path)
    {
        using var s = t.OpenRead(path);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

public sealed class FakeTargetContractTests : TargetSystemContractTests
{
    FakeTargetSystem? _target;
    protected override ITargetSystem Create(bool callerIsUser = true) => _target = new FakeTargetSystem(Sid, callerIsUser);
    protected override IReadOnlyList<TargetOperation> Operations => _target!.Operations;
    protected override IReadOnlyList<CallerOperation> CallerOperations => _target!.CallerOperations;
    protected override void PlantDrive(char letter) => _target!.PlantDrive(letter);
    protected override (DateTime Created, DateTime Modified) TimesOf(string path) => _target!.TimesOf(path)!.Value;
}

/// <summary>The real target in test mode: a temp folder and private hives; the same contract, plus what only Windows can show.</summary>
public sealed class RedirectedTargetContractTests : TargetSystemContractTests
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-target");
    readonly List<TargetOperation> _ops = [];
    RealTargetSystem? _target;

    protected override ITargetSystem Create(bool callerIsUser = true)
    {
        _target?.Dispose();
        _ops.Clear();
        return _target = RealTargetSystem.Redirected(Path.Combine(_dir.FullName, "pc"), Sid, callerIsUser, _ops.Add);
    }

    protected override IReadOnlyList<TargetOperation> Operations => _ops;
    protected override IReadOnlyList<CallerOperation> CallerOperations => _target!.CallerOperations;
    /// <summary>A drive of the redirected target is its folder under files\.</summary>
    protected override void PlantDrive(char letter) => Directory.CreateDirectory(Path.Combine(Root, "files", letter.ToString()));

    protected override (DateTime Created, DateTime Modified) TimesOf(string path)
    {
        var real = Path.Combine(Root, "files", path[..1], path[3..]);
        return (File.GetCreationTimeUtc(real), File.GetLastWriteTimeUtc(real));
    }

    public override void Dispose()
    {
        _target?.Dispose();
        TempTree.Remove(_dir.FullName);
    }

    string Root => Path.Combine(_dir.FullName, "pc");

    [Fact]
    public void Files_land_under_the_test_root_and_nowhere_else()
    {
        var t = Create();
        var path = $@"C:\Users\pcporter-test-{Guid.NewGuid():N}\Documents\letter.txt";
        t.WriteFile(path, new MemoryStream([1, 2]));
        Assert.True(((RealTargetSystem)t).IsRedirected);
        Assert.False(File.Exists(path));
        Assert.Equal([1, 2], File.ReadAllBytes(Path.Combine(Root, "files", "C", path[3..])));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Root, "files"), "*.pcporter-partial", SearchOption.AllDirectories));
    }

    [Fact]
    public void Registry_values_live_in_private_hives_in_the_test_root_and_survive_a_reopen()
    {
        var t = Create();
        t.SetValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper", TargetValue.String("kept"));
        t.SetValue(RegistryRoot.UserClasses, @"Local Settings\x", "v", TargetValue.DWord(2));
        Assert.True(File.Exists(Path.Combine(Root, "registry", "user.hiv")));
        Assert.True(File.Exists(Path.Combine(Root, "registry", "classes.hiv")));
        Assert.True(File.Exists(Path.Combine(Root, "registry", "machine.hiv")));
        var again = Create();
        Assert.Equal(TargetValue.String("kept"), again.GetValue(RegistryRoot.User, @"Control Panel\Desktop", "WallPaper"));
        Assert.Equal(TargetValue.DWord(2), again.GetValue(RegistryRoot.UserClasses, @"Local Settings\x", "v"));
    }

    [Fact]
    public void Nothing_is_written_or_read_through_a_junction()
    {
        var t = Create();
        var outside = Directory.CreateDirectory(Path.Combine(_dir.FullName, "outside")).FullName;
        File.WriteAllBytes(Path.Combine(outside, "letter.txt"), [5]);
        var link = Path.Combine(Root, "files", "C", "Users", "bob", "Documents");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Assert.True(TempTree.Cmd("mklink", "/J", link, outside));
        Assert.Throws<TargetRefusedException>(() => t.WriteFile(Doc2, new MemoryStream([1])));
        Assert.Throws<TargetRefusedException>(() => t.OpenRead(Doc2));
        Assert.Throws<TargetRefusedException>(() => t.DeleteFile(Doc2));
        Assert.Throws<TargetRefusedException>(() => t.DeleteEmptyFolder(@"C:\Users\bob\Documents"));
        var before = File.GetLastWriteTimeUtc(Path.Combine(outside, "letter.txt"));
        Assert.Throws<TargetRefusedException>(() => t.SetFileTimes(Doc2, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(outside, "letter.txt")));
        Assert.Equal([5], File.ReadAllBytes(Path.Combine(outside, "letter.txt")));
    }

    const string Doc2 = @"C:\Users\bob\Documents\letter.txt";

    [Fact]
    public void Link_values_are_never_written_and_keys_are_never_made_as_links()
    {
        Assert.Equal(0, RealTargetSystem.CreateOptions & 0x3);                     // REG_OPTION_VOLATILE | REG_OPTION_CREATE_LINK
        var t = Create();
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.User, @"Control Panel\Desktop", "SymbolicLinkValue", new TargetValue(RegType.Other, [1, 0])));
        Assert.False(t.KeyExists(RegistryRoot.User, @"Control Panel\Desktop"));
    }

    [Fact]
    public void A_restore_onto_this_PC_is_refused_inside_a_test_run()
    {
        var e = Assert.Throws<InvalidOperationException>(() => RealTargetSystem.ForSignedInUser(Sid, true, _ => { }));
        Assert.Contains("test run", e.Message, StringComparison.Ordinal);
    }
}
