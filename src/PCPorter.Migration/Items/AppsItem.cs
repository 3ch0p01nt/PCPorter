using System.Collections.Frozen;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Apps;
using PCPorter.Collectors.Security;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Target;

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
/// <param name="winget">The machine-wide installer for the restore (null: winget is not ready on this PC; installs fail with why).</param>
public sealed partial class AppsItem(Func<BackupContext, IReadOnlyList<InstalledApp>>? apps = null, WingetInstaller? winget = null) : IBackupItem, IRestoreItem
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

    /// <summary>The apps as the last <see cref="Inventory"/> planned them (for the move plan preview).</summary>
    public IReadOnlyList<AppEntry>? Planned => _planned;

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
        _planned = PlanFor(context);
        return _planned.Select(a => new PlanEntry(Id, Key(a), a.Name, Selected: a.Selected, Note: a.Reason)).ToList();
    }

    IReadOnlyList<AppEntry> PlanFor(BackupContext context) => Plan(_apps(context), Usage(context.OldPc), context.Time.GetUtcNow());

    /// <summary>Every user's UserAssist counters on the old PC (none when there is no old-PC view).</summary>
    static IReadOnlyList<UserAssistEntry> Usage(Collectors.Sources.ISystemSource? oldPc)
    {
        if (oldPc is null) return [];
        var all = new List<UserAssistEntry>();
        foreach (var u in oldPc.Users)
            all.AddRange(UserAssist.Read(oldPc.OpenHive(Collectors.Sources.Hive.NtUser, u), oldPc.OriginalSystemDrive, u.OriginalPath));
        return all;
    }

    // ---- restore preview (task 3.5) ----

    /// <summary>
    /// The review's apps: winget and Store apps ticked as the backup chose (name matches marked "probably" and apps not
    /// used in a year stay unticked), user-only apps locked when PCPorter runs as another account (they would land in
    /// the wrong profile), everything else a checklist line (vendor link, launcher, package manager) or skipped with why.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, AppsKey) is not { } json) return [];
        var list = new List<RestoreAction>();
        foreach (var a in ItemJson.Read<AppsPayload>(json).Apps)
        {
            var step = new RestoreAction(Id, Key(a), a.Name, ItemJson.Write(a), a.Selected) { Group = a.Plan.ToString().ToLowerInvariant(), GroupLabel = PlanLabel(a.Plan), Reason = a.Reason };
            list.Add(a.Plan switch
            {
                AppPlan.Winget when !a.UserOnly && context.Finishing => step with { Selected = false, Locked = true, Reason = Settings.SettingsItem.ForThePc },
                AppPlan.Winget or AppPlan.Store when (a.UserOnly || a.Plan == AppPlan.Store) && !context.Target.CallerIsUser =>
                    step with { Selected = false, Locked = true, Reason = "Installs for one user only: install it after signing in with your own account (Finish my move)." },
                AppPlan.Winget or AppPlan.Store when a.NotUsedInAYear == true => step with { Selected = false, Reason = a.Reason ?? "Not used on the old PC for over a year." },
                AppPlan.Winget or AppPlan.Store => step,
                AppPlan.Skip => step with { Selected = false, Locked = true },
                _ => step with { Selected = false, Locked = true, Reason = a.Reason ?? (a.Link is { } l ? $"On the checklist: {l}" : "On the checklist.") },
            });
        }
        return list;
    }

    // ---- restore (task 4.2b) ----

    public RestorePhase Phase => RestorePhase.Apps;

    public const string FinishMyMove = "Install it after signing in with your own account (Finish my move): PCPorter runs as another account, and it installs for one user only.";

    /// <summary>
    /// One app (plan 7.2, 8.1): a winget package for all users (<c>--scope machine</c>); when winget has no installer
    /// for all users, or for a Store app or a user-only package, an install for the signed-in user, which acts as the
    /// account running PCPorter: through <see cref="ITargetSystem.ActAsCaller"/>, so it is refused (Finish my move) when
    /// that is another account, and never lands in an administrator's profile. Everything else is a checklist line.
    /// Apps installed by the run are not uninstalled by undo (only on request).
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var a = ItemJson.Read<AppEntry>(action.Json);
        if (a.Plan is not (AppPlan.Winget or AppPlan.Store)) return Checklist(a);
        if (a.Winget is not { } w)
            return a.PackageFamilyName is { } pfn
                ? new ActionResult(true, null, null) { Notes = [$"On the checklist: install it from the Microsoft Store (ms-windows-store://pdp/?PFN={Uri.EscapeDataString(pfn)})."] }
                : Checklist(a);
        if (!WingetInstaller.IsPackageId(w.Id) || !WingetInstaller.Sources.Contains(w.Source.ToLowerInvariant()))
            return ActionResult.Failed($"\"{w.Id}\" from \"{w.Source}\" is not a winget package PCPorter installs.");
        var source = w.Source.ToLowerInvariant();
        if (a.UserOnly || source == "msstore" || a.Plan == AppPlan.Store) return ForUser(context, w.Id, source, null);

        if (winget is null) return ActionResult.Failed("winget is not ready on this PC: open the Microsoft Store, update App Installer, then Retry.");
        var r = winget.InstallForMachine(w.Id, source, ct);
        if (r.Ok) return Installed(r.Code.Outcome, r.Message);
        return r.Outcome switch
        {
            WingetOutcome.NoApplicableInstaller => ForUser(context, w.Id, source, "winget has no installer of it for all users"),
            WingetOutcome.NeedsUser => ActionResult.Failed(r.Message),
            _ => ActionResult.Failed($"{r.Message} ({r.Code.Hex})"),
        };
    }

    /// <summary>Only as the signed-in user (spike 0.6 scope rule): a caller operation, refused when PCPorter runs as another account.</summary>
    static ActionResult ForUser(RestoreContext context, string id, string source, string? why)
    {
        if (!context.Target.CallerIsUser) return ActionResult.Failed((why is null ? "" : why + ". ") + FinishMyMove);
        context.Target.ActAsCaller(CallerOps.InstallForUser(id, source));
        return new ActionResult(true, null, null) { Notes = [why is null ? "Installed for you (this app installs per user)." : $"Installed for you only: {why}."] };
    }

    static ActionResult Installed(WingetOutcome outcome, string message) => new(true, null, null)
    {
        Notes = outcome == WingetOutcome.Installed ? [] : [message],
    };

    static ActionResult Checklist(AppEntry a) =>
        new(true, null, null) { Notes = [a.Link is { } l ? $"On the checklist: {l}" : $"On the checklist: {a.Reason ?? "install it again by hand."}"] };

    /// <summary>Nothing: apps the run installed stay installed unless the owner asks to remove them.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    static string PlanLabel(AppPlan plan) => plan switch
    {
        AppPlan.Winget => "Installed fresh with winget",
        AppPlan.Store => "Installed from the Microsoft Store",
        AppPlan.Launcher => "Reinstalled from their launcher (checklist)",
        AppPlan.PackageManager => "Reinstalled with their package manager (checklist)",
        AppPlan.Vendor => "From the maker's website (checklist)",
        AppPlan.Checklist => "Checklist only",
        _ => "Not reinstalled",
    };

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var planned = _planned ?? PlanFor(context);
        var ticked = selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var list = planned.Select(a => a with { Selected = ticked.Contains(Key(a)) }).ToList();
        var notes = new List<string>();
        if (list.Count(a => a.Winget is { Reliable: false }) is > 0 and var probably)
            notes.Add($"{probably} app(s) were matched to winget by name only; they are marked \"probably\", unticked unless the owner ticked them, and left out of the import file.");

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
    /// <param name="usage">UserAssist counters: last run and run count per app; an app last run over 12 months before <paramref name="now"/> is unticked.</param>
    public static IReadOnlyList<AppEntry> Plan(IEnumerable<InstalledApp> apps, IReadOnlyList<UserAssistEntry>? usage = null, DateTimeOffset? now = null) =>
        apps.Select(a => WithUsage(PlanOne(a), a, usage ?? [], now ?? DateTimeOffset.UtcNow))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Version, StringComparer.Ordinal).ThenBy(a => a.Source, StringComparer.Ordinal).ToList();

    static AppEntry WithUsage(AppEntry entry, InstalledApp app, IReadOnlyList<UserAssistEntry> usage, DateTimeOffset now)
    {
        var folder = AppFolder(app);
        var pfn = app.PackageFamilyName;
        var hits = usage.Where(u =>
            (folder is not null && u.Path is { } p && p.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)) ||
            (pfn is not null && u.Name.StartsWith(pfn + "!", StringComparison.OrdinalIgnoreCase))).ToList();
        if (hits.Count == 0) return entry;
        var last = hits.Max(h => h.LastRun);
        bool stale = last is { } l && l < now.AddMonths(-12);
        return entry with
        {
            LastUsed = last,
            RunCount = (int)Math.Min(hits.Sum(h => (long)h.RunCount), int.MaxValue),
            NotUsedInAYear = last is null ? null : stale,
            Selected = entry.Selected && !stale,
            Reason = stale ? Join(entry.Reason, $"Not used on the old PC since {last:yyyy-MM-dd}{(entry.Selected ? ": unticked" : "")}.") : entry.Reason,
        };
    }

    static string Join(string? a, string b) => a is null ? b : a + " " + b;

    /// <summary>The app's own folder (where its programs are), or null when it is unknown or a shared folder.</summary>
    static string? AppFolder(InstalledApp app)
    {
        var folder = Clean(app.InstallLocation) ?? (ExeOf(app.UninstallString) is { } exe ? Path.GetDirectoryName(exe) : null);
        if (folder is null || folder.Split('\\').Length < 3) return null;          // C:\ or C:\Tools: too wide
        var rest = folder[3..];
        string[] shared = ["Program Files", "Program Files (x86)", @"Program Files\Common Files", @"Program Files (x86)\Common Files", "ProgramData"];
        if (shared.Any(s => rest.Equals(s, StringComparison.OrdinalIgnoreCase)) || rest.StartsWith(@"Windows", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(@"ProgramData\Package Cache", StringComparison.OrdinalIgnoreCase) || rest.EndsWith(@"\AppData\Local\Programs", StringComparison.OrdinalIgnoreCase))
            return null;
        return folder;
    }

    static string? Clean(string? path)
    {
        var p = path?.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        return p is { Length: > 3 } && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\' ? p : null;
    }

    /// <summary>The program at the start of a command line ("C:\x\uninst.exe" /S -> C:\x\uninst.exe).</summary>
    static string? ExeOf(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var c = commandLine.Trim();
        var exe = c.StartsWith('"') ? c[1..].Split('"')[0] : c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is var i and > 0 ? c[..(i + 4)] : c.Split(' ')[0];
        return Clean(exe);
    }

    static AppEntry PlanOne(InstalledApp app)
    {
        var winget = app.WingetId is { } id ? new WingetMatch(id, app.WingetSource ?? "winget", ReliableMethods.Contains(app.MatchMethod ?? ""), app.MatchMethod ?? "None") : null;
        bool userOnly = winget is not null && UserOnlyPackages.Contains(winget.Id);
        AppEntry E(AppPlan plan, string? reason, string? link = null) =>
            new(app.Name, app.Version, app.Publisher, app.Scope, app.Kind, plan, plan is AppPlan.Winget or AppPlan.Store && winget?.Reliable != false, reason,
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
            return E(plan, winget.Reliable ? null : "Matched by name: probably this winget package. Left unticked: tick it to install it.");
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
