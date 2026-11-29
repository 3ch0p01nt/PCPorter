using System.Text;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Items;

/// <summary>Where a password export is imported: the browser (default) or a password manager (plan 7.6).</summary>
public static class PasswordTargets
{
    public const string Browser = "browser", Bitwarden = "bitwarden", OnePassword = "1password", KeePassXC = "keepassxc";
    public static readonly IReadOnlyList<string> All = [Browser, Bitwarden, OnePassword, KeePassXC];
}

/// <summary>A password step as the review keeps it: the export, and where the owner imports it (<see cref="PasswordTargets"/>; null: the browser).</summary>
/// <param name="StoredAt">A guided export moved into secretsrowsers\ on the old PC, relative to the backup folder; null for <paramref name="Entry"/>.</param>
/// <param name="Entry">A password export the file copy found (an old drive's Downloads): its row in the secrets item.</param>
public sealed record PasswordStep(string User, string Source, string? StoredAt, string? Into = null, string? Entry = null);

/// <summary>
/// The restore half of the browsers item (task 4.7, plan 7.6): guided steps. Bookmarks: the bookmarks file goes into
/// the paired profile (journalled: undo removes it) and the browser's own import page opens. Passwords: the export is
/// copied from the backup into a private temporary folder of this PC (<see cref="PasswordImports"/>, never the backup
/// drive), the browser's (or the password manager's) import page opens, PCPorter waits for the owner, and the
/// temporary file is wiped and deleted whatever happens. Pages open in the signed-in user's own desktop, unelevated
/// (caller operations): another account's steps wait for Finish my move. No browser store is ever read or written,
/// nothing is injected into a browser, and App-Bound Encryption is never bypassed: the owner imports with the
/// browser's own page.
/// </summary>
public sealed partial class BrowsersItem : IRestoreItem
{
    /// <summary>The owner at the screen (Done / Skip for each guided step); none: the steps are skipped.</summary>
    public IGuidedSteps Guide { get; init; } = NoGuidedSteps.Instance;
    /// <summary>The temporary password folder; null: password exports are left for the checklist.</summary>
    public PasswordImports? Imports { get; init; }

    public const string AppPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths";
    const long MaxCsvBytes = 16L << 20, MaxBookmarksBytes = 64L << 20;
    public const string BookmarksFolder = Settings.SettingsWrite.SettingsFiles + @"\Bookmarks";

    public RestorePhase Phase => RestorePhase.BestEffort;

    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var kind = action.Key.Split(':', 2)[0];
        if (kind == "extensions") return new ActionResult(true, null, null) { Notes = ["On the checklist: add the extensions again from the browser's store."] };
        var p = context.Backup.Payload(Id, PayloadKey) is { } json ? ItemJson.Read<BrowsersPayload>(json) : new BrowsersPayload([], [], []);
        return kind switch
        {
            "bookmarks" => Bookmarks(context, p, action, ct),
            "passwords" => Passwords(context, p, ItemJson.Read<PasswordStep>(action.Json), ct),
            _ => ActionResult.Failed("Not a browser step PCPorter knows."),
        };
    }

    /// <summary>Nothing of its own: the bookmarks file is undone by the journal, the password file never outlives its step.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    ActionResult Bookmarks(RestoreContext context, BrowsersPayload p, RestoreAction action, CancellationToken ct)
    {
        var b = p.Profiles.FirstOrDefault(x => action.Key == $"bookmarks:{x.User}:{x.Browser}:{x.Profile}");
        if (b?.BookmarksFile is not { } stored) return ActionResult.Failed("The backup does not hold these bookmarks any more.");
        if (Mine(context, b.User) is { } why) return ActionResult.Failed(why);
        var account = Migration.Restore.RestorePreviews.PairOf(context, null, b.User)!.Account!;
        byte[] html;
        try { html = Read(context, stored, MaxBookmarksBytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ActionResult.Failed($"The bookmarks file could not be read from the backup: {e.Message}"); }
        if (!Encoding.UTF8.GetString(html, 0, Math.Min(html.Length, 512)).Contains("NETSCAPE-Bookmark-file-1", StringComparison.OrdinalIgnoreCase))
            return ActionResult.Failed("The bookmarks file in the backup is not a bookmarks file; it was not restored.");
        var dest = TargetRules.CheckFile(account.ProfilePath.TrimEnd('\\') + "\\" + BookmarksFolder + "\\" + Path.GetFileName(stored));
        context.Target.WriteFile(dest, new MemoryStream(html, writable: false));
        var notes = new List<string> { $"The bookmarks file is {dest}." };
        var page = Open(context, ExeOf(context, b.Browser), b.ImportPage, notes);
        bool done = Guide.WaitUntilDone(new GuidedStep($"Import your {b.Browser} bookmarks",
            (page ? $"{b.Browser} shows its import page: " : $"Open {b.Browser}'s import page ({b.ImportPage}): ") + $"choose \"Bookmarks HTML file\" and pick {dest}.", dest), ct);
        notes.Add(done ? "You imported them." : $"Import them later from {dest} ({b.ImportPage}); the file stays there until you undo the move.");
        return new ActionResult(true, null, null) { Notes = notes };
    }

    ActionResult Passwords(RestoreContext context, BrowsersPayload p, PasswordStep step, CancellationToken ct)
    {
        var entry = step.Entry is { } rel ? PasswordEntries(context).FirstOrDefault(e => e.Entry.RelPath == rel) : default;
        var x = step.Entry is null ? p.PasswordExports.FirstOrDefault(e => e.StoredAt == step.StoredAt) : entry.Entry is null ? null : new PasswordExportFile(entry.User, step.Source, entry.Entry.RelPath);
        if (x is null) return ActionResult.Failed("The backup does not hold this password export any more.");
        if (Mine(context, x.User) is { } why) return ActionResult.Failed(why);
        if (Imports is not { } imports) return ActionResult.Failed("Import it by hand: copy the file from the backup's secrets folder, import it on the browser's page, then delete it.");
        if (OnBackupDrive(imports.Root, context.Backup.ScanRoot)) return ActionResult.Failed("The temporary folder is on the backup drive; the passwords are not put there.");
        var into = step.Into is { } i && PasswordTargets.All.Contains(i) ? i : PasswordTargets.Browser;
        byte[] csv;
        try { csv = entry.Entry is { } e ? ReadEntry(context, e, MaxCsvBytes) : Read(context, x.StoredAt, MaxCsvBytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ActionResult.Failed($"The password export could not be read from the backup: {e.Message}"); }
        if (SourceOf(FirstLine(csv)) is null) return ActionResult.Failed("The file in the backup is not a password export; it was not used.");

        var (browser, exe, page) = into == PasswordTargets.Browser ? PasswordPage(context, p, x) : (null, null, null);
        var notes = new List<string>();
        bool imported = imports.With(csv, Path.GetFileName(x.StoredAt), file =>
        {
            ct.ThrowIfCancellationRequested();
            string instructions;
            switch (into)
            {
                case PasswordTargets.Bitwarden:
                    context.Target.ActAsCaller(CallerOps.OpenWebPage("https://vault.bitwarden.com/#/tools/import"));
                    instructions = "In Bitwarden's web vault (Tools > Import data), choose the format \"" + (x.Source == "Firefox" ? "Firefox (csv)" : "Chrome (csv)") + $"\" and pick {file}.";
                    break;
                case PasswordTargets.OnePassword:
                    instructions = $"In 1Password, choose File > Import (or Import on 1Password.com), pick the browser it came from and choose {file}.";
                    break;
                case PasswordTargets.KeePassXC:
                    instructions = $"In KeePassXC, open your database, choose Database > Import > CSV File and pick {file}.";
                    break;
                default:
                    bool opened = exe is not null && page is not null && Open(context, exe, page, notes);
                    instructions = (opened ? $"{browser} shows its password page: " : $"Open {browser ?? "your browser"}'s passwords page ({page ?? "Settings > Passwords"}): ")
                        + $"choose Import and pick {file}.";
                    break;
            }
            return Guide.WaitUntilDone(new GuidedStep($"Import the passwords exported from {x.Source}", instructions + " PCPorter deletes the file as soon as you press Done.", file), ct);
        });
        notes.Add(imported ? "The passwords were imported; the temporary file is deleted." : "Not imported: the temporary file is deleted. Run this step again to import them.");
        return imported ? new ActionResult(true, null, null) { Notes = notes } : new ActionResult(false, string.Join(" ", notes), null);
    }

    /// <summary>Null when the step is for the signed-in user and PCPorter runs as them; else why it waits.</summary>
    static string? Mine(RestoreContext context, string user)
    {
        var (now, why) = Migration.Restore.RestorePreviews.SettingsFor(context, null, user);
        if (!now) return why;
        return context.Target.CallerIsUser ? null : $"Done when {user}'s account signs in and opens PCPorter (Finish my move): the browser opens for the signed-in user, and PCPorter runs as another account.";
    }

    /// <summary>The browser's own page in its own EXE (chrome:// pages open only there); false with a note when it could not be opened.</summary>
    static bool Open(RestoreContext context, string? exe, string page, List<string> notes)
    {
        if (exe is null) { notes.Add("The browser is not installed here yet."); return false; }
        CallerOperation op;
        try { op = CallerOps.OpenBrowser(exe, page); }
        catch (ArgumentException) { return false; }                                       // Firefox: a menu, not a page
        context.Target.ActAsCaller(op);
        return true;
    }

    /// <summary>The password page of the browser the export came from (Chrome or Edge: the user's Chromium browser that is here).</summary>
    static (string? Browser, string? Exe, string? Page) PasswordPage(RestoreContext context, BrowsersPayload p, PasswordExportFile x)
    {
        string[] browsers = x.Source == "Firefox" ? ["Firefox"]
            : [.. p.Profiles.Where(b => b.User == x.User).Select(b => b.Browser).Where(b => b is "Google Chrome" or "Microsoft Edge").Distinct(), "Microsoft Edge", "Google Chrome"];
        foreach (var b in browsers)
            if (ExeOf(context, b) is { } exe) return (b, exe, PasswordPageOf(b));
        return (browsers[0], null, PasswordPageOf(browsers[0]));
    }

    public static string PasswordPageOf(string browser) => browser switch
    {
        "Google Chrome" => "chrome://password-manager/settings",
        "Microsoft Edge" => "edge://wallet/passwords",
        "Firefox" => "about:logins",
        _ => browser + ": Settings > Passwords > Import",
    };

    /// <summary>The browser's EXE on the new PC, from App Paths (the user's, then the machine's); null when it is not installed.</summary>
    static string? ExeOf(RestoreContext context, string browser)
    {
        var name = browser switch
        {
            "Google Chrome" => "chrome.exe", "Microsoft Edge" => "msedge.exe", "Firefox" => "firefox.exe", "Brave" => "brave.exe", "Vivaldi" => "vivaldi.exe", "Opera" => "opera.exe",
            _ => null,
        };
        if (name is null) return null;
        foreach (var (root, key) in new[] { (RegistryRoot.User, AppPaths + "\\" + name), (RegistryRoot.Machine, "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\" + name) })
        {
            if (context.Target.GetValue(root, key, "") is not { } v || RegValueDecoder.AsString((v.Type, v.Data)) is not { Length: > 3 } path) continue;
            path = path.Trim().Trim('"');
            try
            {
                if (context.Target.FileExists(path)) return CallerOps.BrowserExe(path);
            }
            catch (Exception e) when (e is TargetRefusedException or ArgumentException) { }
        }
        return null;
    }

    /// <summary>The password exports the file copy put into the secrets item (an old drive's Downloads), with their old user.</summary>
    internal static IEnumerable<(BackupEntry Entry, string User)> PasswordEntries(RestoreContext context) =>
        context.Backup.Entries(MigrationIds.Secrets, EntryStatus.Copied)
            .Where(e => e.Kind == EntryKind.File && SecretPaths.Classify(Path.GetFileName(e.RelPath)) is { Kind: SecretKind.PasswordExport })
            .Select(e => (e, e.RelPath.Split('\\') is [var root, var user, _, ..] && root.Equals("users", StringComparison.OrdinalIgnoreCase) ? user : ""))
            .Where(x => x.Item2.Length > 0);

    static byte[] ReadEntry(RestoreContext context, BackupEntry entry, long max)
    {
        if (entry.Size > max) throw new IOException("it is larger than PCPorter reads");
        using var s = context.Backup.OpenEntry(entry);
        return Copy(s, max);
    }

    static byte[] Read(RestoreContext context, string? stored, long max)
    {
        using var s = context.Backup.OpenStored(stored ?? throw new IOException("no file is named"));
        return Copy(s, max);
    }

    static byte[] Copy(Stream s, long max)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = s.Read(buffer)) > 0)
        {
            if (ms.Length + n > max) throw new IOException("it is larger than PCPorter reads");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    static string FirstLine(byte[] csv)
    {
        var text = Encoding.UTF8.GetString(csv, 0, Math.Min(csv.Length, 4096)).TrimStart((char)0xFEFF);
        int end = text.IndexOfAny(['\r', '\n']);
        return end >= 0 ? text[..end] : text;
    }

    /// <summary>Inside the backup folder, or on the backup's drive when that is not the Windows drive (a USB drive).</summary>
    static bool OnBackupDrive(string path, string scanRoot)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.TrimEndingDirectorySeparator(scanRoot);
        if (root.Length == 0) return false;
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        var drive = Path.GetPathRoot(root);
        return !string.IsNullOrEmpty(drive) && string.Equals(Path.GetPathRoot(full), drive, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(drive, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);
    }
}
