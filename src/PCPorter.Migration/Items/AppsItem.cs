using System.Collections.Frozen;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Apps;
using PCPorter.Collectors.Security;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Items;

/// <summary>How an app comes back on the new PC (plan 7.2).</summary>
public enum AppPlan { Winget, Store, Launcher, PackageManager, Vendor, Checklist, Skip }

/// <param name="Reliable">From winget's own records or a product code (safe for the import file); false: matched by name ("probably").</param>
public sealed record WingetMatch(string Id, string Source, bool Reliable, string Method);

/// <summary>One app in apps.json.</summary>
/// <param name="Selected">Ticked in the review by default.</param>
/// <param name="UserOnly">Installs only for one user (Spotify, Discord...): never into an administrator's profile.</param>
public sealed record AppEntry(string Name, string? Version, string? Publisher, string Scope, AppKind Kind, AppPlan Plan, bool Selected,
    string? Reason, WingetMatch? Winget, string? PackageFamilyName, string? ChocoId, string? ScoopId, bool UserOnly, string? Link, string Source)
{
    /// <summary>Last run on the old PC (UserAssist), when Windows recorded it.</summary>
    public DateTimeOffset? LastUsed { get; init; }
    public int? RunCount { get; init; }
    /// <summary>Last run more than 12 months before the backup: unticked in the review (plan 7.2).</summary>
    public bool? NotUsedInAYear { get; init; }
}

/// <summary>apps.json (item "apps", key "apps", also written as apps\apps.json).</summary>
public sealed record AppsPayload(IReadOnlyList<AppEntry> Apps, IReadOnlyList<string> Notes);

/// <summary>A winget export file (schema 2.0), the format <c>winget import</c> reads.</summary>
public sealed record WingetImportFile(
    [property: JsonPropertyName("$schema")] string Schema,
    [property: JsonPropertyName("CreationDate")] string CreationDate,
    [property: JsonPropertyName("Sources")] IReadOnlyList<WingetImportSource> Sources);

public sealed record WingetImportSource(
    [property: JsonPropertyName("Packages")] IReadOnlyList<WingetImportPackage> Packages,
    [property: JsonPropertyName("SourceDetails")] WingetSourceDetails SourceDetails);

public sealed record WingetImportPackage([property: JsonPropertyName("PackageIdentifier")] string PackageIdentifier);

public sealed record WingetSourceDetails(
    [property: JsonPropertyName("Argument")] string Argument,
    [property: JsonPropertyName("Identifier")] string Identifier,
    [property: JsonPropertyName("Name")] string Name,
    [property: JsonPropertyName("Type")] string Type);

/// <summary>
/// The apps item (plan 7.2): every installed app with how it comes back. winget ids come from the inventory's catalog
/// match (<see cref="InstalledApp.WingetId"/>); only matches from winget's own records or a product code are reliable,
/// name matches are "probably". Runtimes, drivers, Windows parts and PC-maker tools are recognised and skipped;
/// antivirus is a checklist entry (never installed automatically); user-only packages are marked. Writes apps.json and
/// apps\winget-import.json (reliable matches only, winget's export format; <c>winget export</c> is never run).
/// </summary>
public sealed partial class AppsItem(Func<BackupContext, IReadOnlyList<InstalledApp>>? apps = null) : IBackupItem
{
    public const string Folder = "apps";
    public const string AppsKey = "apps", UserOnlyKey = "user-only", ImportFileName = "winget-import.json", AppsFileName = "apps.json";

    static readonly FrozenSet<string> ReliableMethods = FrozenSet.ToFrozenSet(["InstalledByWinget", "ProductCode"], StringComparer.Ordinal);

    /// <summary>winget packages that install for one user only (no machine-wide installer).</summary>
    public static readonly FrozenSet<string> UserOnlyPackages = FrozenSet.ToFrozenSet(
    [
        "Spotify.Spotify", "Discord.Discord", "Zoom.Zoom", "SlackTechnologies.Slack", "Telegram.TelegramDesktop", "Notion.Notion",
        "Figma.Figma", "GitHub.GitHubDesktop", "Obsidian.Obsidian", "WhatsApp.WhatsApp", "Microsoft.Teams", "Postman.Postman",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>The PC maker's own support tools: the new PC has its own.</summary>
    [GeneratedRegex(@"^(Dell (SupportAssist|Update|Command|Digital Delivery|Optimizer|Power Manager)|HP (Support Assistant|Support Solutions|Wolf|Sure|Hotkey|System Event|Documentation|JumpStart|Connection Optimizer)|Lenovo (Vantage|System Update|Hotkey|Service Bridge|Now)|MyASUS|ASUS (Live ?Update|System Control|GiftBox|Armoury Crate)|Armoury Crate|Acer (Care Center|Jumpstart|Quick Access|Configuration Manager)|MSI (Center|Dragon Center)|Intel\(R\) (Driver & Support Assistant|Computing Improvement|Rapid Storage|Optane)|Samsung (Settings|Update|Recovery))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OemTool();

    readonly Func<BackupContext, IReadOnlyList<InstalledApp>> _apps = apps ?? Collect;
    IReadOnlyList<AppEntry>? _planned;

    public string Id => Folder;
    public ItemCategory Category => ItemCategory.Apps;

    /// <summary>The old PC's apps from the inventory collector, winget catalog files only (winget is never started).</summary>
    static IReadOnlyList<InstalledApp> Collect(BackupContext context)
    {
        var warnings = new List<string>();
        var ctx = new CollectorContext(context.RequireOldPc(), new OfflineWmiClient(), new NoProcesses(), new NoSignatureChecker(),
            Path.Combine(context.BackupFolder, Folder), warnings);
        var output = new AppInventoryCollector(new AppInventoryOptions(WingetExport: false)).Run(ctx, CancellationToken.None);
        return output.Items.OfType<InstalledApp>().ToList();
    }

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        _planned = Plan(_apps(context));
        return _planned.Select(a => new PlanEntry(Id, Key(a), a.Name, Selected: a.Selected, Note: a.Reason)).ToList();
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var planned = _planned ?? Plan(_apps(context));
        var ticked = selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var list = planned.Select(a => a with { Selected = ticked.Contains(Key(a)) }).ToList();
        var notes = new List<string>();
        if (list.Count(a => a.Winget is { Reliable: false }) is > 0 and var probably)
            notes.Add($"{probably} app(s) were matched to winget by name only; they are marked \"probably\" and left out of the import file.");

        var payload = ItemJson.Write(new AppsPayload(list, notes));
        store.SavePayload(Id, AppsKey, payload);
        store.SavePayload(Id, UserOnlyKey, ItemJson.Write(list.Where(a => a.UserOnly).Select(a => a.Winget?.Id ?? a.Name).ToList()));
        var folder = Path.Combine(context.BackupFolder, Folder);
        Directory.CreateDirectory(folder);
        WriteAtomically(Path.Combine(folder, AppsFileName), payload);
        WriteAtomically(Path.Combine(folder, ImportFileName), ImportFile(list, context.Time.GetUtcNow()));
        return new ItemResult(notes);
    }

    /// <summary>How each app comes back, in a stable order (name, then version).</summary>
    public static IReadOnlyList<AppEntry> Plan(IEnumerable<InstalledApp> apps) =>
        apps.Select(PlanOne).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Version, StringComparer.Ordinal).ThenBy(a => a.Source, StringComparer.Ordinal).ToList();

    static AppEntry PlanOne(InstalledApp app)
    {
        var winget = app.WingetId is { } id ? new WingetMatch(id, app.WingetSource ?? "winget", ReliableMethods.Contains(app.MatchMethod ?? ""), app.MatchMethod ?? "None") : null;
        bool userOnly = winget is not null && UserOnlyPackages.Contains(winget.Id);
        AppEntry E(AppPlan plan, string? reason, string? link = null) =>
            new(app.Name, app.Version, app.Publisher, app.Scope, app.Kind, plan, plan is AppPlan.Winget or AppPlan.Store, reason,
                winget, app.PackageFamilyName, app.ChocoId, app.ScoopId, userOnly, link, app.SourceKey);

        if (app.Kind == AppKind.Runtime) return E(AppPlan.Skip, "A shared runtime: the apps that need it install it again.");
        if (app.Kind == AppKind.Driver) return E(AppPlan.Skip, "A driver: Windows Update and the new PC's maker install its own.");
        if (OemTool().IsMatch(app.Name)) return E(AppPlan.Skip, "The old PC maker's tool: the new PC comes with its own.");
        if (AvVendors.ByName(app.Name) is { } av && av.Id != AvVendors.DefenderId)
            return E(AppPlan.Checklist, "Antivirus is never installed automatically: install it from the vendor, then release the old PC's seat.", av.AccountUrl);
        if (app.Hidden || !app.ReinstallCandidate) return E(AppPlan.Skip, "Part of Windows or of another app.");
        if (app.Kind == AppKind.Game) return E(AppPlan.Launcher, "Install it again from its game launcher (Steam, Epic).");
        if (app.Kind == AppKind.Portable) return E(AppPlan.Checklist, "A portable app: its folder is in the backup; programs are not copied, so download it again.", WebLink(app));
        if (winget is not null)
        {
            var plan = winget.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? AppPlan.Store : AppPlan.Winget;
            return E(plan, winget.Reliable ? null : "Matched by name: probably this winget package.");
        }
        if (app.Kind == AppKind.Store && app.PackageFamilyName is not null) return E(AppPlan.Store, null);
        if (app.ChocoId is not null || app.ScoopId is not null) return E(AppPlan.PackageManager, "Installed with Chocolatey or Scoop: the same command is on the checklist.");
        return E(AppPlan.Vendor, "Not in winget: download it from the maker.", WebLink(app));
    }

    static string? WebLink(InstalledApp app) =>
        new[] { app.UrlInfoAbout, app.HelpLink }.FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out var x) && (x.Scheme == Uri.UriSchemeHttps || x.Scheme == Uri.UriSchemeHttp));

    /// <summary>winget-import.json: reliable winget and msstore matches only, grouped by source, sorted.</summary>
    public static string ImportFile(IEnumerable<AppEntry> apps, DateTimeOffset created)
    {
        var reliable = apps.Where(a => a.Winget is { Reliable: true } && a.Plan is AppPlan.Winget or AppPlan.Store).Select(a => a.Winget!).ToList();
        var sources = new List<WingetImportSource>();
        foreach (var (name, details) in new[]
        {
            ("winget", new WingetSourceDetails("https://cdn.winget.microsoft.com/cache", "Microsoft.Winget.Source_8wekyb3d8bbwe", "winget", "Microsoft.PreIndexed.Package")),
            ("msstore", new WingetSourceDetails("https://storeedgefd.dsx.mp.microsoft.com/v9.0", "StoreEdgeFD", "msstore", "Microsoft.Rest")),
        })
        {
            var ids = reliable.Where(w => w.Source.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(w => w.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count > 0) sources.Add(new WingetImportSource(ids.Select(i => new WingetImportPackage(i)).ToList(), details));
        }
        return System.Text.Json.JsonSerializer.Serialize(
            new WingetImportFile("https://aka.ms/winget-packages.schema.2.0.json", created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), sources),
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n");
    }

    static string Key(AppEntry a) => a.Source + "|" + a.Name + "|" + a.Version;

    static void WriteAtomically(string path, string text)
    {
        var partial = path + Copier.PartialSuffix;
        File.WriteAllText(partial, text);
        File.Move(partial, path, overwrite: true);
    }

    sealed class NoProcesses : Collectors.Sources.IProcessRunner
    {
        public Collectors.Sources.ProcessResult Run(string system32Exe, IReadOnlyList<string> args, TimeSpan timeout) =>
            throw new InvalidOperationException("The apps item starts no programs.");
    }
}
