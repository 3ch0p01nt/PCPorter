using PCPorter.Migration.Files;

namespace PCPorter.Migration.Backup;

public enum RootKind { Profile, Drive }

/// <summary>One folder tree to back up.</summary>
/// <param name="ReadPath">Where it is read here: a snapshot path, the old drive's path, or the live path.</param>
/// <param name="RelPrefix">Its place in the backup (the start of every row's rel_path), e.g. users\bob or drives\D.</param>
/// <param name="Kind">Which exclude rules apply: a user profile's, or a drive's (paths relative to the drive root).</param>
/// <param name="RulePrefix">For a folder below a drive's root (C:\Projects): its path from the root ("Projects"), so drive rules see the whole path.</param>
/// <param name="SystemDrive">The old PC's Windows drive (its Users and Windows.old folders are not taken as data).</param>
/// <param name="OriginalPath">The folder as the old PC knows it (C:\Users\bob), for reports and the restore; null: same as <paramref name="ReadPath"/>.</param>
public sealed record BackupRoot(string ReadPath, string RelPrefix, RootKind Kind, string RulePrefix = "", bool SystemDrive = false, string? OriginalPath = null)
{
    /// <summary>Where a row of this root was on the old PC; null when the row is not under this root.</summary>
    public string? OriginalOf(string relPath)
    {
        var prefix = RelPrefix.Trim('\\');
        if (!relPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || (relPath.Length > prefix.Length && relPath[prefix.Length] != '\\')) return null;
        return (OriginalPath ?? ReadPath).TrimEnd('\\') + relPath[prefix.Length..];
    }

    /// <summary>Where a row was on the old PC, from the root that holds it (the longest prefix wins); null when none does.</summary>
    public static string? OriginalOf(IEnumerable<BackupRoot> roots, string relPath) =>
        roots.OrderByDescending(r => r.RelPrefix.Trim('\\').Length).Select(r => r.OriginalOf(relPath)).FirstOrDefault(p => p is not null);
}

/// <summary>
/// Walks the old PC's folders into plan rows (plan 2026-11-28 section 5.1): the smart excludes decide every folder and
/// file (skipped folders are not walked), links are recorded and never followed, the second and later names of a
/// hard-linked file are recorded against the first (stored once), cloud placeholders are skipped by attribute (never
/// opened), and names the backup drive cannot hold are mapped (<see cref="FolderNames"/>). Secrets go to the secrets
/// item (secrets\), everything else to files\. Nothing is read but folder listings and file metadata.
/// </summary>
/// <param name="sizeSkipped">Also size each skipped folder (a listing walk, links not followed, nothing opened), for the move plan preview.</param>
public sealed class FileEnumerator(IFileTree tree, ExcludeRules excludes, SpaceEstimate? estimate = null, bool sizeSkipped = false)
{
    /// <summary>At most this many entries are listed to size one skipped folder; past it the size is a lower bound.</summary>
    public const int MaxSizedEntries = 1_000_000;

    readonly Dictionary<string, string> _hardLinks = new(StringComparer.Ordinal);      // key -> first name's rel_path

    sealed record Folder(string ReadPath, string RulePath, string RelPath, string StoredPath, bool Secret, TreeEntry? Self, string? NameNote);

    /// <summary>The rows of <paramref name="root"/> in walk order (parents before their content). The root itself has no row.</summary>
    public IEnumerable<BackupEntry> Enumerate(BackupRoot root, CancellationToken ct = default)
    {
        var stack = new Stack<Folder>();
        stack.Push(new Folder(root.ReadPath, root.RulePrefix.Trim('\\'), root.RelPrefix.Trim('\\'), root.RelPrefix.Trim('\\'), false, null, null));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var folder = stack.Pop();
            IReadOnlyList<TreeEntry> entries;
            string? error = null;
            try { entries = tree.List(folder.ReadPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                entries = [];
                error = e is UnauthorizedAccessException ? "Windows refused access to this folder; its files were not backed up." : $"This folder could not be read: {e.Message}";
            }
            if (folder.Self is { } self)
                yield return Row(folder.Secret, folder.RelPath, folder.StoredPath, folder.NameNote, folder.ReadPath, EntryKind.Dir,
                    tree.FolderTimes(folder.ReadPath) is { } own ? self with { Times = own } : self) with
                {
                    Status = error is null ? EntryStatus.Planned : EntryStatus.Failed, Error = error,
                };
            else if (error is not null)
                yield return Row(false, folder.RelPath, folder.StoredPath, null, folder.ReadPath, EntryKind.Dir, default) with { Status = EntryStatus.Failed, Error = error };

            var names = entries.Select(e => e.Name).ToArray();
            var sorted = entries.OrderBy(e => e.Name, StringComparer.Ordinal).ToArray();
            var decisions = sorted.Select(e => Decide(root, folder, e, names)).ToArray();
            var stored = StoredNames(sorted, decisions);
            var children = new List<Folder>();
            for (int i = 0; i < sorted.Length; i++)
            {
                var e = sorted[i];
                var (decision, secret) = decisions[i];
                var rel = folder.RelPath + "\\" + e.Name;
                var read = Path.Combine(folder.ReadPath, e.Name);
                if (decision.Route == FileRoute.Skip)
                {
                    var skipped = Row(false, rel, rel, null, read, Kind(e), e) with { Status = EntryStatus.Skipped, Error = decision.Reason, SkipRule = decision.RuleId };
                    if (sizeSkipped && e.IsDirectory && !e.IsLink)
                    {
                        var (bytes, files) = SizeOf(read, ct);
                        skipped = skipped with { Size = bytes, FilesInside = files };
                    }
                    yield return skipped;
                    continue;
                }
                var (storedName, note) = stored[i];
                var storedPath = folder.StoredPath + "\\" + storedName;
                if (e.IsLink)
                {
                    var target = tree.LinkTarget(read);
                    yield return Row(secret, rel, storedPath, note, read, Kind(e), e) with
                    {
                        Status = EntryStatus.Skipped, LinkTarget = target,
                        Error = $"A link{(target is null ? "" : " to " + target)}: recorded, not followed.",
                    };
                }
                else if (e.IsDirectory)
                    children.Add(new Folder(read, Join(folder.RulePath, e.Name), rel, storedPath, secret, e, note));
                else
                    yield return File(secret, rel, storedPath, note, read, e);
            }
            for (int i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);     // walk in name order
        }
    }

    /// <summary>The files and bytes under a skipped folder: folder listings only, links neither followed nor counted, unreadable folders left out.</summary>
    (long Bytes, int Files) SizeOf(string folder, CancellationToken ct)
    {
        long bytes = 0;
        int files = 0, listed = 0;
        var pending = new Stack<string>([folder]);
        while (pending.Count > 0 && listed < MaxSizedEntries)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            IReadOnlyList<TreeEntry> entries;
            try { entries = tree.List(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var e in entries)
            {
                if (++listed > MaxSizedEntries) break;
                if (e.IsLink) continue;
                if (e.IsDirectory) pending.Push(Path.Combine(dir, e.Name));
                else { bytes += e.Size; files++; }
            }
        }
        return (bytes, files);
    }

    BackupEntry File(bool secret, string rel, string storedPath, string? note, string read, TreeEntry e)
    {
        var key = tree.HardLinkKey(read);
        if (key is not null && _hardLinks.TryGetValue(key, out var first))
            return Row(secret, rel, storedPath, note, read, EntryKind.HardLink, e) with
            {
                Status = EntryStatus.Skipped, LinkTarget = first, HardLinkGroup = key,
                Error = $"Another name of {first} (a hard link): stored once.",
            };
        if (key is not null) _hardLinks[key] = rel;
        estimate?.Add(e.Size, e.Attributes.HasFlag(FileAttributes.SparseFile) ? tree.Allocated(read) : null);
        return Row(secret, rel, storedPath, note, read, EntryKind.File, e) with { HardLinkGroup = key };
    }

    (FileDecision Decision, bool Secret) Decide(BackupRoot root, Folder folder, TreeEntry e, string[] siblings)
    {
        var rulePath = Join(folder.RulePath, e.Name);
        var d = root.Kind == RootKind.Profile
            ? excludes.ForProfile(rulePath, e.Attributes, e.IsDirectory && !e.IsLink, siblings)
            : excludes.ForDataDrive(rulePath, e.Attributes, e.IsDirectory && !e.IsLink, siblings, root.SystemDrive);
        return (d, d.Route == FileRoute.Secret || (folder.Secret && d.Route == FileRoute.Copy));
    }

    /// <summary>Stored names per area (files\, secrets\): only the entries that are stored take part.</summary>
    static (string Name, string? Note)[] StoredNames(TreeEntry[] sorted, (FileDecision Decision, bool Secret)[] decisions)
    {
        var result = new (string Name, string? Note)[sorted.Length];
        foreach (var area in new[] { false, true })
        {
            var idx = Enumerable.Range(0, sorted.Length).Where(i => decisions[i].Decision.Route != FileRoute.Skip && decisions[i].Secret == area).ToArray();
            var names = FolderNames.Assign(idx.Select(i => sorted[i].Name).ToArray());
            for (int k = 0; k < idx.Length; k++) result[idx[k]] = names[k];
        }
        return result;
    }

    static BackupEntry Row(bool secret, string rel, string storedPath, string? note, string read, EntryKind kind, TreeEntry e) =>
        new(secret ? MigrationIds.Secrets : MigrationIds.Files, rel, read, kind, kind == EntryKind.File || kind == EntryKind.HardLink ? e.Size : 0, e.Times, e.Attributes)
        {
            StoredPath = storedPath.Equals(rel, StringComparison.Ordinal) ? null : storedPath,
            NameNote = note,
        };

    static EntryKind Kind(TreeEntry e) =>
        e.IsLink ? (e.ReparseTag == TreeEntry.SymlinkTag ? EntryKind.Symlink : EntryKind.Junction) : e.IsDirectory ? EntryKind.Dir : EntryKind.File;

    static string Join(string a, string b) => a.Length == 0 ? b : a + "\\" + b;
}
