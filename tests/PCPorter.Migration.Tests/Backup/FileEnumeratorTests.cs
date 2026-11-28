using PCPorter.TestKit;
using PCPorter.Core.IO;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Tests.Backup;

public sealed class NameMapTests
{
    [Theory]
    [InlineData("notes.txt", "notes.txt", null)]
    [InlineData("notes.", "notes_", NameMap.TrailingNote)]
    [InlineData("draft ", "draft_", NameMap.TrailingNote)]
    [InlineData("a. .", "a___", NameMap.TrailingNote)]
    [InlineData("CON", "_CON", NameMap.ReservedNote)]
    [InlineData("aux.txt", "_aux.txt", NameMap.ReservedNote)]
    [InlineData("com1.tar.gz", "_com1.tar.gz", NameMap.ReservedNote)]
    [InlineData("LPT\u00B9", "_LPT\u00B9", NameMap.ReservedNote)]
    [InlineData("console.txt", "console.txt", null)]
    [InlineData("a:b?.txt", "a_b_.txt", NameMap.BadCharacterNote)]
    [InlineData("tab\there", "tab_here", NameMap.BadCharacterNote)]
    public void Names_the_drive_cannot_hold_are_mapped(string name, string stored, string? note)
    {
        var (s, n) = NameMap.Safe(name);
        Assert.Equal(stored, s);
        Assert.Equal(note, n);
    }

    [Fact]
    public void Case_collisions_get_a_number_and_safe_names_never_move()
    {
        // WSL folders can hold names that differ only in case; "_aux.txt" already exists, so the mapped aux.txt moves, not it.
        var names = FolderNames.Assign(["Readme.md", "README.md", "aux.txt", "_aux.txt", "readme.MD"]);
        Assert.Equal(("Readme (2).md", NameMap.CaseNote), names[0]);
        Assert.Equal(("README.md", null), names[1]);
        Assert.Equal(("_aux (2).txt", NameMap.ReservedNote), names[2]);
        Assert.Equal(("_aux.txt", null), names[3]);
        Assert.Equal(("readme (3).MD", NameMap.CaseNote), names[4]);
    }
}

public sealed class FileEnumeratorTests : IDisposable
{
    static readonly ExcludeRules Excludes = new(RuleSet.BuiltIn());
    static readonly FileTimes T = new(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc));
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-enum");

    public void Dispose() => TempTree.Remove(_dir.FullName);

    static TreeEntry F(string name, long size = 10, FileAttributes attrs = FileAttributes.Archive) => new(name, attrs, 0, size, T);
    static TreeEntry D(string name, FileAttributes attrs = FileAttributes.Directory) => new(name, attrs, 0, 0, T);
    static TreeEntry Link(string name, uint tag) => new(name, FileAttributes.Directory | FileAttributes.ReparsePoint, tag, 0, T);

    static List<BackupEntry> Walk(IFileTree tree, BackupRoot root) => new FileEnumerator(tree, Excludes).Enumerate(root).ToList();

    static BackupRoot Profile(string read = @"S:\Users\bob") => new(read, @"users\bob", RootKind.Profile);

    [Fact]
    public void Excluded_folders_are_pruned_and_get_one_skipped_row()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("AppData"), D("Documents"), F("NTUSER.DAT")],
            [@"S:\Users\bob\AppData"] = [D("Local"), D("Roaming")],
            [@"S:\Users\bob\AppData\Local"] = [D("Temp")],
            [@"S:\Users\bob\AppData\Local\Temp"] = [F("x.tmp")],
            [@"S:\Users\bob\AppData\Roaming"] = [F("app.ini")],
            [@"S:\Users\bob\Documents"] = [F("letter.docx")],
        };
        var rows = Walk(tree, Profile());

        Assert.Contains(@"S:\Users\bob\AppData\Local", tree.Listed);                 // app rules take files from there
        Assert.DoesNotContain(@"S:\Users\bob\AppData\Local\Temp", tree.Listed);
        var temp = rows.Single(r => r.RelPath == @"users\bob\AppData\Local\Temp");
        Assert.Equal((EntryStatus.Skipped, EntryKind.Dir), (temp.Status, temp.Kind));
        Assert.NotNull(temp.Error);
        Assert.DoesNotContain(rows, r => r.RelPath.EndsWith("x.tmp"));
        Assert.Equal(EntryStatus.Skipped, rows.Single(r => r.RelPath == @"users\bob\NTUSER.DAT").Status);
        Assert.Equal(
            [@"users\bob\AppData", @"users\bob\AppData\Local", @"users\bob\AppData\Roaming", @"users\bob\AppData\Roaming\app.ini", @"users\bob\Documents", @"users\bob\Documents\letter.docx"],
            rows.Where(r => r.Status == EntryStatus.Planned).Select(r => r.RelPath));
        Assert.All(rows, r => Assert.Equal(MigrationIds.Files, r.ItemId));
        var letter = rows.Single(r => r.RelPath.EndsWith("letter.docx"));
        Assert.Equal((@"S:\Users\bob\Documents\letter.docx", 10L, T), (letter.SourcePath, letter.Size, letter.Times));
    }

    [Fact]
    public void Cloud_placeholders_are_skipped_by_attribute_and_never_listed()
    {
        var recall = (FileAttributes)0x400000;     // RECALL_ON_DATA_ACCESS
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("Documents")],
            [@"S:\Users\bob\Documents"] = [F("online.docx", 5000, FileAttributes.Archive | recall), F("offline.bin", 9, FileAttributes.Offline), D("cloud", FileAttributes.Directory | (FileAttributes)0x40000), F("here.txt")],
            [@"S:\Users\bob\Documents\cloud"] = [F("x")],
        };
        var rows = Walk(tree, Profile());
        Assert.Equal(EntryStatus.Skipped, rows.Single(r => r.RelPath.EndsWith("online.docx")).Status);
        Assert.Equal(EntryStatus.Skipped, rows.Single(r => r.RelPath.EndsWith("offline.bin")).Status);
        Assert.Equal(EntryStatus.Skipped, rows.Single(r => r.RelPath.EndsWith("cloud")).Status);
        Assert.DoesNotContain(@"S:\Users\bob\Documents\cloud", tree.Listed);
        Assert.Equal(EntryStatus.Planned, rows.Single(r => r.RelPath.EndsWith("here.txt")).Status);
    }

    [Fact]
    public void Links_are_recorded_with_their_target_and_never_walked()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("Documents"), Link("Loop", 0xA0000003), new TreeEntry("tool.lnk2", FileAttributes.ReparsePoint, TreeEntry.SymlinkTag, 0, T)],
            [@"S:\Users\bob\Documents"] = [F("a.txt")],
        };
        tree.Targets[@"S:\Users\bob\Loop"] = @"C:\Users\bob";
        var rows = Walk(tree, Profile());
        var loop = rows.Single(r => r.RelPath == @"users\bob\Loop");
        Assert.Equal((EntryKind.Junction, EntryStatus.Skipped, @"C:\Users\bob"), (loop.Kind, loop.Status, loop.LinkTarget));
        Assert.Contains("not followed", loop.Error);
        Assert.Equal(EntryKind.Symlink, rows.Single(r => r.RelPath.EndsWith("tool.lnk2")).Kind);
        Assert.DoesNotContain(@"S:\Users\bob\Loop", tree.Listed);
    }

    [Fact]
    public void A_hard_linked_file_is_stored_once_and_its_other_names_point_at_it()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("A"), D("B")],
            [@"S:\Users\bob\A"] = [F("one.bin", 500)],
            [@"S:\Users\bob\B"] = [F("two.bin", 500), F("solo.bin", 1)],
        };
        tree.LinkKeys[@"S:\Users\bob\A\one.bin"] = tree.LinkKeys[@"S:\Users\bob\B\two.bin"] = "vol-file7";
        var estimate = new SpaceEstimate(TargetDrive.FormatOf("NTFS"), 4096);
        var rows = new FileEnumerator(tree, Excludes, estimate).Enumerate(Profile()).ToList();

        var one = rows.Single(r => r.RelPath.EndsWith("one.bin"));
        var two = rows.Single(r => r.RelPath.EndsWith("two.bin"));
        Assert.Equal((EntryKind.File, EntryStatus.Planned, "vol-file7"), (one.Kind, one.Status, one.HardLinkGroup));
        Assert.Equal((EntryKind.HardLink, EntryStatus.Skipped, "vol-file7", one.RelPath), (two.Kind, two.Status, two.HardLinkGroup, two.LinkTarget));
        Assert.Null(rows.Single(r => r.RelPath.EndsWith("solo.bin")).HardLinkGroup);
        Assert.Equal((2, 8192L), (estimate.Files, estimate.Bytes));                 // the second name takes no space
    }

    [Fact]
    public void Case_collisions_and_reserved_names_are_mapped_down_the_tree()
    {
        var tree = new FakeTree
        {
            [@"S:\Data"] = [D("src"), D("SRC"), F("aux.txt"), F("notes.")],
            [@"S:\Data\src"] = [F("a.c")],
            [@"S:\Data\SRC"] = [F("b.c")],
        };
        var rows = Walk(tree, new BackupRoot(@"S:\Data", @"drives\S\Data", RootKind.Drive, "Data"));

        var src = rows.Single(r => r.RelPath == @"drives\S\Data\src");
        Assert.Equal((@"drives\S\Data\src (2)", NameMap.CaseNote), (src.StoredPath, src.NameNote));
        Assert.Null(rows.Single(r => r.RelPath == @"drives\S\Data\SRC").StoredPath);
        var a = rows.Single(r => r.RelPath == @"drives\S\Data\src\a.c");
        Assert.Equal((@"drives\S\Data\src (2)\a.c", null), (a.StoredPath, a.NameNote));
        Assert.Equal(@"drives\S\Data\src (2)\a.c", a.StoredRelPath);
        Assert.Equal(@"drives\S\Data\_aux.txt", rows.Single(r => r.RelPath.EndsWith("aux.txt")).StoredPath);
        Assert.Equal(@"drives\S\Data\notes_", rows.Single(r => r.RelPath.EndsWith("notes.")).StoredPath);
    }

    [Fact]
    public void Secrets_go_to_the_secrets_item_with_their_whole_folder()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D(".ssh"), D("Documents")],
            [@"S:\Users\bob\.ssh"] = [F("id_ed25519"), F("config")],
            [@"S:\Users\bob\Documents"] = [F("vault.kdbx"), F("letter.txt")],
        };
        var rows = Walk(tree, Profile());
        Assert.Equal([@"users\bob\.ssh", @"users\bob\.ssh\config", @"users\bob\.ssh\id_ed25519", @"users\bob\Documents\vault.kdbx"],
            rows.Where(r => r.ItemId == MigrationIds.Secrets).Select(r => r.RelPath));
        Assert.Equal(MigrationIds.Files, rows.Single(r => r.RelPath.EndsWith("letter.txt")).ItemId);
    }

    [Fact]
    public void Build_output_is_skipped_only_next_to_its_project_file()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("web"), D("notes")],
            [@"S:\Users\bob\web"] = [F("package.json"), D("node_modules")],
            [@"S:\Users\bob\notes"] = [D("node_modules")],
            [@"S:\Users\bob\notes\node_modules"] = [F("keep.txt")],
        };
        var rows = Walk(tree, Profile());
        Assert.Equal(EntryStatus.Skipped, rows.Single(r => r.RelPath == @"users\bob\web\node_modules").Status);
        Assert.Equal(EntryStatus.Planned, rows.Single(r => r.RelPath == @"users\bob\notes\node_modules\keep.txt").Status);
    }

    [Fact]
    public void A_folder_that_cannot_be_listed_is_a_failed_row_and_the_walk_goes_on()
    {
        var tree = new FakeTree
        {
            [@"S:\Users\bob"] = [D("Private"), D("Documents")],
            [@"S:\Users\bob\Documents"] = [F("a.txt")],
        };
        tree.Refused.Add(@"S:\Users\bob\Private");
        var rows = Walk(tree, Profile());
        var row = rows.Single(r => r.RelPath == @"users\bob\Private");
        Assert.Equal(EntryStatus.Failed, row.Status);
        Assert.Contains("refused", row.Error);
        Assert.Equal(EntryStatus.Planned, rows.Single(r => r.RelPath.EndsWith("a.txt")).Status);
    }

    [Fact]
    public void Plan_rows_are_written_to_the_store()
    {
        var tree = new FakeTree { [@"S:\Users\bob"] = [D("Documents")], [@"S:\Users\bob\Documents"] = [F("a.txt"), F("b.txt")] };
        using var store = BackupStore.Open(Path.Combine(_dir.FullName, "backup.db"));
        var seen = BackupPlan.Write(store, new FileEnumerator(tree, Excludes), [Profile()]);
        Assert.Equal(3, seen.Count);
        Assert.Equal([@"users\bob\Documents", @"users\bob\Documents\a.txt", @"users\bob\Documents\b.txt"], store.Entries().Select(e => e.RelPath));
        Assert.All(store.Entries(), e => Assert.Equal(EntryStatus.Planned, e.Status));
    }

    // ---- the real tree ----

    [Fact]
    public void The_real_tree_lists_long_paths_odd_names_junction_loops_and_hard_links()
    {
        var root = Path.Combine(_dir.FullName, "bob");
        var deepDir = Path.Combine(root, "Documents", string.Join('\\', Enumerable.Repeat(new string('d', 60), 5)));
        Directory.CreateDirectory(LongPath.Prefix(deepDir));
        File.WriteAllText(LongPath.Prefix(Path.Combine(deepDir, "deep.txt")), "deep");
        File.WriteAllText(LongPath.Prefix(Path.Combine(root, "Documents", "notes.")), "dot");
        File.WriteAllText(LongPath.Prefix(Path.Combine(root, "Documents", "original.txt")), "same bytes");
        Assert.True(Cmd("mklink", "/H", Path.Combine(root, "Documents", "second-name.txt"), Path.Combine(root, "Documents", "original.txt")));
        Assert.True(Cmd("mklink", "/J", Path.Combine(root, "Documents", "Loop"), root));    // points back up: a walk that follows it never ends

        var rows = Walk(Win32FileTree.Instance, new BackupRoot(root, @"users\bob", RootKind.Profile));

        var deep = rows.Single(r => r.RelPath.EndsWith("deep.txt"));
        Assert.True(deep.SourcePath.Length > 300);
        Assert.Equal((EntryStatus.Planned, 4L), (deep.Status, deep.Size));
        var dot = rows.Single(r => r.RelPath.EndsWith("notes."));
        Assert.Equal(@"users\bob\Documents\notes_", dot.StoredPath);
        var loop = rows.Single(r => r.RelPath.EndsWith("Loop"));
        Assert.Equal((EntryKind.Junction, root), (loop.Kind, loop.LinkTarget));
        Assert.DoesNotContain(rows, r => r.RelPath.Contains(@"Loop\"));
        var first = rows.Single(r => r.RelPath.EndsWith("original.txt"));
        var second = rows.Single(r => r.RelPath.EndsWith("second-name.txt"));
        Assert.Equal(EntryKind.File, first.Kind);
        Assert.Equal((EntryKind.HardLink, first.RelPath), (second.Kind, second.LinkTarget));
        Assert.Equal(new FileInfo(LongPath.Prefix(Path.Combine(root, "Documents", "original.txt"))).LastWriteTimeUtc, first.Times.ModifiedUtc);
    }

    [Fact]
    public void The_real_tree_refuses_to_list_a_root_that_is_a_link()
    {
        var target = Directory.CreateDirectory(Path.Combine(_dir.FullName, "target")).FullName;
        File.WriteAllText(Path.Combine(target, "x.txt"), "x");
        var link = Path.Combine(_dir.FullName, "link");
        Assert.True(Cmd("mklink", "/J", link, target));
        Assert.Throws<UnauthorizedAccessException>(() => Win32FileTree.Instance.List(link));
        var rows = Walk(Win32FileTree.Instance, new BackupRoot(link, @"users\x", RootKind.Profile));
        Assert.Equal(EntryStatus.Failed, Assert.Single(rows).Status);
    }

    static bool Cmd(params string[] args) => TempTree.Cmd(args);

    internal sealed class FakeTree : IFileTree, System.Collections.IEnumerable
    {
        readonly Dictionary<string, IReadOnlyList<TreeEntry>> _folders = new(StringComparer.Ordinal);      // WSL folders are case-sensitive
        public List<string> Listed { get; } = [];
        public HashSet<string> Refused { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> LinkKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<TreeEntry> this[string folder] { set => _folders[folder] = value; }

        public IReadOnlyList<TreeEntry> List(string folder)
        {
            Listed.Add(folder);
            if (Refused.Contains(folder)) throw new UnauthorizedAccessException("denied");
            return _folders.TryGetValue(folder, out var e) ? e : [];
        }
        public string? LinkTarget(string path) => Targets.GetValueOrDefault(path);
        public string? HardLinkKey(string path) => LinkKeys.GetValueOrDefault(path);
        public long? Allocated(string path) => null;
        public FileTimes? FolderTimes(string folder) => null;
        public System.Collections.IEnumerator GetEnumerator() => _folders.GetEnumerator();
    }
}
