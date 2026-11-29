using System.Collections.Frozen;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Quarantine;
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
/// <param name="probe">Reads the backup drive's format and cluster size for the space estimate (default: this PC's volumes).</param>
public sealed class FilesItem(IFileTree? tree = null, IVolumeProbe? probe = null) : IBackupItem, IRestoreItem
{
    public const string PayloadKey = "summary";

    /// <summary>Top-level folders that are vendor or Windows leftovers, not the owner's data.</summary>
    static readonly FrozenSet<string> NotData = FrozenSet.ToFrozenSet(
    [
        "Intel", "AMD", "NVIDIA", "Dell", "SWSetup", "Drivers", "inetpub", "ESD", "Windows10Upgrade", "XboxGames", "Boot", "Logs", "Temp", "tmp",
    ], StringComparer.OrdinalIgnoreCase);

    static readonly ExcludeRules SystemFolders = new(RuleSet.Empty);

    readonly IFileTree _tree = tree ?? Win32FileTree.Instance;
    readonly IVolumeProbe _probe = probe ?? WindowsVolumeProbe.Instance;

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

    public const string RootKey = "root:", ProfileKey = @"root:users\", FindKey = "find:", SkipKey = "skip:", SpaceKey = "space", QuarantineRule = "quarantine";

    /// <summary>
    /// The move plan's view of the files (metadata only; nothing is opened): each folder with what the copy takes
    /// (bytes, files), each find ticked when the copy takes it, per folder and exclude rule what is left out and its
    /// size (skipped folders are sized by a listing walk), programs and macro documents the quarantine keeps out by
    /// their type, and the space the copy needs on the backup drive (rounded up to its cluster size).
    /// </summary>
    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        var facts = _probe.Read(context.BackupFolder);
        var estimate = facts is null ? null : new SpaceEstimate(TargetDrive.FormatOf(facts.FileSystem), facts.ClusterBytes);
        var enumerator = new FileEnumerator(_tree, context.Excludes, estimate, sizeSkipped: true);
        var roots = new List<PlanEntry>();
        var finds = new List<PlanEntry>();
        var skips = new List<PlanEntry>();
        foreach (var root in context.Source.Roots)
        {
            long bytes = 0;
            int files = 0;
            var left = new SortedDictionary<string, Left>(StringComparer.Ordinal);
            void Leave(string rule, long size, bool folder, int inside, string? reason)
            {
                if (!left.TryGetValue(rule, out var l)) left[rule] = l = new Left(reason ?? "");
                l.Bytes += size;
                l.Files += inside;
                if (folder) l.Folders++;
            }
            foreach (var e in enumerator.Enumerate(root, ct))
            {
                if (e is { Status: EntryStatus.Skipped, SkipRule: { } rule })
                    Leave(rule, e.Size, e.Kind == EntryKind.Dir, e.Kind == EntryKind.Dir ? e.FilesInside ?? 0 : 1, e.Error);
                if (e.Kind != EntryKind.File) continue;
                if (e.Status != EntryStatus.Skipped)
                {
                    if (e.ItemId == MigrationIds.Files && QuarantineRules.Classify(Path.GetFileName(e.RelPath), []) is not QuarantineReason.None)
                        Leave(QuarantineRule, e.Size, false, 1, "Programs, scripts, macro documents and disk images are kept out (quarantine).");
                    else { bytes += e.Size; files++; }
                }
                if (DontLoseIt.Classify(RulePath(root, e.RelPath), e.Size) is not { } find) continue;
                bool taken = e.Status != EntryStatus.Skipped;
                finds.Add(new PlanEntry(Id, FindKey + e.RelPath, $"{find.Label}: {root.OriginalOf(e.RelPath)}", e.Size, taken,
                    taken ? (e.ItemId == MigrationIds.Secrets ? "Kept in the secrets folder." : null) : e.Error));
            }
            var where = root.OriginalPath ?? root.ReadPath;
            roots.Add(new PlanEntry(Id, RootKey + root.RelPrefix, where, bytes, Count: files));
            foreach (var (rule, l) in left)
                skips.Add(new PlanEntry(Id, $"{SkipKey}{rule}:{root.RelPrefix}", $"{where}: {l.Describe()}", l.Bytes, false, l.Reason, l.Files));
        }
        List<PlanEntry> list = [.. roots, .. finds, .. skips];
        if (facts is not null && estimate is not null)
            list.Add(new PlanEntry(Id, SpaceKey, $"Space on {facts.Root.TrimEnd('\\')} ({facts.FileSystem}, {facts.ClusterBytes / 1024} KB clusters)", estimate.Bytes, false, Count: estimate.Files));
        return list;
    }

    /// <summary>What a skip entry's rule means for the preview: caches, cloud, app-data, rebuildable, windows, secrets, app-rule, quarantine, other.</summary>
    public static string SkipCategory(PlanEntry entry)
    {
        var rule = entry.Key[SkipKey.Length..entry.Key.LastIndexOf(':')];
        return rule switch
        {
            "caches" => "caches",
            "cloud-placeholders" or "cloud-folders" => "cloud",
            "appdata-local" => "app-data",
            "build-output" => "rebuildable",
            "system-folders" or "system-files" or "windows-keys" or "settings-hives" => "windows",
            "secrets" => "secrets",
            QuarantineRule => "quarantine",
            _ when rule.StartsWith("app:", StringComparison.Ordinal) => "app-rule",
            _ => "other",
        };
    }

    sealed class Left(string reason)
    {
        public string Reason { get; } = reason;
        public long Bytes;
        public int Files, Folders;

        public string Describe() => (Folders, Files) switch
        {
            (0, _) => $"{Files} file(s)",
            _ => $"{Folders} folder(s) with {Files} file(s)",
        };
    }

    // ---- restore preview (task 3.5) ----

    /// <summary>
    /// The review's files: each copied file with where it goes (the pairing: the paired user's real folders, a folder for
    /// an unpaired user, Finish my move for another account; other drives under C:\From old PC), what is already there
    /// (identical: unticked; different: both kept), Defender's findings blocked, and the quarantine list (kept out; an
    /// opted-in signed file only after its online re-check). Reads only.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        var list = new List<RestoreAction>();
        foreach (var e in context.Backup.Entries(Id, EntryStatus.Copied))
        {
            ct.ThrowIfCancellationRequested();
            if (e.Kind != EntryKind.File) continue;
            if (AppShortcutsItem.ProgramOf(context.Backup, e) is not null) continue;      // after the apps, by the shortcuts item
            var (group, label) = Migration.Restore.RestorePreviews.GroupOf(e.RelPath);
            list.Add(Migration.Restore.RestorePreviews.FileStep(context, Id, e, group, label));
        }
        foreach (var q in context.Backup.Quarantine())
        {
            var verdict = q.OptedIn ? context.OptIns.FirstOrDefault(v => v.Row.SourcePath.Equals(q.SourcePath, StringComparison.OrdinalIgnoreCase) && v.Row.Sha256 == q.Sha256) : null;
            list.Add(new RestoreAction(Id, QuarantineKey + q.SourcePath, q.SourcePath, ItemJson.Write(q), verdict?.Allowed == true)
            {
                Group = QuarantineRule, GroupLabel = "Kept out: programs, scripts, macro documents and disk images", Bytes = q.Size,
                Locked = verdict?.Allowed != true,
                Reason = !q.OptedIn ? $"{DescribeQuarantine(q.Reason)} Signature: {q.SignatureStatus}{(q.Signer is { } s ? $" ({s})" : "")}."
                    : verdict is null ? "Opted in: restored only when it is still validly signed (checked online) and Defender found nothing."
                    : verdict.Why,
            });
        }
        return list;
    }

    // ---- restore (task 3.9) ----

    public RestorePhase Phase => RestorePhase.Files;

    public const string QuarantineKey = "quarantine:";

    /// <summary>
    /// A file step through <see cref="Migration.Restore.RestoreFileWriter"/> (conflicts, owner, Mark of the Web, times);
    /// an opted-in quarantined program only with an allowed verdict of the online re-check (<see cref="RestoreContext.OptIns"/>).
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct) =>
        action.Key.StartsWith(QuarantineKey, StringComparison.Ordinal)
            ? Migration.Restore.RestoreFileWriter.WriteOptedIn(context, action, ct)
            : Migration.Restore.RestoreFileWriter.Write(context, action, ct);

    /// <summary>Nothing of its own: the run's journal takes the files back.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    static string DescribeQuarantine(string code) =>
        Enum.GetValues<QuarantineReason>().FirstOrDefault(r => r != QuarantineReason.None && QuarantineRules.Code(r) == code) is var r and not QuarantineReason.None
            ? QuarantineRules.Describe(r) : "Kept out.";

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
