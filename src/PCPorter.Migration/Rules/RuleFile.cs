using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCPorter.Migration.Rules;

/// <summary>Which profile folder a rule path starts from.</summary>
public enum RuleRoot { UserProfile, AppData, LocalAppData, LocalLow }

/// <summary>A checked rule path: <see cref="Root"/> plus the rest, both as written and profile-relative.</summary>
public sealed record RulePath(RuleRoot Root, string Rest, string Written)
{
    /// <summary>Relative to the user's profile folder, e.g. AppData\Roaming\Notepad++\config.xml.</summary>
    public string ProfileRelative => RootFolder(Root) + (RootFolder(Root).Length > 0 && Rest.Length > 0 ? "\\" : "") + Rest;

    public PathPattern Pattern => PathPattern.Parse(ProfileRelative);

    internal static string RootFolder(RuleRoot root) => root switch
    {
        RuleRoot.AppData => @"AppData\Roaming",
        RuleRoot.LocalAppData => @"AppData\Local",
        RuleRoot.LocalLow => @"AppData\LocalLow",
        _ => "",
    };
}

/// <summary>A folder or file the files item leaves out, with the reason shown in the preview and Backup.html.</summary>
public sealed record SkipRule(RulePath Path, string Reason);

/// <summary>One app's rule (docs/rules-format.md). <see cref="Source"/> names the file it came from.</summary>
public sealed record AppRule(string Id, string Name, IReadOnlyList<string> Processes, bool RestoreAfterInstall,
    IReadOnlyList<RulePath> Files, IReadOnlyList<SkipRule> Skip, IReadOnlyList<string> Registry, string Source);

public sealed class RuleFileException(string source, string reason) : Exception($"{source}: {reason}")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Reads one rules\apps\*.json file, strictly: size and depth caps, no unknown or duplicate fields, no comments,
/// every path starting at a profile variable and staying inside it, registry keys only under HKCU\Software and never
/// where Windows starts programs from. A rule file may come from anyone (the owner adds rules), so anything
/// unexpected rejects the whole file.
/// </summary>
public static class RuleFile
{
    public const int CurrentFormat = 1;
    public const int MaxBytes = 64 * 1024;
    const int MaxDepth = 4;
    const int MaxPaths = 100, MaxRegistry = 50, MaxProcesses = 20, MaxPathLength = 260, MaxRegistryLength = 255, MaxText = 200;

    static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant);
    static readonly Regex ProcessPattern = new(@"^[A-Za-z0-9][A-Za-z0-9 ._+()-]{0,63}\.exe$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    static readonly Dictionary<string, RuleRoot> Variables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UserProfile"] = RuleRoot.UserProfile, ["AppData"] = RuleRoot.AppData, ["LocalAppData"] = RuleRoot.LocalAppData, ["LocalLow"] = RuleRoot.LocalLow,
    };

    /// <summary>Registry places that start programs or change how files open: never written from a rule.</summary>
    static readonly string[][] DeniedKeys =
    [
        ["Classes"], ["Policies"], ["Microsoft", "Windows", "CurrentVersion", "Run*"], ["Microsoft", "Windows", "CurrentVersion", "Policies"],
        ["Microsoft", "Windows", "CurrentVersion", "Explorer"], ["Microsoft", "Windows NT", "CurrentVersion", "Winlogon"],
        ["Microsoft", "Windows NT", "CurrentVersion", "Windows"], ["Microsoft", "Command Processor"], ["Wow6432Node"],
    ];

    static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = MaxDepth,
        Converters = { Core.Security.UntrustedJson.NoNullElements },          // Strict does not check list entries: "files": [null]
    };

    sealed class SkipDto
    {
        public required string Path { get; init; }
        public required string Reason { get; init; }
    }

    sealed class RuleDto
    {
        public required int Format { get; init; }
        public required string Id { get; init; }
        public required string Name { get; init; }
        public List<string> Processes { get; init; } = [];
        public bool RestoreAfterInstall { get; init; }
        public List<string> Files { get; init; } = [];
        public List<SkipDto> Skip { get; init; } = [];
        public List<string> Registry { get; init; } = [];
    }

    /// <summary>Reads a rule file from disk; files over <see cref="MaxBytes"/> are refused without reading them.</summary>
    public static AppRule Load(string path)
    {
        var name = Path.GetFileName(path);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > MaxBytes) throw new RuleFileException(name, $"the file is larger than {MaxBytes / 1024} KB; rule files are small.");
            var bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
            return Parse(bytes, name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleFileException(name, $"could not be read ({e.Message})."); }
    }

    public static AppRule Parse(string json, string source) => Parse(Encoding.UTF8.GetBytes(json), source);

    public static AppRule Parse(byte[] utf8, string source)
    {
        if (utf8.Length > MaxBytes) throw new RuleFileException(source, $"the file is larger than {MaxBytes / 1024} KB; rule files are small.");
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        var body = utf8.AsSpan().StartsWith(bom) ? utf8.AsMemory(3) : utf8.AsMemory();
        RuleDto dto;
        try
        {
            // A first pass with the plain reader: syntax, comments, trailing commas and depth, before any mapping.
            using (JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxDepth })) { }
            dto = JsonSerializer.Deserialize<RuleDto>(body.Span, Json) ?? throw new RuleFileException(source, "the file is empty.");
        }
        catch (JsonException e) { throw new RuleFileException(source, $"not a valid rule file: {e.Message}"); }

        if (dto.Format != CurrentFormat)
            throw new RuleFileException(source, $"format {dto.Format} is not supported (this PCPorter reads format {CurrentFormat}).");
        if (!IdPattern.IsMatch(dto.Id))
            throw new RuleFileException(source, $"the id \"{dto.Id}\" must be lowercase letters, digits and dashes (at most 63).");
        Text(source, "name", dto.Name);
        Count(source, "processes", dto.Processes.Count, MaxProcesses);
        Count(source, "files", dto.Files.Count, MaxPaths);
        Count(source, "skip", dto.Skip.Count, MaxPaths);
        Count(source, "registry", dto.Registry.Count, MaxRegistry);
        foreach (var p in dto.Processes)
            if (!ProcessPattern.IsMatch(p)) throw new RuleFileException(source, $"the process name \"{p}\" must be a program file name like app.exe, without a folder.");

        return new AppRule(dto.Id, dto.Name, dto.Processes, dto.RestoreAfterInstall,
            dto.Files.Select(f => ParsePath(source, f)).ToList(),
            dto.Skip.Select(s => new SkipRule(ParsePath(source, s.Path), Text(source, "reason", s.Reason))).ToList(),
            dto.Registry.Select(k => RegistryKey(source, k)).ToList(), source);
    }

    /// <summary>A rule path: a profile variable, then folder or file names (wildcards * and **) that stay inside it.</summary>
    internal static RulePath ParsePath(string source, string raw)
    {
        const string Start = "must start with %UserProfile%, %AppData%, %LocalAppData% or %LocalLow%";
        if (raw.Length > MaxPathLength) throw new RuleFileException(source, $"a path is longer than {MaxPathLength} characters.");
        int close = raw.Length > 1 && raw[0] == '%' ? raw.IndexOf('%', 1) : -1;
        if (close < 0) throw new RuleFileException(source, $"the path \"{raw}\" {Start}.");
        var variable = raw[1..close];
        if (!Variables.TryGetValue(variable, out var root))
            throw new RuleFileException(source, $"the path \"{raw}\" uses %{variable}%; a rule path {Start}.");
        var rest = raw[(close + 1)..];
        if (rest.Length > 0 && rest[0] != '\\') throw new RuleFileException(source, $"the path \"{raw}\" needs a \\ after %{variable}%.");
        foreach (var c in rest)
            if (c is '/' or ':' or '?' or '"' or '<' or '>' or '|' or '%' || char.IsControl(c))
                throw new RuleFileException(source, $"the path \"{raw}\" contains \"{c}\", which a rule path cannot use.");
        var segments = rest.Length == 0 ? [] : rest[1..].Split('\\');
        foreach (var s in segments)
        {
            if (s.Length == 0) throw new RuleFileException(source, $"the path \"{raw}\" has an empty folder name (\\\\).");
            if (s is "." or "..") throw new RuleFileException(source, $"the path \"{raw}\" uses \"{s}\"; rule paths cannot leave their folder.");
            if (s.Contains("**") && s != "**") throw new RuleFileException(source, $"the path \"{raw}\" uses ** inside a name; ** must be a whole folder name.");
        }
        return new RulePath(root, string.Join('\\', segments), raw);
    }

    /// <summary>Whether a rule may name this key (under HKCU\Software\&lt;Vendor&gt;, not where Windows starts programs or opens files from).</summary>
    public static bool IsAllowedRegistryKey(string key)
    {
        try { RegistryKey("restore", key); return true; }
        catch (RuleFileException) { return false; }
    }

    static string RegistryKey(string source, string key)
    {
        const string Prefix = @"HKCU\Software\";
        if (key.Length > MaxRegistryLength) throw new RuleFileException(source, $"a registry key is longer than {MaxRegistryLength} characters.");
        if (!key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || key.Length == Prefix.Length)
            throw new RuleFileException(source, $"the registry key \"{key}\" must be under HKCU\\Software\\<Vendor>.");
        var segments = key[Prefix.Length..].Split('\\');
        foreach (var s in segments)
        {
            if (s.Length == 0 || s.Any(char.IsControl) || s.Contains('/'))
                throw new RuleFileException(source, $"the registry key \"{key}\" has an empty or invalid name.");
            if (s is "." or "..") throw new RuleFileException(source, $"the registry key \"{key}\" uses \"{s}\".");
        }
        foreach (var denied in DeniedKeys)
        {
            bool hit = denied.Length <= segments.Length;
            for (int i = 0; hit && i < denied.Length; i++)
                hit = denied[i].EndsWith('*')
                    ? segments[i].StartsWith(denied[i][..^1], StringComparison.OrdinalIgnoreCase)
                    : segments[i].Equals(denied[i], StringComparison.OrdinalIgnoreCase);
            if (hit) throw new RuleFileException(source, $"the registry key \"{key}\" is not allowed in a rule: Windows starts programs or opens files from there.");
        }
        return key;
    }

    static string Text(string source, string field, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxText || value.Any(char.IsControl))
            throw new RuleFileException(source, $"the {field} must be 1 to {MaxText} characters of plain text.");
        return value;
    }

    static void Count(string source, string field, int count, int max)
    {
        if (count > max) throw new RuleFileException(source, $"\"{field}\" has {count} entries; at most {max} are allowed.");
    }
}

/// <summary>The rules in force: built-in ones first, then the owner's; a later rule never replaces an earlier one with the same id.</summary>
public sealed class RuleSet(IReadOnlyList<AppRule> rules, IReadOnlyList<string> problems)
{
    const int MaxFiles = 500;
    const string ResourcePrefix = "rules/apps/";

    public IReadOnlyList<AppRule> Rules { get; } = rules;

    /// <summary>Files that were not loaded and why ("name.json: reason"), for the preview and the log.</summary>
    public IReadOnlyList<string> Problems { get; } = problems;

    public static readonly RuleSet Empty = new([], []);

    /// <summary>What a move backup uses: the built-in app rules, then the bundled game save list (<see cref="GameRules"/>).</summary>
    public static RuleSet Default() => Combine(BuiltIn(), GameRules.Bundled());

    /// <summary>The rules shipped inside PCPorter (rules\apps\*.json, embedded so they cannot be swapped on disk).</summary>
    public static RuleSet BuiltIn()
    {
        var asm = typeof(RuleSet).Assembly;
        var loaded = new List<(string, Func<AppRule>)>();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            loaded.Add((name, () =>
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return RuleFile.Parse(ms.ToArray(), "built-in " + name);
            }));
        return Build(loaded);
    }

    /// <summary>The *.json files directly in <paramref name="folder"/> (links are not followed). A missing folder has no rules.</summary>
    public static RuleSet LoadFolder(string folder)
    {
        if (!Directory.Exists(folder)) return Empty;
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = 0 };
        var files = new DirectoryInfo(folder).EnumerateFiles("*.json", options).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(MaxFiles + 1).ToList();
        var loaded = new List<(string, Func<AppRule>)>();
        foreach (var f in files.Take(MaxFiles))
            loaded.Add((f.Name, () => f.Attributes.HasFlag(FileAttributes.ReparsePoint)
                ? throw new RuleFileException(f.Name, "is a link to another file; it was not read.")
                : RuleFile.Load(f.FullName)));
        var set = Build(loaded);
        return files.Count > MaxFiles ? new RuleSet(set.Rules, [.. set.Problems, $"{folder}: more than {MaxFiles} rule files; only the first {MaxFiles} were read."]) : set;
    }

    /// <summary>Joins rule sets in order; a rule whose id is already taken is reported, not used.</summary>
    public static RuleSet Combine(params RuleSet[] sets)
    {
        var rules = new List<AppRule>();
        var problems = new List<string>();
        var ids = new Dictionary<string, AppRule>(StringComparer.Ordinal);
        foreach (var set in sets)
        {
            problems.AddRange(set.Problems);
            foreach (var r in set.Rules)
            {
                if (ids.TryGetValue(r.Id, out var first)) problems.Add($"{r.Source}: the rule id \"{r.Id}\" is already used by {first.Source}; it was not loaded.");
                else { ids[r.Id] = r; rules.Add(r); }
            }
        }
        return new RuleSet(rules, problems);
    }

    static RuleSet Build(List<(string Name, Func<AppRule> Load)> files)
    {
        var rules = new List<AppRule>();
        var problems = new List<string>();
        foreach (var (name, load) in files)
        {
            try { rules.Add(load()); }
            catch (RuleFileException e) { problems.Add(e.Message); }
        }
        var combined = Combine(new RuleSet(rules, []));
        return new RuleSet(combined.Rules, [.. problems, .. combined.Problems]);
    }
}
