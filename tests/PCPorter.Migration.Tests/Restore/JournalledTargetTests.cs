using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Restore;

/// <summary>Task 3.6: what the journalled target records, before each change, and how secret copies are marked.</summary>
public sealed class JournalledTargetTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-journalled");
    readonly RestoreJournal _journal;
    readonly UndoStore _store;

    public JournalledTargetTests()
    {
        _journal = RestoreJournal.Open(Path.Combine(_dir.FullName, "run"));
        _store = new UndoStore(Path.Combine(_dir.FullName, "undo"));
    }

    public void Dispose()
    {
        _journal.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempTree.Remove(_dir.FullName);
    }

    /// <summary>Asserts, at the moment the fake is changed, that the journal already holds a pending row for it.</summary>
    sealed class Probe(FakeTargetSystem fake, Func<RestoreJournal> journal) : ITargetSystem
    {
        public List<string> Checked { get; } = [];
        void Before(string target)
        {
            var last = journal().Rows().Last();
            Assert.Equal((RowState.Pending, target), (last.State, last.Step.Target));
            Checked.Add(target);
        }
        public string UserSid => fake.UserSid;
        public bool CallerIsUser => fake.CallerIsUser;
        public TargetValue? GetValue(RegistryRoot root, string key, string name) => fake.GetValue(root, key, name);
        public bool KeyExists(RegistryRoot root, string key) => fake.KeyExists(root, key);
        public void SetValue(RegistryRoot root, string key, string name, TargetValue value) { Before($@"{root}\{key}\{name}"); fake.SetValue(root, key, name, value); }
        public void DeleteValue(RegistryRoot root, string key, string name) { Before($@"{root}\{key}\{name}"); fake.DeleteValue(root, key, name); }
        public void DeleteKey(RegistryRoot root, string key) => fake.DeleteKey(root, key);
        public bool FileExists(string path) => fake.FileExists(path);
        public Stream OpenRead(string path) => fake.OpenRead(path);
        public void WriteFile(string path, Stream content) { Before(path); fake.WriteFile(path, content); }
        public void DeleteFile(string path) { Before(path); fake.DeleteFile(path); }
        public bool FolderExists(string path) => fake.FolderExists(path);
        public bool DeleteEmptyFolder(string path) => fake.DeleteEmptyFolder(path);
        public bool DriveExists(char letter) => fake.DriveExists(letter);
        public void SetOwner(string path, string sid) { Before(path); fake.SetOwner(path, sid); }
        public void SetZoneIdentifier(string path, byte[] content) { Before(path); fake.SetZoneIdentifier(path, content); }
        public void ActAsCaller(CallerOperation operation) { Before(operation.Name); fake.ActAsCaller(operation); }
        public void SetFileTimes(string path, DateTime createdUtc, DateTime modifiedUtc) { Before(path); fake.SetFileTimes(path, createdUtc, modifiedUtc); }
    }

    [Fact]
    public void Every_change_is_journalled_before_it_is_made_and_marked_done_after()
    {
        var fake = new FakeTargetSystem().PlantFile(@"C:\Users\bob\a.txt", [1]).PlantValue(RegistryRoot.User, "Environment", "TEMP", TargetValue.String("x"));
        var probe = new Probe(fake, () => _journal);
        var t = new JournalledTarget(probe, _journal, _store) { ActionId = 7 };
        t.WriteFile(@"C:\Users\bob\a.txt", new MemoryStream([2]));
        t.DeleteFile(@"C:\Users\bob\a.txt");
        t.SetValue(RegistryRoot.User, "Environment", "PATH", TargetValue.String("y"));
        t.DeleteValue(RegistryRoot.User, "Environment", "TEMP");
        t.ActAsCaller(new CallerOperation("Add-Printer", [@"\\print\hp"]));

        Assert.Equal(5, probe.Checked.Count);
        var rows = _journal.Rows();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, r => Assert.Equal((RowState.Done, (long?)7), (r.State, r.ActionId)));
        Assert.Equal([true, true, false, true], rows.Take(4).Select(r => r.Step.Existed));
        Assert.Equal(JournalStep.Call, rows[4].Step.Kind);
    }

    [Fact]
    public void A_refused_change_is_not_journalled_and_a_failed_one_stays_pending()
    {
        var t = new JournalledTarget(new FakeTargetSystem(), _journal, _store);
        Assert.Throws<TargetRefusedException>(() => t.WriteFile(@"\\server\share\x", new MemoryStream([1])));
        Assert.Throws<TargetRefusedException>(() => t.SetValue(RegistryRoot.Machine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x", TargetValue.String("y")));
        Assert.Empty(_journal.Rows());

        var other = new JournalledTarget(new FakeTargetSystem(callerIsUser: false), _journal, _store);
        Assert.Throws<InvalidOperationException>(() => other.ActAsCaller(new CallerOperation("Add-Printer", [])));
        Assert.Equal(RowState.Pending, Assert.Single(_journal.Rows()).State);
    }

    [Fact]
    public void A_restore_never_deletes_keys_or_folders()
    {
        var t = new JournalledTarget(new FakeTargetSystem(), _journal, _store);
        Assert.Throws<NotSupportedException>(() => t.DeleteKey(RegistryRoot.User, "Software"));
        Assert.Throws<NotSupportedException>(() => t.DeleteEmptyFolder(@"C:\Users\bob"));
    }

    [Fact]
    public void Copies_of_overwritten_secrets_are_marked_and_others_are_not()
    {
        var fake = new FakeTargetSystem()
            .PlantFile(@"C:\Users\bob\.ssh\id_ed25519", "PRIVATE KEY"u8.ToArray())
            .PlantFile(@"C:\Users\bob\Documents\vault.kdbx", [5])
            .PlantFile(@"C:\Users\bob\Documents\letter.txt", [6])
            .PlantValue(RegistryRoot.User, @"Software\Contoso", "Token", TargetValue.String("t"));
        var t = new JournalledTarget(fake, _journal, _store);
        t.WriteFile(@"C:\Users\bob\.ssh\id_ed25519", new MemoryStream([1]));
        t.WriteFile(@"C:\Users\bob\Documents\vault.kdbx", new MemoryStream([1]));
        t.WriteFile(@"C:\Users\bob\Documents\letter.txt", new MemoryStream([1]));
        using (t.Secret()) t.SetValue(RegistryRoot.User, @"Software\Contoso", "Token", TargetValue.String("u"));

        var rows = _journal.Rows();
        Assert.Equal([true, true, false, true], rows.Select(r => r.Secret));
        Assert.Equal([true, true, false, true], rows.Select(r => r.Step.Copy!.EndsWith(UndoStore.SecretSuffix, StringComparison.Ordinal)));
        Assert.Equal(4, Directory.GetFiles(_store.Folder).Length);
        Assert.Equal("PRIVATE KEY"u8.ToArray(), File.ReadAllBytes(Directory.GetFiles(_store.Folder, "*" + UndoStore.SecretSuffix)
            .Single(f => File.ReadAllBytes(f).Length == 11)));
    }

    [Fact]
    public void A_key_created_under_the_machine_allowlist_is_recorded_at_the_allowlisted_key()
    {
        var t = new JournalledTarget(new FakeTargetSystem(), _journal, _store);
        t.SetValue(RegistryRoot.Machine, RestorePointStep.Key, RestorePointStep.Value, TargetValue.DWord(0));
        t.SetValue(RegistryRoot.User, @"Software\Contoso\Editor", "x", TargetValue.DWord(1));
        Assert.Equal([RestorePointStep.Key, "Software"], _journal.Rows().Select(r => r.Step.CreatedKey));
    }

    [Fact]
    public void Undo_copy_names_are_checked()
    {
        Assert.Throws<InvalidDataException>(() => _store.Open(@"..\..\journal.db"));
        Assert.Throws<InvalidDataException>(() => _store.Open("x.copy"));
    }
}
