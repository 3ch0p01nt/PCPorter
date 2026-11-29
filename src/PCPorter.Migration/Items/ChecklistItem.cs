using System.Text.RegularExpressions;
using PCPorter.Collectors.Sources;
using PCPorter.Core.Security;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Settings;

namespace PCPorter.Migration.Items;

/// <summary>One manual step for the owner (CHECKLIST.html, plan 10).</summary>
/// <param name="Id">Stable within a backup (section/what), for the tick boxes the page remembers.</param>
/// <param name="Link">An ms-settings: page or web page that does the step.</param>
public sealed record ChecklistEntry(string Id, string Section, string Title, string Detail, string? Link = null)
{
    /// <summary>Only on the checklist because the backup was made from a drive: from the running old PC it is (partly) automatic.</summary>
    public bool LiveOnly { get; init; }
}

/// <summary>Item "checklist", key "checklist".</summary>
/// <param name="FromRunningPc">Made from the running old PC (false: an old drive or a disk image).</param>
public sealed record ChecklistPayload(bool FromRunningPc, IReadOnlyList<ChecklistEntry> Entries);

/// <summary>What the checklist is built from: the other items' payloads and a few facts of the old PC.</summary>
public sealed record ChecklistInput(bool FromRunningPc)
{
    public AppsPayload? Apps { get; init; }
    public SecretsPayload? Secrets { get; init; }
    public BrowsersPayload? Browsers { get; init; }
    public NetworkPayload? Network { get; init; }
    public IReadOnlyList<CloudFolder> CloudFolders { get; init; } = [];
    public int EncryptedFiles { get; init; }
    /// <summary>Credential Manager entry names (running old PC only); null when they could not be listed.</summary>
    public IReadOnlyList<string>? Credentials { get; init; }
}

/// <summary>
/// The checklist data (plan 7.7, 10): accounts to sign in to, licences and seats to move, security items that cannot
/// move (passkeys, Windows Hello, BitLocker key, EFS, certificates, Credential Manager), printers, Wi-Fi passwords and
/// browser passwords, built from the other items' payloads, so it runs last. From an old drive the steps the running
/// old PC would have done automatically are marked <see cref="ChecklistEntry.LiveOnly"/>.
/// </summary>
public sealed partial class ChecklistItem(IProcessRunner? processes = null) : IBackupItem, IRestorePreview
{
    public const string ItemId = "checklist", PayloadKey = "checklist";

    static readonly string[] Sections = ["accounts", "browsers", "wifi", "security", "licences", "devices", "apps"];

    [GeneratedRegex(@"\b(Teams|Slack|Discord|WhatsApp|Signal|Telegram|Zoom|Skype)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChatApp();

    [GeneratedRegex(@"\b(Outlook|Thunderbird|Mailbird|eM Client)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MailApp();

    [GeneratedRegex(@"^(Microsoft (365|Office)|Office 16)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Office();

    /// <summary>Apps that count installs per PC: release the old PC's seat or deauthorise it.</summary>
    [GeneratedRegex(@"^(Adobe (Acrobat|Photoshop|Lightroom|Premiere|Illustrator|InDesign|Creative Cloud)|iTunes|Quicken|TurboTax|CorelDRAW|Affinity|Parallels|VMware Workstation|Nero|Camtasia|Snagit|DxO|Capture One|Ableton|FL Studio|Cubase|Avid|Native Instruments)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeatApp();

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Checklist;

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) => [new PlanEntry(Id, PayloadKey, "Checklist of manual steps")];

    /// <summary>Checklist lines are shown in the review but never ticked: they are done by hand (plan 7.7).</summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return [];
        return ItemJson.Read<ChecklistPayload>(json).Entries.Select(e => new RestoreAction(Id, e.Id, e.Title, ItemJson.Write(e), false)
        {
            Group = e.Section, GroupLabel = e.Section, Locked = true, Reason = e.Detail,
        }).ToList();
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        bool live = context.Source.Kind == SourceKind.Live && context.OldPc?.IsLive == true;
        T? Read<T>(string item, string key) where T : class => store.Payload(item, key) is { } json ? ItemJson.Read<T>(json) : null;
        var input = new ChecklistInput(live)
        {
            Apps = Read<AppsPayload>(AppsItem.Folder, AppsItem.AppsKey),
            Secrets = Read<SecretsPayload>(MigrationIds.Secrets, SecretsItem.PayloadKey),
            Browsers = Read<BrowsersPayload>(BrowsersItem.ItemId, BrowsersItem.PayloadKey),
            Network = Read<NetworkPayload>(SettingsItem.ItemId, NetworkGroup.GroupId),
            CloudFolders = context.OldPc is { } pc ? Preflight.CloudFoldersOf(pc) : [],
            EncryptedFiles = store.Entries().Count(e => e.Kind == EntryKind.File && e.Attrs.HasFlag(FileAttributes.Encrypted)),
            Credentials = live ? Credentials() : null,
        };
        store.SavePayload(Id, PayloadKey, ItemJson.Write(Build(input)));
        return ItemResult.Ok;
    }

    /// <summary>Credential Manager entry names (cmdkey /list: the "Target:" lines; never a password, cmdkey shows none).</summary>
    IReadOnlyList<string>? Credentials()
    {
        if (processes is null) return null;
        var r = processes.Run("cmdkey.exe", ["/list"], TimeSpan.FromSeconds(30));
        return r.TimedOut || r.ExitCode != 0 ? null : CredentialTargets(r.StdOut);
    }

    /// <summary>The "Target:" names of cmdkey /list output, passwords-like parts masked.</summary>
    public static IReadOnlyList<string> CredentialTargets(string cmdkeyOutput) =>
        cmdkeyOutput.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Target:", StringComparison.OrdinalIgnoreCase))
            .Select(l => Redactor.Redact(l["Target:".Length..].Trim())).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();

    public static ChecklistPayload Build(ChecklistInput input)
    {
        var list = new List<ChecklistEntry>();
        bool dead = !input.FromRunningPc;
        void Add(string section, string id, string title, string detail, string? link = null, bool liveOnly = false) =>
            list.Add(new ChecklistEntry(section + "/" + id, section, title, detail, link) { LiveOnly = liveOnly });

        var apps = input.Apps?.Apps ?? [];

        // Accounts
        var clouds = input.CloudFolders.GroupBy(c => c.Folder).ToList();
        Add("accounts", "microsoft-account", "Sign in with your Microsoft account",
            "Sign in on the new PC with the same Microsoft account, so OneDrive, the Store and your settings come back." +
            (clouds.Any(g => g.Key.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)) ? " Your OneDrive folders sync by themselves after you sign in to OneDrive." : ""),
            "ms-settings:yourinfo");
        foreach (var g in clouds.Where(g => !g.Key.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)))
            Add("accounts", "cloud-" + Slug(g.Key), $"Sign in to {g.Key}", $"Install {g.Key} and sign in: its folder ({g.First().Path}) syncs by itself, it was not copied.");
        if (apps.Where(a => MailApp().IsMatch(a.Name)).Select(a => a.Name).Distinct().ToList() is { Count: > 0 } mail)
            Add("accounts", "email", "Add your email accounts again", $"Sign in to your mail accounts in {string.Join(", ", mail)}; mail stored on the server comes back by itself.");
        if (apps.Where(a => ChatApp().IsMatch(a.Name)).Select(a => ChatApp().Match(a.Name).Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } chats)
            Add("accounts", "chat", "Sign in to your chat apps", $"Sign in to {string.Join(", ", chats)}. Chat history is not moved; most of these apps load it again after you sign in.");

        // Browsers
        foreach (var p in input.Browsers?.Profiles ?? [])
            Add("browsers", "sync-" + Slug(p.Browser + "-" + p.Profile), $"{p.Browser}: import your bookmarks and sign in to sync",
                $"Import {Path.GetFileName(p.BookmarksFile ?? "bookmarks")} ({p.ImportPage}), then sign in to {p.Browser} to sync. Set your search engine, home page and start pages again." +
                (p.Extensions.Count > 0 ? $" Add your {p.Extensions.Count} extension(s) again from the list (the ones not from a store are marked: check them first)." : ""));
        bool picked = input.Browsers?.PasswordExports.Count > 0;
        if (dead)
            Add("browsers", "passwords", "Browser passwords", "They cannot be read from an old drive. Turn on your browser's sync on the new PC, or export them from your password manager.", liveOnly: true);
        else if (!picked && input.Browsers?.Profiles.Count > 0)
            Add("browsers", "passwords", "Browser passwords", "Export them with the browser's own Export (chrome://password-manager/settings, edge://wallet/passwords, about:logins) so PCPorter can take them along, or use your browser's sync.");

        // Wi-Fi and certificates (the secrets item's own list)
        foreach (var step in input.Secrets?.Checklist ?? [])
        {
            var section = step.StartsWith("Wi-Fi", StringComparison.Ordinal) ? "wifi" : step.StartsWith("Certificate", StringComparison.Ordinal) ? "security" : "accounts";
            var title = step.Split(':', '(')[0].Trim();
            Add(section, Slug(title), title, step, liveOnly: dead && section is "wifi" or "security");
        }

        // Security
        Add("security", "passkeys", "Passkeys and Windows Hello cannot move",
            "Set up Windows Hello (face, fingerprint, PIN) on the new PC, and add a passkey for the new PC in the accounts that use passkeys, before you wipe the old PC.", "ms-settings:signinoptions");
        Add("security", "authenticator", "Authenticator apps", "Your authenticator app stays on your phone. If you used one on the old PC, move its accounts before you wipe it.");
        Add("security", "bitlocker", "Save your BitLocker recovery key", "If the old PC's drive is encrypted, keep its recovery key until you are sure everything moved.", "https://aka.ms/myrecoverykey");
        if (input.EncryptedFiles > 0)
            Add("security", "efs", "Encrypted (EFS) files",
                dead ? $"{input.EncryptedFiles} file(s) were encrypted with the old PC's key: they open only with its EFS certificate, which cannot be read from an old drive. Export it on the old PC (certmgr.msc > Personal) if it still starts."
                     : $"{input.EncryptedFiles} file(s) are encrypted (EFS): export your EFS certificate on the old PC (certmgr.msc > Personal > Certificates) and import it on the new one.",
                liveOnly: dead);
        if (input.Credentials is { Count: > 0 } creds)
            Add("security", "credentials", "Saved sign-ins to enter again", $"Credential Manager held these; sign in again where asked: {string.Join(", ", creds)}.", "control.exe /name Microsoft.CredentialManager");
        else if (dead)
            Add("security", "credentials", "Saved sign-ins", "Credential Manager entries cannot be read from an old drive; sign in again where apps or network drives ask.", liveOnly: true);

        // Licences
        Add("licences", "windows", "Windows activation", "The new PC comes with its own Windows licence; an OEM licence stays with the old PC.", "ms-settings:activation");
        if (apps.Any(a => Office().IsMatch(a.Name)))
            Add("licences", "office", "Office / Microsoft 365", "Install Office from your Microsoft account and sign in; sign the old PC out of Office to free its seat.", "https://account.microsoft.com/services");
        foreach (var a in apps.Where(a => a.Plan == AppPlan.Checklist && a.Kind != Collectors.Apps.AppKind.Portable))
            Add("licences", "seat-" + Slug(a.Name), $"{a.Name}: install it and release the old PC's seat", a.Reason ?? "Install it from the maker.", a.Link);
        foreach (var name in apps.Where(a => SeatApp().IsMatch(a.Name)).Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            Add("licences", "seat-" + Slug(name), $"{name}: deactivate it on the old PC", "It counts installs per PC: sign out or deactivate it on the old PC, then activate it on the new one.");

        // Devices
        foreach (var p in input.Network?.Printers.Where(p => !p.Network) ?? [])
            Add("devices", "printer-" + Slug(p.Name), $"Add the printer {p.Name} again", $"Install its driver{(p.Driver is null ? "" : $" ({p.Driver})")} and add it in Settings{(p.Port is null ? "" : $" (it was on {p.Port})")}.", "ms-settings:printers");

        // Apps
        Add("apps", "default-apps", "Choose your default apps", "Windows does not let programs set them: pick your browser, mail and photo apps in Settings.", "ms-settings:defaultapps");
        if (dead) Add("apps", "start-pins", "Pin your apps to Start", "From an old drive Start pins cannot be carried over: pin your apps again (the list of the old taskbar pins is in the backup).", liveOnly: true);
        foreach (var a in apps.Where(a => a.Plan is AppPlan.Vendor or AppPlan.PackageManager || a is { Plan: AppPlan.Checklist, Kind: Collectors.Apps.AppKind.Portable }))
            Add("apps", "app-" + Slug(a.Name), $"Install {a.Name}", a.Reason ?? "Download it again from the maker.", a.Link);

        return new ChecklistPayload(input.FromRunningPc,
            list.DistinctBy(e => e.Id).OrderBy(e => Array.IndexOf(Sections, e.Section)).ToList());
    }

    static string Slug(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-') is { Length: > 0 } slug ? slug[..Math.Min(slug.Length, 48)] : "x";
}
