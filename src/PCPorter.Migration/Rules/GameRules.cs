using System.Text;
using System.Text.Json;

namespace PCPorter.Migration.Rules;

/// <summary>
/// Turns Ludusavi manifest games into app rules ("game-&lt;name&gt;"), so their saves are backed up like any app's data
/// (also from AppData\Local and LocalLow, which the excludes otherwise leave out). Only Windows paths inside the user's
/// profile are used: &lt;winAppData&gt;, &lt;winLocalAppData&gt;, &lt;winLocalAppDataLow&gt;, &lt;winDocuments&gt; and
/// &lt;home&gt;; store user ids and the user name become "*". Saves in a game's install folder (&lt;base&gt;, &lt;root&gt;),
/// ProgramData or Public are not taken (the game is installed fresh). Registry keys under HKEY_CURRENT_USER\Software
/// are kept. Every rule goes through <see cref="RuleFile.Parse(string, string)"/>, so the same checks apply as to a
/// rule file the owner writes.
/// </summary>
public static class GameRules
{
    public const string IdPrefix = "game-";
    const int MaxRulePaths = 100;

    static readonly (string Placeholder, string Variable)[] Roots =
    [
        ("<winAppData>", "%AppData%"),
        ("<winLocalAppDataLow>", "%LocalLow%"),
        ("<winLocalAppData>", "%LocalAppData%"),
        ("<winDocuments>", @"%UserProfile%\Documents"),
        ("<home>", "%UserProfile%"),
    ];

    static readonly (string Folder, string Variable)[] ProfileFolders =
    [
        (@"%UserProfile%\AppData\Roaming", "%AppData%"),
        (@"%UserProfile%\AppData\LocalLow", "%LocalLow%"),
        (@"%UserProfile%\AppData\Local", "%LocalAppData%"),
    ];

    /// <summary>The bundled manifest as rules.</summary>
    public static RuleSet Bundled() => From(LudusaviManifest.Bundled());

    public static RuleSet From(IEnumerable<GameEntry> games)
    {
        var rules = new List<AppRule>();
        var problems = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in games)
        {
            if (game.Alias is not null) continue;
            var files = game.Files.Where(f => f.OnWindows).Select(f => RulePath(f.Path)).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRulePaths).ToList();
            var registry = game.Registry.Select(r => RegistryKey(r.Path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
            if (files.Count == 0 && registry.Count == 0) continue;
            var id = UniqueId(game.Name, ids);
            var json = JsonSerializer.Serialize(new { format = RuleFile.CurrentFormat, id, name = Name(game.Name), files, registry });
            try { rules.Add(RuleFile.Parse(json, "game save list: " + Name(game.Name))); }
            catch (RuleFileException e) { problems.Add(e.Message); }
        }
        return new RuleSet(rules, problems);
    }

    /// <summary>A manifest path as a rule path, or null when it is not in the user's profile on Windows.</summary>
    public static string? RulePath(string manifestPath)
    {
        var p = manifestPath.Replace('/', '\\').TrimEnd('\\');
        string? converted = null;
        foreach (var (placeholder, variable) in Roots)
            if (p.StartsWith(placeholder, StringComparison.Ordinal) && (p.Length == placeholder.Length || p[placeholder.Length] == '\\'))
            {
                converted = variable + p[placeholder.Length..];
                break;
            }
        if (converted is null) return null;
        foreach (var (folder, variable) in ProfileFolders)
            if (converted.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (converted.Length == folder.Length || converted[folder.Length] == '\\'))
            {
                converted = variable + converted[folder.Length..];
                break;
            }
        converted = converted.Replace("<storeUserId>", "*", StringComparison.Ordinal).Replace("<osUserName>", "*", StringComparison.Ordinal);
        if (converted.IndexOfAny(['<', '>', '?', '[', ']', '{', '}']) >= 0) return null;     // other placeholders, glob classes
        return converted;
    }

    /// <summary>HKEY_CURRENT_USER/Software/... as HKCU\Software\...; other hives are not taken.</summary>
    public static string? RegistryKey(string manifestKey)
    {
        var k = manifestKey.Replace('/', '\\').TrimEnd('\\');
        const string Hkcu = @"HKEY_CURRENT_USER\";
        return k.StartsWith(Hkcu, StringComparison.OrdinalIgnoreCase) ? @"HKCU\" + k[Hkcu.Length..] : null;
    }

    static string Name(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 200 ? clean[..200] : clean.Length == 0 ? "Game" : clean;
    }

    static string UniqueId(string name, HashSet<string> taken)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length == 0) slug = "game";
        if (slug.Length > 52) slug = slug[..52].TrimEnd('-');
        var id = IdPrefix + slug;
        for (int n = 2; !taken.Add(id); n++) id = $"{IdPrefix}{slug}-{n}";
        return id;
    }
}
