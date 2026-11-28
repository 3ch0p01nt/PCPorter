using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Core;
using PCPorter.Core.Snapshots;

namespace PCPorter.Migration.Backup;

/// <summary>A folder to back up as the old PC knows it (C:\Users\bob, D:\Photos) and where it goes in the backup.</summary>
public sealed record SelectedFolder(string OriginalPath, string RelPrefix, RootKind Kind, string RulePrefix = "", bool SystemDrive = false);

public enum SourceKind { Live, OldDrive, Image }

/// <summary>
/// Where a backup reads from (plan 5.3 "snapshots per volume", 4.2 dead PC, image files): the roots to walk (each
/// selected folder mapped to a readable path), the reader, and what to dispose afterwards (snapshots, a mounted image).
/// Old drives and images are read only through <see cref="Confine"/> (links and paths outside the drive refused).
/// </summary>
public sealed class BackupSource : IDisposable
{
    readonly List<IDisposable> _owned;
    readonly string? _confineRoot;

    BackupSource(SourceKind kind, IReadOnlyList<BackupRoot> roots, IReadOnlyList<string> notes, List<IDisposable> owned, string? confineRoot, ISystemSource? system)
    {
        Kind = kind;
        Roots = roots;
        Notes = notes;
        _owned = owned;
        _confineRoot = confineRoot;
        OldPc = system;
    }

    public SourceKind Kind { get; }
    /// <summary>The old PC as the items read it (registry hives, users): the old drive's Windows, or the live PC's scan source when given.</summary>
    public ISystemSource? OldPc { get; }
    public IReadOnlyList<BackupRoot> Roots { get; }
    /// <summary>Plain-language notes for the preview and report (no snapshot on a drive, a folder on another drive...).</summary>
    public IReadOnlyList<string> Notes { get; }
    public ISourceReader Reader { get; } = new NoRecallSource();

    /// <summary>Confines file access in this flow (and the copy threads it starts) to the old drive; nothing to do for the live PC.</summary>
    public IDisposable Confine() => _confineRoot is null ? new Nothing() : SourceFiles.Confine(_confineRoot);

    public void Dispose()
    {
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            try { _owned[i].Dispose(); }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        _owned.Clear();
    }

    /// <summary>
    /// The running PC: one VSS snapshot per NTFS/ReFS volume that holds a selected folder (locked files are read from
    /// it, the PC stays usable); exFAT/FAT volumes have no snapshots, so they are read live and a file another program
    /// keeps locked becomes a failed row (Retry later). A snapshot that cannot be made (not elevated) falls back to live
    /// reading with a note.
    /// </summary>
    /// <param name="system">The running PC as the items read it (a <c>LiveSource</c>); not owned.</param>
    public static BackupSource Live(IEnumerable<SelectedFolder> selection, IVolumeProbe volumes, ISnapshotProvider snapshots, ISystemSource? system = null)
    {
        var notes = new List<string>();
        var owned = new List<IDisposable>();
        var byVolume = new Dictionary<string, Func<string, string>>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<BackupRoot>();
        foreach (var f in selection)
        {
            var volume = Path.GetPathRoot(f.OriginalPath);
            if (volume is not { Length: 3 }) { notes.Add($"{f.OriginalPath} is not on a local drive; it was left out."); continue; }
            if (!byVolume.TryGetValue(volume, out var map))
            {
                map = p => p;
                var fs = volumes.Read(volume)?.FileSystem;
                if (TargetDrive.FormatOf(fs).HasJournal)          // NTFS, ReFS: VSS works there
                {
                    try
                    {
                        var snapshot = snapshots.Create(volume);
                        owned.Add(snapshot);
                        map = snapshot.Map;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or System.Management.ManagementException)
                    {
                        notes.Add($"No snapshot of {volume.TrimEnd('\\')} could be made ({e.Message}). Files other programs keep open there are listed as failed; close those programs and press Retry.");
                    }
                }
                else
                    notes.Add($"Drive {volume.TrimEnd('\\')} ({fs ?? "unknown format"}) cannot have a snapshot: files other programs keep open there are listed as failed; close those programs and press Retry.");
                byVolume[volume] = map;
            }
            var readPath = map(f.OriginalPath);
            if (!Directory.Exists(Core.IO.LongPath.ForWin32(readPath))) { notes.Add($"{f.OriginalPath} was not found."); continue; }
            roots.Add(new BackupRoot(readPath, f.RelPrefix, f.Kind, f.RulePrefix, f.SystemDrive, f.OriginalPath));
        }
        return new BackupSource(SourceKind.Live, roots, notes, owned, confineRoot: null, system);
    }

    /// <summary>
    /// Another PC's drive (dead-PC mode): its Windows is checked (<see cref="OfflineSource"/>: not the running Windows),
    /// then each selected folder is mapped onto it; folders on the old PC's other drives are left out with a note.
    /// </summary>
    /// <param name="runningWindowsDrive">Test hook only (see <see cref="OfflineSource"/>).</param>
    /// <exception cref="SourceRejectedException">Not another PC's Windows drive.</exception>
    public static BackupSource OldDrive(string root, Func<ISystemSource, IEnumerable<SelectedFolder>> selection, string? runningWindowsDrive = null) =>
        OldDrive(new OfflineSource(root, runningWindowsDrive), selection, SourceKind.OldDrive, []);

    static BackupSource OldDrive(OfflineSource source, Func<ISystemSource, IEnumerable<SelectedFolder>> selection, SourceKind kind, List<IDisposable> owned)
    {
        var notes = new List<string>(source.Notes);
        var roots = new List<BackupRoot>();
        using (SourceFiles.Confine(source.ReadRoot))
        {
            foreach (var f in selection(source))
            {
                if (source.MapPath(f.OriginalPath) is not { } read) { notes.Add($"{f.OriginalPath} was on another drive of the old PC; plug that drive in to back it up."); continue; }
                if (!SourcePresence.IsFolder(read)) { notes.Add($"{f.OriginalPath} was not found on the old drive."); continue; }
                roots.Add(new BackupRoot(read.TrimEnd('\\'), f.RelPrefix, f.Kind, f.RulePrefix, f.SystemDrive, f.OriginalPath));
            }
        }
        owned.Add(source);
        return new BackupSource(kind, roots, notes, owned, source.ReadRoot, source);
    }

    /// <summary>
    /// A disk image as the old PC (VHD, VHDX, or a Windows Backup system image folder): mounted read-only, and the
    /// volume that holds Windows is backed up like an old drive. Unmounted on dispose.
    /// </summary>
    /// <exception cref="SourceRejectedException">No Windows found in the image, or it cannot be mounted.</exception>
    public static BackupSource Image(string path, IDiskImageMounter mounter, Func<ISystemSource, IEnumerable<SelectedFolder>> selection,
        Func<string, OfflineSource>? open = null)
    {
        open ??= root => new OfflineSource(root);
        var images = File.Exists(path) ? [path] : WindowsBackupImage.Find(path);
        if (images.Count == 0) throw new SourceRejectedException($"No disk image (.vhd, .vhdx or a Windows Backup system image) was found at {path}.");
        foreach (var image in images)
        {
            IMountedImage mounted;
            try { mounted = mounter.MountReadOnly(image); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new SourceRejectedException($"{Path.GetFileName(image)} could not be opened read-only: {e.Message}");
            }
            foreach (var volume in mounted.VolumeRoots)
            {
                OfflineSource source;
                try { source = open(volume); }
                catch (SourceRejectedException) { continue; }
                return OldDrive(source, selection, SourceKind.Image, [mounted]);
            }
            mounted.Dispose();
        }
        throw new SourceRejectedException("No Windows installation was found in the image.");
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }
}

/// <summary>The default selection (plan 5.6): each user profile, whole (with the excludes), and C:\Users\Public.</summary>
public static class BackupSelection
{
    public static IReadOnlyList<SelectedFolder> Default(ISystemSource source)
    {
        var list = new List<SelectedFolder>();
        foreach (var u in source.Users)
        {
            if (u.OriginalPath is not { } home) continue;
            list.Add(new SelectedFolder(home, @"users\" + NameMap.Safe(u.UserName).Name, RootKind.Profile));
        }
        list.Add(new SelectedFolder(source.OriginalSystemDrive.TrimEnd('\\') + @"\Users\Public", @"users\Public", RootKind.Profile));
        return list;
    }
}
