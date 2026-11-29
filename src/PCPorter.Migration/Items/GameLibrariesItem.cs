using System.Text;
using System.Text.Json;
using PCPorter.Collectors;
using PCPorter.Collectors.Apps;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Items;

/// <summary>A file kept byte for byte (base64), so the restore can put it back exactly.</summary>
public sealed record KeptFile(string Name, string Data)
{
    /// <summary>The bytes (not written: <see cref="Data"/> holds them; decoding a stranger's bad base64 throws <see cref="FormatException"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[] Bytes => Convert.FromBase64String(Data);
}

public sealed record SteamGame(string AppId, string? Name, string? InstallDir, KeptFile Manifest);

/// <param name="Path">The library folder as the old PC knew it (D:\SteamLibrary).</param>
/// <param name="Read">False: on another drive of the old PC; only its path is known.</param>
public sealed record SteamLibrary(string Path, bool Read, IReadOnlyList<SteamGame> Games);

public sealed record EpicGame(string AppName, string? DisplayName, string? InstallLocation, KeptFile Manifest);

/// <summary>Item "game-libraries", key "libraries": what re-links installed games to Steam and Epic on the new PC.</summary>
public sealed record GameLibrariesPayload(string? SteamRoot, KeptFile? LibraryFolders, IReadOnlyList<SteamLibrary> Steam,
    IReadOnlyList<EpicGame> Epic, KeptFile? EpicLauncherInstalled, IReadOnlyList<string> Notes);

/// <summary>
/// Steam and Epic game libraries (plan 7.3): Steam's libraryfolders.vdf and every appmanifest_*.acf, Epic's
/// manifests (*.item) and LauncherInstalled.dat, kept byte for byte with the parsed ids, names and folders. Games are not
/// copied (they are reinstalled by the launcher, or a library drive is plugged into the new PC); with these files the
/// launcher finds a library's games again instead of downloading them. Read-only; files are size-capped.
/// </summary>
public sealed class GameLibrariesItem : IBackupItem, IRestorePreview
{
    public const string ItemId = "game-libraries", PayloadKey = "libraries";
    const long MaxFileBytes = 1 << 20;
    const int MaxManifests = 5000;

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Apps;

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        var p = Read(context.RequireOldPc(), ct);
        return [.. p.Steam.Select(l => new PlanEntry(Id, "steam:" + l.Path, $"Steam library {l.Path}: {l.Games.Count} game(s)", Note: l.Read ? null : "On another drive of the old PC.")),
                .. p.Epic.Select(g => new PlanEntry(Id, "epic:" + g.AppName, $"Epic: {g.DisplayName ?? g.AppName}"))];
    }

    /// <summary>Steam and Epic libraries re-linked after the launcher is installed (plan 7.3); the games themselves are not copied.</summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return [];
        var p = ItemJson.Read<GameLibrariesPayload>(json);
        var list = new List<RestoreAction>();
        foreach (var lib in p.Steam)
            list.Add(new RestoreAction(Id, "steam:" + lib.Path, $"Steam library {lib.Path}: {lib.Games.Count} game(s)", ItemJson.Write(lib), lib.Read && lib.Games.Count > 0)
            {
                Group = "steam", GroupLabel = "Steam (after Steam is installed)", Locked = !lib.Read,
                Reason = lib.Read ? "Re-linked: plug the library drive in, or Steam downloads the games again." : "On another drive of the old PC: only its path is known.",
            });
        foreach (var g in p.Epic)
            list.Add(new RestoreAction(Id, "epic:" + g.AppName, $"Epic game {g.DisplayName ?? g.AppName}", ItemJson.Write(g), true)
            {
                Group = "epic", GroupLabel = "Epic Games (after the launcher is installed)", Reason = g.InstallLocation is { } l ? $"Was at {l}." : null,
            });
        return list;
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var payload = Read(context.RequireOldPc(), ct);
        if (payload.SteamRoot is null && payload.Epic.Count == 0) return ItemResult.Ok;
        store.SavePayload(Id, PayloadKey, ItemJson.Write(payload));
        return new ItemResult(payload.Notes);
    }

    public static GameLibrariesPayload Read(ISystemSource source, CancellationToken ct = default)
    {
        var notes = new List<string>();
        var (root, folders, libraries) = Steam(source, notes, ct);
        var epic = Epic(source, notes, ct);
        var installed = Keep(source.MapPath(@"%ProgramData%\Epic\UnrealEngineLauncher\LauncherInstalled.dat"), notes);
        return new GameLibrariesPayload(root, folders, libraries, epic, installed, notes);
    }

    static (string? Root, KeptFile? Folders, List<SteamLibrary> Libraries) Steam(ISystemSource source, List<string> notes, CancellationToken ct)
    {
        var candidates = new List<string?>();
        var software = source.OpenHive(Hive.Software);
        candidates.Add(software?.Open(@"WOW6432Node\Valve\Steam")?.GetString("InstallPath"));
        candidates.Add(software?.Open(@"Valve\Steam")?.GetString("InstallPath"));
        foreach (var u in source.Users) candidates.Add(source.OpenHive(Hive.NtUser, u)?.Open(@"Software\Valve\Steam")?.GetString("SteamPath"));
        candidates.Add(SourcePaths.Expand(@"%ProgramFiles(x86)%\Steam", source.OriginalSystemDrive));
        var root = candidates.OfType<string>().Select(Clean).FirstOrDefault(r => r.Length > 3 && source.MapPath(r) is { } m && SourcePresence.IsFolder(m));
        if (root is null) return (null, null, []);

        var folders = Keep(source.MapPath(root + @"\steamapps\libraryfolders.vdf"), notes);
        var paths = new List<string> { root };
        if (folders is not null)
        {
            var node = Vdf.Parse(Encoding.UTF8.GetString(folders.Bytes)).Child("libraryfolders") ?? new VdfNode();
            foreach (var child in node.Children.Values) if (child["path"] is { } p) paths.Add(Clean(p));
            foreach (var (k, v) in node.Values) if (int.TryParse(k, out _)) paths.Add(Clean(v));      // the old format
        }
        var libraries = new List<SteamLibrary>();
        int manifests = 0;
        foreach (var lib in paths.Where(p => p.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var mapped = source.MapPath(lib + @"\steamapps");
            if (mapped is null) { libraries.Add(new SteamLibrary(lib, false, [])); continue; }
            var games = new List<SteamGame>();
            foreach (var acf in SourceFiles.Files(mapped, "appmanifest_*.acf").Order(StringComparer.OrdinalIgnoreCase))
            {
                if (++manifests > MaxManifests) { notes.Add($"More than {MaxManifests} Steam game manifests; the rest were not kept."); break; }
                if (Keep(acf, notes) is not { } kept) continue;
                var state = Vdf.Parse(Encoding.UTF8.GetString(kept.Bytes)).Child("AppState");
                if (state?["appid"] is not { } id) { notes.Add($"{kept.Name} is not a Steam game manifest; it was not kept."); continue; }
                games.Add(new SteamGame(id, state["name"], state["installdir"], kept));
            }
            libraries.Add(new SteamLibrary(lib, true, games));
        }
        return (root, folders, libraries);
    }

    static List<EpicGame> Epic(ISystemSource source, List<string> notes, CancellationToken ct)
    {
        var list = new List<EpicGame>();
        if (source.MapPath(@"%ProgramData%\Epic\EpicGamesLauncher\Data\Manifests") is not { } dir) return list;
        foreach (var item in SourceFiles.Files(dir, "*.item").Order(StringComparer.OrdinalIgnoreCase).Take(MaxManifests))
        {
            ct.ThrowIfCancellationRequested();
            if (Keep(item, notes) is not { } kept) continue;
            try
            {
                using var doc = JsonDocument.Parse(kept.Bytes, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                list.Add(new EpicGame(Str(r, "AppName") ?? Path.GetFileNameWithoutExtension(item), Str(r, "DisplayName"), Str(r, "InstallLocation"), kept));
            }
            catch (JsonException) { notes.Add($"{kept.Name} is not an Epic manifest; it was not kept."); }
        }
        return list;
    }

    /// <summary>The file's bytes, or null when missing, unreadable or over the size cap (with a note).</summary>
    static KeptFile? Keep(string? path, List<string> notes)
    {
        if (path is null || !SourcePresence.IsFile(path)) return null;
        try { return new KeptFile(Path.GetFileName(path), Convert.ToBase64String(SourceFiles.ReadAllBytes(path, MaxFileBytes))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notes.Add($"{Path.GetFileName(path)} could not be read: {e.Message}");
            return null;
        }
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    static string Clean(string p) => p.Trim().Trim('"').Replace('/', '\\').Replace(@"\\", @"\").TrimEnd('\\');

    /// <summary>
    /// A libraryfolders.vdf for the new PC listing <paramref name="libraries"/> (Steam's own format: index, path,
    /// apps with their ids), so a library drive plugged into the new PC is known to Steam again.
    /// </summary>
    public static string LibraryFoldersVdf(IEnumerable<SteamLibrary> libraries)
    {
        var sb = new StringBuilder("\"libraryfolders\"\n{\n");
        int i = 0;
        foreach (var lib in libraries)
        {
            sb.Append($"\t\"{i++}\"\n\t{{\n\t\t\"path\"\t\t\"{Escape(lib.Path)}\"\n\t\t\"apps\"\n\t\t{{\n");
            foreach (var g in lib.Games) sb.Append($"\t\t\t\"{Escape(g.AppId)}\"\t\t\"0\"\n");
            sb.Append("\t\t}\n\t}\n");
        }
        return sb.Append("}\n").ToString();
    }

    static string Escape(string s) => s.Replace(@"\", @"\\").Replace("\"", "\\\"");
}
