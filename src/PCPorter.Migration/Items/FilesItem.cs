using System.Collections.Frozen;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Items;

/// <summary>One backed-up folder: where it was, where it is in the backup, and what happened to its files.</summary>
public sealed record FilesRoot(string Path, string Stored, RootKind Kind, int Files, long Bytes, int Secrets, int Skipped, int Quarantined, int Failed);

/// <summary>A don't-lose-it find (plan 5.6) and where it is in the backup (null: not backed up, see <see cref="Note"/>).</summary>
public sealed record FilesFind(FindKind Kind, string Label, string Path, long Size, bool Large, string? StoredAt, EntryStatus Status, string? Note);

/// <summary>The files item's payload (item "files", key "summary").</summary>
public sealed record FilesPayload(IReadOnlyList<FilesRoot> Roots, IReadOnlyList<FilesFind> Finds, IReadOnlyList<string> SourceNotes);

/// <summary>
/// The files item (plan 7.1, 5.6): what the file copy takes (each user profile, C:\Users\Public, the data folders at
/// the top of the old PC's Windows drive, its other drives) and the don't-lose-it finds. The copy itself is the backup
/// run; this item chooses the folders (<see cref="Selection"/>), lists the finds before the copy (<see cref="Inventory"/>,
/// metadata only) and afterwards records per folder and per find what was copied, sent to secrets\ (by
/// <see cref="SecretPaths"/>), skipped or quarantined, and the old PC's users.
/// </summary>
public sealed class FilesItem(IFileTree? tree = null) : IBackupItem
{
    public const string PayloadKey = "summary";

    /// <summary>Top-level folders that are vendor or Windows leftovers, not the owner's data.</summary>
    static readonly FrozenSet<string> NotData = FrozenSet.ToFrozenSet(
    [
        "Intel", "AMD", "NVIDIA", "Dell", "SWSetup", "Drivers", "inetpub", "ESD", "Windows10Upgrade", "XboxGames", "Boot", "Logs", "Temp", "tmp",
    ], StringComparer.OrdinalIgnoreCase);

    static readonly ExcludeRules SystemFolders = new(RuleSet.Empty);

    readonly IFileTree _tree = tree ?? Win32FileTree.Instance;

    public string Id => MigrationIds.Files;
    public ItemCategory Category => ItemCategory.Files;

    /// <summary>The folders to back up (plan 5.6), as the selection a <see cref="BackupSource"/> is made from.</summary>
    /// <param name="otherDrives">The old PC's other internal drives ("D:\"); only reachable on the running PC.</param>
    public static Func<ISystemSource, IEnumerable<SelectedFolder>> Selection(IReadOnlyList<string>? otherDrives = null) =>
        source => Select(source, otherDrives ?? []);

    public static IReadOnlyList<SelectedFolder> Select(ISystemSource source, IReadOnlyList<string> otherDrives)
    {
        var list = BackupSelection.Default(source).ToList();
        var system = source.OriginalSystemDrive.TrimEnd('\\');
        if (source.MapPath(system + "\\") is { } root)
            foreach (var folder in SourceFiles.Folders(root).Select(Path.GetFileName).OfType<string>().Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsDataFolder(folder)) continue;
                list.Add(new SelectedFolder($@"{system}\{folder}", $@"drives\{system[0]}\{NameMap.Safe(folder).Name}", RootKind.Drive, folder, SystemDrive: true));
            }
        foreach (var drive in otherDrives)
        {
            if (drive.Length < 2 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || char.ToUpperInvariant(drive[0]) == char.ToUpperInvariant(system[0])) continue;
            var letter = char.ToUpperInvariant(drive[0]);
            list.Add(new SelectedFolder($@"{letter}:\", $@"drives\{letter}", RootKind.Drive));
        }
        return list;
    }

    static bool IsDataFolder(string name) =>
        !name.StartsWith('$') && !NotData.Contains(name) &&
        SystemFolders.ForDataDrive(name, FileAttributes.Directory, isDirectory: true, systemDrive: true).Route != FileRoute.Skip;

    /// <summary>The folders, then each find with its size, ticked when the copy takes it (metadata only; nothing is opened).</summary>
    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        var list = context.Source.Roots.Select(r => new PlanEntry(Id, "root:" + r.RelPrefix, r.OriginalPath ?? r.ReadPath)).ToList();
        var enumerator = new FileEnumerator(_tree, context.Excludes);
        foreach (var root in context.Source.Roots)
            foreach (var e in enumerator.Enumerate(root, ct))
            {
                if (e.Kind != EntryKind.File || DontLoseIt.Classify(RulePath(root, e.RelPath), e.Size) is not { } find) continue;
                bool taken = e.Status != EntryStatus.Skipped;
                list.Add(new PlanEntry(Id, "find:" + e.RelPath, $"{find.Label}: {root.OriginalOf(e.RelPath)}", e.Size, taken,
                    taken ? (e.ItemId == MigrationIds.Secrets ? "Kept in the secrets folder." : null) : e.Error));
            }
        return list;
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var roots = context.Source.Roots.OrderByDescending(r => r.RelPrefix.Length).ToList();      // the deepest root owns a row
        var counts = context.Source.Roots.ToDictionary(r => r, _ => new Count());
        var finds = new List<FilesFind>();
        foreach (var e in store.Entries())
        {
            ct.ThrowIfCancellationRequested();
            if (e.ItemId is not (MigrationIds.Files or MigrationIds.Secrets) || e.Kind != EntryKind.File) continue;
            var root = roots.FirstOrDefault(r => r.OriginalOf(e.RelPath) is not null);
            if (root is null) continue;
            var c = counts[root];
            bool quarantined = e.Error?.StartsWith(Copier.QuarantinePrefix, StringComparison.Ordinal) == true;
            switch (e.Status)
            {
                case EntryStatus.Copied when e.ItemId == MigrationIds.Secrets: c.Secrets++; c.Bytes += e.Size; break;
                case EntryStatus.Copied: c.Files++; c.Bytes += e.Size; break;
                case EntryStatus.Skipped when quarantined: c.Quarantined++; break;
                case EntryStatus.Skipped: c.Skipped++; break;
                case EntryStatus.Failed: c.Failed++; break;
            }
            if (DontLoseIt.Classify(RulePath(root, e.RelPath), e.Size) is { } find)
                finds.Add(new FilesFind(find.Kind, find.Label, root.OriginalOf(e.RelPath)!, e.Size, find.Large,
                    e.Status == EntryStatus.Copied ? Path.Combine(e.ItemId, e.StoredRelPath) : null, e.Status, e.Status == EntryStatus.Copied ? null : e.Error));
        }

        var payload = new FilesPayload(
            context.Source.Roots.Select(r => counts[r].Root(r)).ToList(),
            finds.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            context.Source.Notes);
        store.SavePayload(Id, PayloadKey, ItemJson.Write(payload));

        foreach (var u in context.OldPc?.Users ?? [])
            store.AddUser(new BackupUser(u.Sid, u.UserName, u.OriginalPath,
                context.Source.Roots.Any(r => r.Kind == RootKind.Profile && string.Equals(r.OriginalPath, u.OriginalPath, StringComparison.OrdinalIgnoreCase))));

        var notes = new List<string>();
        foreach (var f in finds.Where(f => f.StoredAt is null))
            notes.Add($"{f.Label} {f.Path} was not backed up: {f.Note ?? "see the file list"}");
        return new ItemResult(notes);
    }

    /// <summary>The row's path as the excludes see it: relative to the profile, or to the drive root.</summary>
    static string RulePath(BackupRoot root, string relPath)
    {
        var rest = relPath[root.RelPrefix.Trim('\\').Length..].TrimStart('\\');
        return root.Kind == RootKind.Drive && root.RulePrefix.Length > 0 ? root.RulePrefix.Trim('\\') + "\\" + rest : rest;
    }

    sealed class Count
    {
        public int Files, Secrets, Skipped, Quarantined, Failed;
        public long Bytes;
        public FilesRoot Root(BackupRoot r) => new(r.OriginalPath ?? r.ReadPath, Path.Combine(MigrationIds.Files, r.RelPrefix), r.Kind, Files, Bytes, Secrets, Skipped, Quarantined, Failed);
    }
}
