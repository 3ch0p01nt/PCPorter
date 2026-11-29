using PCPorter.Collectors.Sources;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>
/// Task 3.6: the journal (every change committed before it is made), the undo store (copies of what is overwritten,
/// secrets marked) and undo in reverse, which returns the fake and the redirected target byte for byte (hard rule 12).
/// </summary>
public abstract class RestoreJournalContractTests : IDisposable
{
    protected const string Sid = "S-1-5-21-9999-8888-7777-1001";
    protected const string Desktop = @"Control Panel\Desktop";
    protected const string Letter = @"C:\Users\bob\Documents\letter.txt";
    protected const string NewDoc = @"C:\Users\bob\Documents\Old PC\2019\taxes.pdf";

    protected readonly DirectoryInfo Dir = Directory.CreateTempSubdirectory("pcporter-journal");
    protected string RunFolder => Path.Combine(Dir.FullName, "restore", "run1");
    protected string UndoFolder => Path.Combine(Dir.FullName, "undo", "run1");

    /// <summary>A target with bob's letter, the wallpaper value and a second value planted.</summary>
    protected abstract ITargetSystem Planted();
    protected abstract IReadOnlyList<string> Snapshot();

    public virtual void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(Dir.FullName);
    }

    static IReadOnlyList<string> Diff(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        [.. a.Except(b).Select(l => "- " + l), .. b.Except(a).Select(l => "+ " + l)];

    static byte[] Bytes(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    /// <summary>Every kind of change a restore makes.</summary>
    protected static void Restore(ITargetSystem t)
    {
        t.WriteFile(Letter, new MemoryStream(Bytes("from the old PC")));                              // overwrite
        t.WriteFile(NewDoc, new MemoryStream(Bytes("new")));                                           // new file, new folders
        t.WriteFile(NewDoc, new MemoryStream(Bytes("newer")));                                         // the run overwrites its own file
        t.SetValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Users\bob\Pictures\wall.jpg"));   // overwrite
        t.SetValue(RegistryRoot.User, @"Software\Contoso\Editor\Recent", "Count", TargetValue.DWord(3));             // new keys
        t.SetValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", TargetValue.DWord(0));
        t.DeleteValue(RegistryRoot.User, Desktop, "TileWallpaper");                                    // delete
        t.DeleteValue(RegistryRoot.User, Desktop, "NotThere");                                         // nothing to do
    }

    [Fact]
    public void Restore_then_undo_returns_the_target_byte_for_byte()
    {
        var inner = Planted();
        var before = Snapshot();
        using var journal = RestoreJournal.Open(RunFolder);
        var store = new UndoStore(UndoFolder);
        Restore(new JournalledTarget(inner, journal, store));
        Assert.NotEmpty(Diff(before, Snapshot()));

        var r = RestoreUndo.Apply(journal, store, inner, new UndoServices());

        Assert.True(r.Complete, string.Join("; ", r.Failures));
        Assert.Empty(Diff(before, Snapshot()));
        Assert.All(journal.Rows(), row => Assert.Equal(RowState.Undone, row.State));
        Assert.Equal(0, RestoreUndo.Apply(journal, store, inner, new UndoServices()).Undone);         // nothing left to undo
    }

    [Fact]
    public void The_journal_on_disk_is_enough_to_undo_after_a_crash()
    {
        var inner = Planted();
        var before = Snapshot();
        using (var journal = RestoreJournal.Open(RunFolder)) Restore(new JournalledTarget(inner, journal, new UndoStore(UndoFolder)));

        using var reopened = RestoreJournal.Open(RunFolder);                                           // the next start after a reboot
        Assert.True(RestoreUndo.Apply(reopened, new UndoStore(UndoFolder), inner, new UndoServices()).Complete);
        Assert.Empty(Diff(before, Snapshot()));
    }
}

public sealed class FakeTargetJournalTests : RestoreJournalContractTests
{
    FakeTargetSystem? _target;

    protected override ITargetSystem Planted() => _target = new FakeTargetSystem(Sid)
        .PlantFile(Letter, "on the new PC"u8.ToArray())
        .PlantValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"))
        .PlantValue(RegistryRoot.User, Desktop, "TileWallpaper", TargetValue.DWord(0))
        .PlantValue(RegistryRoot.Machine, RestorePointStep.Key, "RPSessionInterval", TargetValue.DWord(1));       // as on every Windows

    protected override IReadOnlyList<string> Snapshot() => _target!.Snapshot().Lines;
}

public sealed class RedirectedTargetJournalTests : RestoreJournalContractTests
{
    RealTargetSystem? _target;

    protected override ITargetSystem Planted()
    {
        _target = RealTargetSystem.Redirected(Path.Combine(Dir.FullName, "pc"), Sid);
        _target.WriteFile(Letter, new MemoryStream("on the new PC"u8.ToArray()));
        _target.SetValue(RegistryRoot.User, Desktop, "WallPaper", TargetValue.String(@"C:\Windows\Web\img0.jpg"));
        _target.SetValue(RegistryRoot.User, Desktop, "TileWallpaper", TargetValue.DWord(0));
        _target.SetValue(RegistryRoot.Machine, RestorePointStep.Key, "RPSessionInterval", TargetValue.DWord(1));    // as on every Windows
        return _target;
    }

    protected override IReadOnlyList<string> Snapshot() => _target!.SnapshotLines();

    public override void Dispose()
    {
        _target?.Dispose();
        base.Dispose();
    }
}
