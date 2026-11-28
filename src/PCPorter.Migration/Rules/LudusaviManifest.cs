namespace PCPorter.Migration.Rules;

/// <summary>One "when" constraint of a manifest path: the OS and/or store it applies to (null: any).</summary>
public sealed record GameConstraint(string? Os, string? Store);

/// <summary>A file path or registry key of a game, with its tags (save, config) and constraints.</summary>
public sealed record GamePath(string Path, IReadOnlyList<string> Tags, IReadOnlyList<GameConstraint> When)
{
    /// <summary>Applies on Windows: no constraint, or one without an OS or with os: windows.</summary>
    public bool OnWindows => When.Count == 0 || When.Any(w => w.Os is null || w.Os.Equals("windows", StringComparison.OrdinalIgnoreCase));
}

/// <summary>One game of the Ludusavi manifest.</summary>
/// <param name="Alias">The game this entry is another name of (its other fields are then ignored).</param>
public sealed record GameEntry(string Name, IReadOnlyList<GamePath> Files, IReadOnlyList<GamePath> Registry, IReadOnlyList<string> InstallDirs,
    long? SteamId, long? GogId, string? Alias);

/// <summary>
/// The Ludusavi manifest (github.com/mtkennerly/ludusavi-manifest, data CC BY-NC-SA 4.0): where games keep their saves.
/// Paths use placeholders (&lt;winAppData&gt;, &lt;winLocalAppData&gt;, &lt;winLocalAppDataLow&gt;, &lt;winDocuments&gt;,
/// &lt;home&gt;, &lt;storeUserId&gt;, &lt;base&gt;, ...) and globs; registry keys are HKEY_CURRENT_USER/Software/... with "/".
/// PCPorter bundles a small snapshot (no network); <see cref="Parse"/> reads any manifest in the same format.
/// </summary>
public static class LudusaviManifest
{
    public const string ResourceName = "rules/games/ludusavi.yaml";
    public const int MaxBytes = 64 << 20;

    /// <exception cref="InvalidDataException">Not a manifest in the supported YAML subset.</exception>
    public static IReadOnlyList<GameEntry> Parse(string yaml)
    {
        if (yaml.Length > MaxBytes) throw new InvalidDataException("The manifest is too large.");
        if (MiniYaml.Parse(yaml) is not YamlMap root) throw new InvalidDataException("The manifest must be a list of games by name.");
        var games = new List<GameEntry>(root.Entries.Count);
        foreach (var (name, node) in root.Entries)
        {
            if (name.Length == 0 || node is not YamlMap game) continue;        // an entry with no data
            games.Add(new GameEntry(name, Paths(game["files"]), Paths(game["registry"]),
                game["installDir"] is YamlMap dirs ? dirs.Entries.Select(e => e.Key).ToList() : [],
                Id(game["steam"]), Id(game["gog"]), (game["alias"] as YamlScalar)?.Value is { Length: > 0 } a ? a : null));
        }
        return games;
    }

    /// <summary>The snapshot shipped inside PCPorter.</summary>
    public static IReadOnlyList<GameEntry> Bundled()
    {
        using var s = typeof(LudusaviManifest).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The bundled game save list is missing from this build.");
        using var reader = new StreamReader(s);
        return Parse(reader.ReadToEnd());
    }

    static List<GamePath> Paths(YamlNode? node)
    {
        if (node is not YamlMap map) return [];
        var list = new List<GamePath>(map.Entries.Count);
        foreach (var (path, value) in map.Entries)
        {
            var info = value as YamlMap;
            var tags = info?["tags"] is YamlSeq t ? t.Items.OfType<YamlScalar>().Select(s => s.Value).ToList() : [];
            var when = info?["when"] is YamlSeq w
                ? w.Items.OfType<YamlMap>().Select(c => new GameConstraint(Text(c["os"]), Text(c["store"]))).ToList()
                : [];
            list.Add(new GamePath(path, tags, when));
        }
        return list;
    }

    static string? Text(YamlNode? n) => n is YamlScalar { Value.Length: > 0 } s ? s.Value : null;

    static long? Id(YamlNode? node) => node is YamlMap m && m["id"] is YamlScalar s && long.TryParse(s.Value, out var id) && id > 0 ? id : null;
}
