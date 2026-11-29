using System.Collections.Frozen;
using PCPorter.Core.Case;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Files;

/// <summary>Where a file or folder goes: files\ (copy), secrets\ (secret) or nowhere (skip, with the rule and the reason).</summary>
public enum FileRoute { Copy, Secret, Skip }

public readonly record struct FileDecision(FileRoute Route, string? RuleId, string? Reason)
{
    public static readonly FileDecision Copy = new(FileRoute.Copy, null, null);
}

/// <summary>One kind of exclusion as the preview lists it ("Skipped: 14 GB of caches"). Hard rules cannot be unticked.</summary>
public sealed record ExcludeCategory(string Id, string Label, bool CanUntick);

/// <summary>
/// The smart excludes (design 2026-11-27 section 3.1, plan 2026-11-28 section 5.5) for paths relative to a user
/// profile or a data drive. Folders are decided too, so the enumerator never walks into a skipped or secret folder.
/// In order: cloud placeholders (never opened), Windows' key and password stores and the settings hives (hard rules),
/// cloud-synced folders, secrets (to secrets\), the app rules' skip lists, caches, build output next to its project
/// file, and AppData\Local / LocalLow, which are taken only where an app rule lists them. AppData\Roaming is copied.
/// </summary>
public sealed class ExcludeRules
{
    /// <summary>RECALL_ON_DATA_ACCESS, RECALL_ON_OPEN, OFFLINE: the content is in the cloud; reading it would download it.</summary>
    public const FileAttributes PlaceholderAttributes = PCPorter.Core.IO.FileIdentity.RecallAttributes;

    public static readonly IReadOnlyList<ExcludeCategory> Categories =
    [
        new("cloud-placeholders", "Cloud-only files (not downloaded)", false),
        new("windows-keys", "Windows' own key and password store", false),
        new("settings-hives", "Windows settings files", false),
        new("system-folders", "Windows and program folders", false),
        new("system-files", "Windows' page, sleep and swap files", false),
        new("cloud-folders", "Cloud-synced folders (they sync again after you sign in)", true),
        new("secrets", "Secrets (keys, password vaults, wallets, password exports)", true),
        new("caches", "Caches and temporary files", true),
        new("build-output", "Rebuildable developer folders", true),
        new("appdata-local", "App data kept on this PC only (AppData\\Local, LocalLow)", true),
    ];

    static readonly PathPattern[] WindowsKeys = Patterns(
        @"AppData\Roaming\Microsoft\Protect", @"AppData\Roaming\Microsoft\Credentials", @"AppData\Roaming\Microsoft\Crypto",
        @"AppData\Roaming\Microsoft\SystemCertificates", @"AppData\Roaming\Microsoft\Vault",
        @"AppData\Local\Microsoft\Credentials", @"AppData\Local\Microsoft\Vault", @"AppData\Local\Microsoft\Protect");

    static readonly PathPattern[] CacheFolders = Patterns(
        @"AppData\Local\Temp", @"AppData\Local\Microsoft\Windows\INetCache", @"AppData\Local\Microsoft\Windows\WebCache",
        @"AppData\Local\CrashDumps", @"AppData\Local\D3DSCache", @"AppData\Local\Package Cache",
        @"AppData\Local\Packages\*\LocalCache", @"AppData\Local\Packages\*\TempState", @"AppData\Local\Packages\*\AC\INetCache",
        @"AppData\Roaming\Microsoft\Windows\Recent\CustomDestinations");

    /// <summary>Folder names that are always caches inside AppData (Chromium/Electron apps).</summary>
    static readonly FrozenSet<string> CacheNames = FrozenSet.ToFrozenSet(
        ["Cache", "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache", "DawnCache", "DawnGraphiteCache", "Crashpad"], StringComparer.OrdinalIgnoreCase);

    static readonly PathPattern AppDataLocal = PathPattern.Parse(@"AppData\Local"), AppDataLocalLow = PathPattern.Parse(@"AppData\LocalLow");

    /// <summary>Rebuildable folder -> the project files that must sit beside it.</summary>
    static readonly FrozenDictionary<string, string[]> BuildOutput = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["node_modules"] = ["package.json"],
        [".gradle"] = ["build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts"],
        ["__pycache__"] = ["*.py"],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> DriveSystemFolders = FrozenSet.ToFrozenSet(
    [
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery",
        "PerfLogs", "$WinREAgent", "$SysReset", "$Windows.~BT", "$Windows.~WS", "$GetCurrent", "Config.Msi", "MSOCache", "OneDriveTemp",
    ], StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> SystemDriveOnlyFolders = FrozenSet.ToFrozenSet(["Users", "Windows.old", "Documents and Settings"], StringComparer.OrdinalIgnoreCase);

    static readonly FrozenSet<string> DriveSystemFiles = FrozenSet.ToFrozenSet(
        ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp"], StringComparer.OrdinalIgnoreCase);

    readonly IReadOnlySet<string> _unticked;
    readonly (PathPattern Pattern, string RuleId, string Reason)[] _appSkips;
    readonly PathPattern[] _localAllow;

    /// <param name="rules">The app rules in force (their skip lists and their AppData\Local/LocalLow files).</param>
    /// <param name="unticked">Category ids (and "app:&lt;id&gt;") the owner unticked; hard rules ignore this.</param>
    public ExcludeRules(RuleSet rules, IReadOnlySet<string>? unticked = null)
    {
        _unticked = unticked ?? new HashSet<string>();
        _appSkips = rules.Rules.SelectMany(r => r.Skip.Select(s => (s.Path.Pattern, "app:" + r.Id, s.Reason))).ToArray();
        _localAllow = rules.Rules.SelectMany(r => r.Files).Where(f => f.Root is RuleRoot.LocalAppData or RuleRoot.LocalLow).Select(f => f.Pattern).ToArray();
    }

    /// <param name="relPath">Relative to the profile folder, e.g. AppData\Roaming\Code\User\settings.json.</param>
    /// <param name="siblingNames">File names in the same folder (for build output: only next to its project file).</param>
    public FileDecision ForProfile(string relPath, FileAttributes attributes, bool isDirectory, IReadOnlyCollection<string>? siblingNames = null)
    {
        var segments = PathPattern.Split(relPath);
        if (segments.Length == 0) return FileDecision.Copy;
        if (Hard(relPath, segments, attributes, isDirectory) is { } hard) return hard;
        if ((isDirectory || segments.Length > 1) && CaseLocation.IsSyncedFolderName(segments[0]) && On("cloud-folders"))
            return Skip("cloud-folders", "A cloud-synced folder: its files come back when you sign in on the new PC.");
        if (Secret(relPath, isDirectory) is { } secret) return secret;
        foreach (var (pattern, ruleId, reason) in _appSkips)
            if (On(ruleId) && pattern.Matches(relPath)) return Skip(ruleId, reason);
        if (On("caches") && IsCache(relPath, segments, isDirectory))
            return Skip("caches", "Cache or temporary files; apps rebuild them.");
        if (BuildOutputReason(segments, isDirectory, siblingNames) is { } build) return build;
        if (On("appdata-local") && (AppDataLocal.Matches(relPath) || AppDataLocalLow.Matches(relPath)) && !Allowed(relPath, isDirectory))
            return Skip("appdata-local", "App data that stays on the old PC (caches and app state); apps with a PCPorter rule are taken.");
        return FileDecision.Copy;
    }

    /// <param name="relPath">Relative to the drive root, e.g. Photos\2024\a.jpg.</param>
    /// <param name="systemDrive">The old PC's Windows drive: its Users folder is backed up per profile, Windows.old not at all.</param>
    public FileDecision ForDataDrive(string relPath, FileAttributes attributes, bool isDirectory, IReadOnlyCollection<string>? siblingNames = null, bool systemDrive = false)
    {
        var segments = PathPattern.Split(relPath);
        if (segments.Length == 0) return FileDecision.Copy;
        if (Hard(relPath, segments, attributes, isDirectory) is { } hard) return hard;
        bool inTopFolder = isDirectory || segments.Length > 1;      // segments[0] is a folder of the drive's root
        if (inTopFolder && (DriveSystemFolders.Contains(segments[0]) || (systemDrive && SystemDriveOnlyFolders.Contains(segments[0]))))
            return Skip("system-folders", "Windows or program files: apps are installed fresh on the new PC.");
        if (!inTopFolder && DriveSystemFiles.Contains(segments[0]))
            return Skip("system-files", "Windows' page, sleep or swap file.");
        if (inTopFolder && CaseLocation.IsSyncedFolderName(segments[0]) && On("cloud-folders"))
            return Skip("cloud-folders", "A cloud-synced folder: its files come back when you sign in on the new PC.");
        if (Secret(relPath, isDirectory) is { } secret) return secret;
        if (BuildOutputReason(segments, isDirectory, siblingNames) is { } build) return build;
        return FileDecision.Copy;
    }

    /// <summary>Rules no rule file and no untick can change.</summary>
    static FileDecision? Hard(string relPath, string[] segments, FileAttributes attributes, bool isDirectory)
    {
        if ((attributes & PlaceholderAttributes) != 0)
            return Skip("cloud-placeholders", "A cloud-only file: it was not downloaded (it comes back from the cloud on the new PC).");
        foreach (var keys in WindowsKeys)
            if (keys.Matches(relPath)) return Skip("windows-keys", "Windows' own key and password store; it only works on the old PC.");
        if (!isDirectory && (segments[^1].StartsWith("ntuser.", StringComparison.OrdinalIgnoreCase) || segments[^1].StartsWith("UsrClass.dat", StringComparison.OrdinalIgnoreCase)))
            return Skip("settings-hives", "A Windows settings file; settings move through the settings steps instead.");
        return null;
    }

    FileDecision? Secret(string relPath, bool isDirectory)
    {
        if (SecretPaths.Classify(relPath, isDirectory) is not { } match) return null;
        return On("secrets") ? new FileDecision(FileRoute.Secret, "secrets", $"Secret: {match.Reason}.")
                             : Skip("secrets", $"Secret ({match.Reason}): not backed up because \"Back up secrets\" is off.");
    }

    FileDecision? BuildOutputReason(string[] segments, bool isDirectory, IReadOnlyCollection<string>? siblingNames)
    {
        if (!isDirectory || !On("build-output") || !BuildOutput.TryGetValue(segments[^1], out var projectFiles) || siblingNames is null) return null;
        bool beside = siblingNames.Any(n => projectFiles.Any(p => p.StartsWith('*')
            ? n.EndsWith(p[1..], StringComparison.OrdinalIgnoreCase)
            : n.Equals(p, StringComparison.OrdinalIgnoreCase)));
        return beside ? Skip("build-output", $"{segments[^1]} is rebuilt from the project file beside it.") : null;
    }

    static bool IsCache(string relPath, string[] segments, bool isDirectory)
    {
        foreach (var c in CacheFolders)
            if (c.Matches(relPath)) return true;
        // Generic cache names only inside AppData, and only as folders (or inside one).
        if (segments.Length < 3 || !segments[0].Equals("AppData", StringComparison.OrdinalIgnoreCase)) return false;
        int last = isDirectory ? segments.Length : segments.Length - 1;
        for (int i = 2; i < last; i++)
            if (CacheNames.Contains(segments[i])) return true;
        return false;
    }

    /// <summary>A file an app rule lists, or a folder that can hold one (AppData\Local itself is walked only if a rule lists something there).</summary>
    bool Allowed(string relPath, bool isDirectory)
    {
        foreach (var allow in _localAllow)
            if (isDirectory ? allow.CouldMatchInside(relPath) : allow.Matches(relPath)) return true;
        return false;
    }

    bool On(string id) => !_unticked.Contains(id);

    /// <summary>Whether a category is kept (not unticked by the owner); "secrets" is the "Back up secrets" option.</summary>
    public bool Keeps(string categoryId) => On(categoryId);

    static FileDecision Skip(string ruleId, string reason) => new(FileRoute.Skip, ruleId, reason);

    static PathPattern[] Patterns(params string[] paths) => paths.Select(PathPattern.Parse).ToArray();
}
