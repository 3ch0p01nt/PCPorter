using System.Security.AccessControl;
using System.Security.Principal;
using PCPorter.Migration.Backup;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Backup;

public sealed class SidecarTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-sidecar");
    string Old => Path.Combine(_dir.FullName, "old");
    string Backup => Path.Combine(_dir.FullName, "backup");
    const string Zone = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/setup.zip\r\n";

    public SidecarTests() => Directory.CreateDirectory(Old);
    public void Dispose() => TempTree.Remove(_dir.FullName);

    string Put(string name, string text = "content")
    {
        var p = Path.Combine(Old, name);
        File.WriteAllText(p, text);
        return p;
    }

    static void AddStream(string path, string stream, string text) => File.WriteAllText(path + ":" + stream, text);

    static void MakeAclExplicit(string path)
    {
        var info = new FileInfo(path);
        var acl = info.GetAccessControl();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);     // copy the inherited ACEs, stop inheriting
        info.SetAccessControl(acl);
    }

    [Fact]
    public void An_inherited_acl_and_no_streams_need_no_sidecar()
    {
        var meta = Win32MetadataReader.Instance.Read(Put("plain.txt"), new NoRecallSource());
        Assert.NotNull(meta);
        Assert.True(meta.IsEmpty);
    }

    [Fact]
    public void Zone_identifier_and_other_streams_are_read()
    {
        var p = Put("setup.zip");
        AddStream(p, "Zone.Identifier", Zone);
        AddStream(p, "app.data", "x");
        var meta = Win32MetadataReader.Instance.Read(p, new NoRecallSource())!;
        Assert.Null(meta.Sddl);
        Assert.Equal(["Zone.Identifier", "app.data"], meta.Streams.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Zone, System.Text.Encoding.UTF8.GetString(meta.Streams.Single(s => s.Name == "Zone.Identifier").Data!));
    }

    [Fact]
    public void An_explicit_acl_is_kept_as_sddl()
    {
        var p = Put("private.txt");
        MakeAclExplicit(p);
        var meta = Win32MetadataReader.Instance.Read(p, new NoRecallSource())!;
        Assert.NotNull(meta.Sddl);
        Assert.StartsWith("O:", meta.Sddl);
        Assert.Contains("D:P", meta.Sddl);
        Assert.Contains(WindowsIdentity.GetCurrent().User!.Value, meta.Sddl);
    }

    [Theory]
    [InlineData("O:BAG:SYD:(A;ID;FA;;;SY)(A;ID;FA;;;BA)", false)]       // all inherited
    [InlineData("O:BAG:SYD:P(A;ID;FA;;;SY)", true)]                     // protected
    [InlineData("O:BAG:SYD:(A;;FA;;;WD)(A;ID;FA;;;SY)", true)]           // an ACE on the file itself
    [InlineData("O:BAG:SYD:NO_ACCESS_CONTROL", true)]                    // no DACL: everyone has access
    public void Default_means_purely_inherited(string sddl, bool nonDefault) => Assert.Equal(nonDefault, Sidecars.IsNonDefault(sddl));

    [Fact]
    public void The_sidecar_round_trips()
    {
        var path = Path.Combine(_dir.FullName, "meta", "a.txt" + Sidecars.Extension);
        var meta = new FileMetadata("O:BAG:SYD:P(A;;FA;;;SY)", [new AltStream("Zone.Identifier", 3, [1, 2, 3]), new AltStream("huge", 1L << 30, null)]);
        Sidecars.Write(new FileSystemWriter(), path, meta);
        var back = Sidecars.Read(path);
        Assert.Equal(meta.Sddl, back.Sddl);
        Assert.Equal([1, 2, 3], back.Streams[0].Data);
        Assert.Null(back.Streams[1].Data);
        Assert.Equal(1L << 30, back.Streams[1].Size);
        Assert.False(File.Exists(path + Copier.PartialSuffix));
    }

    [Fact]
    public void A_sidecar_kept_in_backup_db_round_trips_and_verify_reports_one_that_is_missing()
    {
        Put("kept.txt");
        Put("lost.txt");
        var r = new BackupRun(new BackupRunOptions { BackupFolder = Backup, Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)], Source = new NoRecallSource(), Metadata = null }).Run();
        Assert.Equal(2, r.Copied);
        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        var rows = store.Entries().Where(e => e.Kind == EntryKind.File).ToDictionary(e => Path.GetFileName(e.RelPath));

        var meta = new FileMetadata("O:BAG:SYD:P(A;;FA;;;SY)", [new AltStream("Zone.Identifier", 3, [1, 2, 3])]);
        store.SaveSidecar(rows["kept.txt"].Id, Sidecars.ToJson(meta));
        store.SetSidecar(rows["lost.txt"].Id, true);           // says it has one: neither a backup.db row nor a meta\ file
        store.Flush();

        var back = Sidecars.Read(store.Sidecar(rows["kept.txt"].Id)!);
        Assert.Equal(meta.Sddl, back.Sddl);
        Assert.Equal([1, 2, 3], back.Streams.Single().Data);
        Assert.Null(store.Sidecar(rows["lost.txt"].Id));
        var problem = Assert.Single(BackupVerifier.Verify(store, Backup, VerifyMode.Quick).Problems);
        Assert.EndsWith("lost.txt", problem.RelPath, StringComparison.Ordinal);
    }

    [Fact]
    public void A_backup_keeps_sidecars_in_backup_db_only_where_there_is_something_to_keep()
    {
        var zoned = Put("download.pdf");
        AddStream(zoned, "Zone.Identifier", Zone);
        MakeAclExplicit(Put("private.txt"));
        Put("plain.txt");

        var r = new BackupRun(new BackupRunOptions
        {
            BackupFolder = Backup,
            Roots = [new BackupRoot(Old, @"users\bob", RootKind.Profile)],
            Source = new NoRecallSource(),
        }).Run();

        Assert.Equal(3, r.Copied);
        using var store = BackupStore.Open(BackupLayout.Db(Backup));
        var rows = store.Entries().ToDictionary(e => Path.GetFileName(e.RelPath));
        Assert.True(rows["download.pdf"].HasSidecar);
        Assert.True(rows["private.txt"].HasSidecar);
        Assert.False(rows["plain.txt"].HasSidecar);
        Assert.Null(store.Sidecar(rows["plain.txt"].Id));
        var zone = Sidecars.Read(store.Sidecar(rows["download.pdf"].Id)!);
        Assert.Equal(Zone, System.Text.Encoding.UTF8.GetString(zone.Streams.Single().Data!));
        Assert.Null(zone.Sddl);
        Assert.Contains("D:P", Sidecars.Read(store.Sidecar(rows["private.txt"].Id)!).Sddl);
        // Backup speed F4: no meta\ file per file any more (one extra small file written for each was the cost).
        Assert.False(Directory.Exists(Path.Combine(Backup, BackupLayout.MetaFolder)));
        // The copy itself carries no stream (the Mark of the Web comes back from the sidecar on restore).
        Assert.False(File.Exists(BackupLayout.PathOf(Backup, rows["download.pdf"]) + ":Zone.Identifier"));
    }
}
