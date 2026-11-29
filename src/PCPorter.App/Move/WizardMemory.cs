using System.IO;
using System.Text.Json;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Restore;
using Serilog;

namespace PCPorter.App.Move;

/// <summary>
/// Where a move wizard was when PCPorter closed (plan 11 "page memory": a half-done run is resumed, never redone): which
/// wizard, its step, and the choices needed to pick the run up again. Only paths, ids and ticks, never a secret or scan
/// data. <see cref="Wizard"/> is <see cref="Backup"/> or <see cref="Restore"/>.
/// </summary>
public sealed record WizardState(string Wizard, int Step)
{
    public const string Backup = "backup", Restore = "restore";

    // ---- the backup ----
    public BackupFrom? From { get; init; }
    public string? SaveRoot { get; init; }
    public string? DriveRoot { get; init; }
    public string? ImagePath { get; init; }
    /// <summary>The case folder the run writes into (a resumed run tops it up).</summary>
    public string? BackupFolder { get; init; }
    public List<string> LeftOut { get; init; } = [];
    public List<string> LeftOutFolders { get; init; } = [];
    public List<string>? OnlyUsers { get; init; }
    /// <summary>The selection tree's picks as "item|key|1" (ticked) or "item|key|0".</summary>
    public List<string> Picks { get; init; } = [];
    public VerifyMode Verify { get; init; } = VerifyMode.Full;

    // ---- the restore ----
    public RestoreFrom? RestoreSource { get; init; }
    public string? SourcePath { get; init; }
    public string? RunId { get; init; }

    public DateTime SavedUtc { get; init; } = DateTime.UtcNow;

    /// <summary>The backup choice to go on with: into the case folder the run made, when it is still there.</summary>
    public BackupChoice? ToChoice()
    {
        if (Wizard != Backup || From is not { } from || SaveRoot is null) return null;
        var root = BackupFolder is { } f && BackupSession.IsBackupFolder(f) ? f : SaveRoot;
        var picks = new Dictionary<(string, string), bool>();
        foreach (var p in Picks)
            if (p.Split('|') is [var item, .. var middle, var on] && middle.Length > 0 && on is "0" or "1") picks[(item, string.Join('|', middle))] = on == "1";
        return new BackupChoice(from, root)
        {
            DriveRoot = DriveRoot, ImagePath = ImagePath, Verify = Verify,
            LeftOut = LeftOut.ToHashSet(StringComparer.Ordinal),
            LeftOutFolders = LeftOutFolders.ToHashSet(StringComparer.OrdinalIgnoreCase),
            OnlyUsers = OnlyUsers?.ToHashSet(StringComparer.OrdinalIgnoreCase),
            Picks = picks,
        };
    }

    /// <summary>A backup wizard's state for <paramref name="choice"/> (its run writing into <paramref name="folder"/>).</summary>
    public static WizardState OfBackup(int step, BackupChoice choice, string? folder) => new(Backup, step)
    {
        From = choice.From, SaveRoot = choice.SaveRoot, DriveRoot = choice.DriveRoot, ImagePath = choice.ImagePath, BackupFolder = folder,
        LeftOut = [.. choice.LeftOut.Order(StringComparer.Ordinal)],
        LeftOutFolders = [.. choice.LeftOutFolders.Order(StringComparer.OrdinalIgnoreCase)],
        OnlyUsers = choice.OnlyUsers?.Order(StringComparer.OrdinalIgnoreCase).ToList(),
        Picks = [.. choice.Picks.Select(p => $"{p.Key.Item}|{p.Key.Key}|{(p.Value ? 1 : 0)}").Order(StringComparer.Ordinal)],
        Verify = choice.Verify,
    };
}

/// <summary>
/// The move wizards' memory in one small JSON file (%LocalAppData%\PCPorter\move-wizard.json; the test mode keeps it in
/// its temp folder). Written atomically (a temporary file, then a replace), so a crash never leaves half a file. A file
/// that cannot be read is dropped: the Move page then simply starts at its entries.
/// </summary>
public sealed class WizardMemory(string file)
{
    // Read back strictly: a null list, a null pick or a missing field is a broken file (forgotten), not a crash at start-up.
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true,
        TypeInfoResolver = Core.Security.UntrustedJson.Resolver(), Converters = { Core.Security.UntrustedJson.NoNullElements },
    };

    /// <summary>The file holds a few paths and picks; a larger one is not read.</summary>
    const long MaxBytes = 1 << 20;

    public string File => file;

    public static string DefaultFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCPorter", "move-wizard.json");

    public WizardState? Load()
    {
        try
        {
            if (!System.IO.File.Exists(file)) return null;
            if (new FileInfo(file).Length <= MaxBytes
                && JsonSerializer.Deserialize<WizardState>(System.IO.File.ReadAllText(file), Json) is { Wizard: WizardState.Backup or WizardState.Restore } state)
                return state;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Log.Warning(e, "the move wizard's memory could not be read; it is forgotten");
        }
        Clear();
        return null;
    }

    public void Save(WizardState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(state with { SavedUtc = DateTime.UtcNow }, Json));
            System.IO.File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warning(e, "the move wizard's memory could not be saved"); }
    }

    public void Clear()
    {
        try { System.IO.File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warning(e, "the move wizard's memory could not be removed"); }
    }

    /// <summary>
    /// What to reopen at start-up: a backup the wizard was running (or had stopped) when PCPorter closed, or a restore
    /// whose run on this PC is still pending. Anything else is not half done: forgotten, and null.
    /// </summary>
    public static WizardState? HalfDone(WizardState? state, IReadOnlyList<RunInfo> runs, int backupRunStep, int restoreRunStep)
    {
        switch (state)
        {
            case { Wizard: WizardState.Backup } b when b.Step >= backupRunStep && b.ToChoice() is not null:
                return b;
            case { Wizard: WizardState.Restore } r when r.Step >= restoreRunStep && r.RestoreSource is not null && r.SourcePath is not null
                && (r.RunId is { } id ? runs.Any(x => x.RunId == id && x.State == RunState.Pending) : runs.Any(x => x.State == RunState.Pending)):
                return r;
            default:
                return null;
        }
    }
}
