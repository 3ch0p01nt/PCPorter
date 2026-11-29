using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Forensics.BrowserHistory;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;

namespace PCPorter.Migration.Items;

/// <param name="StoreLink">Where to add it again; null when it did not come from a store.</param>
/// <param name="Flag">Why it needs a look first (installed by hand or by a program, updates from elsewhere).</param>
public sealed record BrowserExtension(string Id, string Name, string? Version, string? StoreLink, bool FromStore, string? Flag);

/// <param name="BookmarksFile">The Netscape-format HTML file every browser imports, relative to the backup folder.</param>
/// <param name="ImportPage">Where the bookmarks file is imported on the new PC.</param>
public sealed record BrowserProfileExport(string User, string Browser, string Profile, string? BookmarksFile, int Bookmarks,
    IReadOnlyList<BrowserExtension> Extensions, string ImportPage);

/// <summary>A password export the owner made with the browser's own Export, moved into secrets\.</summary>
/// <param name="Source">Which program made it, from its header (Chrome or Edge, Firefox, Bitwarden...).</param>
public sealed record PasswordExportFile(string User, string Source, string StoredAt);

/// <summary>Item "browsers", key "browsers".</summary>
public sealed record BrowsersPayload(IReadOnlyList<BrowserProfileExport> Profiles, IReadOnlyList<PasswordExportFile> PasswordExports, IReadOnlyList<string> Notes);

/// <summary>
/// Browsers (plan 7.6): per Chrome, Edge and Firefox profile (and the other Chromium browsers found) a bookmarks file
/// in the Netscape format every browser imports, and the extensions with their store links (never copied; ones that
/// did not come from a store are flagged). Passwords are never read from the browser's stores: on the running old PC
/// the owner exports them with the browser's own Export, and <see cref="PickUpPasswordExports"/> moves that CSV from
/// Downloads into secrets\ and deletes the original (no Recycle Bin). From an old drive: a checklist entry instead.
/// </summary>
public sealed partial class BrowsersItem : IBackupItem, IRestorePreview
{
    public const string ItemId = "browsers", PayloadKey = "browsers", PasswordFolder = "browsers";
    const long MaxManifestBytes = 1 << 20;
    const int MaxExtensions = 500;

    [GeneratedRegex("^[a-p]{32}$", RegexOptions.CultureInvariant)] private static partial Regex ChromiumId();

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Apps;

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) =>
        Profiles(context, []).Select(p => new PlanEntry(Id, Key(p.Profile), $"{p.Profile.Browser} ({p.Profile.Name}) of {p.User}")).ToList();

    /// <summary>
    /// Guided steps (plan 7.6): each profile's bookmarks file on its browser's import page, password exports (imported,
    /// then deleted), extensions as a checklist line (never copied).
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        var p = context.Backup.Payload(Id, PayloadKey) is { } json ? ItemJson.Read<BrowsersPayload>(json) : new BrowsersPayload([], [], []);
        var list = new List<RestoreAction>();
        foreach (var b in p.Profiles)
        {
            if (b.BookmarksFile is not null)
                list.Add(Guided(context, b.User, new RestoreAction(Id, $"bookmarks:{b.User}:{b.Browser}:{b.Profile}", $"{b.Bookmarks} bookmark(s) into {b.Browser} ({b.User}, {b.Profile})", ItemJson.Write(b), true)
                {
                    Group = "bookmarks", GroupLabel = "Bookmarks (PCPorter opens the import page)", Reason = $"Import page: {b.ImportPage}",
                }));
            if (b.Extensions.Count > 0)
                list.Add(new RestoreAction(Id, $"extensions:{b.User}:{b.Browser}:{b.Profile}", $"{b.Extensions.Count} extension(s) of {b.Browser} ({b.User})", ItemJson.Write(b.Extensions), false)
                {
                    Group = "extensions", GroupLabel = "Extensions (checklist: add them again from the store)", Locked = true,
                    Reason = b.Extensions.Count(x => x.Flag is not null) is > 0 and var n ? $"{n} need a look first (not from a store)." : "Extensions are never copied.",
                });
        }
        foreach (var x in p.PasswordExports)
            list.Add(Guided(context, x.User, new RestoreAction(Id, "passwords:" + x.StoredAt, $"Passwords exported from {x.Source} ({x.User})",
                ItemJson.Write(new PasswordStep(x.User, x.Source, x.StoredAt)), true)
            {
                Group = "passwords", GroupLabel = "Passwords (imported on the browser's page, then the file is deleted)",
            }));
        // A password export the file copy found (an old drive's Downloads): imported the same way, never copied as a file.
        foreach (var (e, user) in PasswordEntries(context))
        {
            string? source = null;
            try { using var s = context.Backup.OpenEntry(e); using var reader = new StreamReader(s, Encoding.UTF8, true); source = SourceOf(reader.ReadLine()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (source is null) continue;
            list.Add(Guided(context, user, new RestoreAction(Id, "passwords:" + e.RelPath, $"Passwords exported from {source} ({user}, {Path.GetFileName(e.RelPath)})",
                ItemJson.Write(new PasswordStep(user, source, null, Entry: e.RelPath)), true)
            {
                Group = "passwords", GroupLabel = "Passwords (imported on the browser's page, then the file is deleted)",
            }));
        }
        return list;
    }

    /// <summary>A guided step runs for the signed-in user only, as them; else it waits for Finish my move.</summary>
    static RestoreAction Guided(RestoreContext context, string user, RestoreAction step) =>
        Mine(context, user) is { } why ? step with { Selected = false, Locked = true, Reason = why } : step;

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var notes = new List<string>();
        var wanted = selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var exports = new List<BrowserProfileExport>();
        foreach (var (user, profile) in Profiles(context, notes).Where(p => wanted.Contains(Key(p.Profile))))
        {
            ct.ThrowIfCancellationRequested();
            exports.Add(Export(context, user, profile, notes));
        }
        var picked = PasswordExportsIn(context.BackupFolder);
        if (exports.Count == 0 && picked.Count == 0) return new ItemResult(notes);
        store.SavePayload(Id, PayloadKey, ItemJson.Write(new BrowsersPayload(exports, picked, notes)));
        return new ItemResult(notes);
    }

    static string Key(BrowserProfile p) => p.User + "|" + p.Browser + "|" + p.Name;

    /// <summary>The browser profiles of every backed-up user (only folder listings and Local State's profile names are read).</summary>
    static List<(string User, BrowserProfile Profile)> Profiles(BackupContext context, List<string> notes)
    {
        var list = new List<(string, BrowserProfile)>();
        var oldPc = context.OldPc;
        foreach (var root in context.Source.Roots.Where(r => r.Kind == RootKind.Profile))
        {
            var user = oldPc?.Users.FirstOrDefault(u => string.Equals(u.OriginalPath, root.OriginalPath, StringComparison.OrdinalIgnoreCase))?.UserName
                ?? Path.GetFileName(root.ReadPath.TrimEnd('\\'));
            foreach (var p in BrowserProfileFinder.Find(user, root.ReadPath, notes).Where(p => p.Family != BrowserFamily.WebCache))
                list.Add((user, p));
        }
        return list;
    }

    static BrowserProfileExport Export(BackupContext context, string user, BrowserProfile profile, List<string> notes)
    {
        List<Bookmark> bookmarks;
        try
        {
            if (profile.Family == BrowserFamily.Chromium) bookmarks = ChromiumBookmarks.Read(profile);
            else
            {
                var work = Path.Combine(context.WorkFolder, "browsers-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(work);
                try { bookmarks = FirefoxHistoryReader.ReadBookmarksOnly(profile, work); }
                finally { try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            notes.Add($"The bookmarks of {profile.Browser} ({profile.Name}) of {user} could not be read: {e.Message}");
            bookmarks = [];
        }
        string? file = null;
        var (html, kept, skipped) = BookmarksHtml(bookmarks);
        if (skipped > 0) notes.Add($"{skipped} bookmark(s) of {profile.Browser} ({profile.Name}) of {user} are not web links (scripts, local pages); they were left out.");
        if (kept > 0)
        {
            file = Path.Combine(ItemId, NameMap.Safe(user).Name, NameMap.Safe($"bookmarks-{profile.Browser}-{profile.Name}.html".Replace(' ', '-')).Name);
            var target = Path.Combine(context.BackupFolder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target + Copier.PartialSuffix, html, new UTF8Encoding(false));
            File.Move(target + Copier.PartialSuffix, target, overwrite: true);
        }
        var extensions = profile.Family == BrowserFamily.Chromium ? ChromiumExtensions(profile, notes) : FirefoxExtensions(profile, notes);
        return new BrowserProfileExport(user, profile.Browser, profile.Name, file, kept, extensions, ImportPage(profile));
    }

    static string ImportPage(BrowserProfile p) => p.Browser switch
    {
        "Google Chrome" => "chrome://settings/importData",
        "Microsoft Edge" => "edge://settings/importData",
        "Firefox" => "Firefox: Bookmarks > Manage bookmarks > Import and Backup > Import Bookmarks from HTML",
        _ => p.Browser + ": Settings > Import bookmarks and settings > Bookmarks HTML file",
    };

    /// <summary>
    /// The Netscape bookmark file format (what every browser's "export bookmarks" writes and "import" reads): folders as
    /// H3 + DL in their order, links as A with ADD_DATE. Only http, https and ftp links are written.
    /// </summary>
    /// <returns>The HTML, how many links it holds and how many were left out.</returns>
    public static (string Html, int Kept, int Skipped) BookmarksHtml(IReadOnlyList<Bookmark> bookmarks)
    {
        var root = new Folder("");
        int kept = 0, skipped = 0;
        foreach (var b in bookmarks)
        {
            if (!Uri.TryCreate(b.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ftp")) { skipped++; continue; }
            var folder = root;
            foreach (var part in b.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries)) folder = folder.Child(part);
            folder.Items.Add(b);
            kept++;
        }
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE NETSCAPE-Bookmark-file-1>\n<!-- This is an automatically generated file.\n     It will be read and overwritten.\n     DO NOT EDIT! -->\n");
        sb.Append("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">\n<TITLE>Bookmarks</TITLE>\n<H1>Bookmarks</H1>\n");
        Write(sb, root, 0);
        return (sb.ToString(), kept, skipped);
    }

    sealed class Folder(string name)
    {
        public string Name { get; } = name;
        public List<object> Order { get; } = [];
        public List<Bookmark> Items { get; } = new();

        public Folder Child(string name)
        {
            var f = Order.OfType<Folder>().FirstOrDefault(x => x.Name == name);
            if (f is null) { f = new Folder(name); Order.Add(f); }
            return f;
        }
    }

    static void Write(StringBuilder sb, Folder folder, int depth)
    {
        var pad = new string(' ', 4 * depth);
        sb.Append(pad).Append("<DL><p>\n");
        foreach (var b in folder.Items)
        {
            sb.Append(pad).Append("    <DT><A HREF=\"").Append(WebUtility.HtmlEncode(b.Url)).Append('"');
            if (b.Added is { } added) sb.Append(" ADD_DATE=\"").Append(added.ToUnixTimeSeconds()).Append('"');
            sb.Append('>').Append(WebUtility.HtmlEncode(b.Title)).Append("</A>\n");
        }
        foreach (var child in folder.Order.OfType<Folder>())
        {
            bool toolbar = depth == 0 && child.Name is "Bookmarks bar" or "Bookmarks toolbar";
            sb.Append(pad).Append("    <DT><H3").Append(toolbar ? " PERSONAL_TOOLBAR_FOLDER=\"true\"" : "").Append('>').Append(WebUtility.HtmlEncode(child.Name)).Append("</H3>\n");
            Write(sb, child, depth + 1);
        }
        sb.Append(pad).Append("</DL><p>\n");
    }

    /// <summary>Chromium extensions: each Extensions\&lt;id&gt;\&lt;version&gt;\manifest.json (the newest version), with its store.</summary>
    static List<BrowserExtension> ChromiumExtensions(BrowserProfile profile, List<string> notes)
    {
        var list = new List<BrowserExtension>();
        foreach (var dir in SourceFiles.Folders(Path.Combine(profile.Folder, "Extensions")).Order(StringComparer.Ordinal).Take(MaxExtensions))
        {
            var id = Path.GetFileName(dir);
            if (!ChromiumId().IsMatch(id)) continue;
            var version = SourceFiles.Folders(dir).OrderByDescending(VersionOf).ThenByDescending(v => v, StringComparer.Ordinal)
                .FirstOrDefault(v => SourcePresence.IsFile(Path.Combine(v, "manifest.json")));
            if (version is null || Json(Path.Combine(version, "manifest.json"), notes) is not { } manifest) continue;
            using (manifest)
            {
                var m = manifest.RootElement;
                var name = Localized(version, Str(m, "name"), Str(m, "default_locale"), notes) ?? id;
                var update = Str(m, "update_url");
                var (link, fromStore, flag) = update switch
                {
                    null => ((string?)null, false, (string?)"Not from a store: it was installed by hand or by a program. Check it before adding it again."),
                    _ when update.StartsWith("https://clients2.google.com/service/update2/crx", StringComparison.OrdinalIgnoreCase) => ($"https://chromewebstore.google.com/detail/{id}", true, null),
                    _ when update.StartsWith("https://edge.microsoft.com/extensionwebstorebase/", StringComparison.OrdinalIgnoreCase) => ($"https://microsoftedge.microsoft.com/addons/detail/{id}", true, null),
                    _ => (null, false, $"Updates from {Host(update)}, not from a store. Check it before adding it again."),
                };
                list.Add(new BrowserExtension(id, name, Str(m, "version"), link, fromStore, flag));
            }
        }
        return list;
    }

    /// <summary>Firefox add-ons the owner installed (extensions.json, location app-profile).</summary>
    static List<BrowserExtension> FirefoxExtensions(BrowserProfile profile, List<string> notes)
    {
        var list = new List<BrowserExtension>();
        if (Json(Path.Combine(profile.Folder, "extensions.json"), notes) is not { } doc) return list;
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("addons", out var addons) || addons.ValueKind != JsonValueKind.Array) return list;
            foreach (var a in addons.EnumerateArray().Take(MaxExtensions))
            {
                if (a.ValueKind != JsonValueKind.Object || Str(a, "type") != "extension" || Str(a, "location") != "app-profile" || Str(a, "id") is not { } id) continue;
                var name = a.TryGetProperty("defaultLocale", out var loc) && loc.ValueKind == JsonValueKind.Object ? Str(loc, "name") : null;
                var source = Str(a, "sourceURI");
                bool amo = source is not null && Uri.TryCreate(source, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
                    && (u.Host.Equals("addons.mozilla.org", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("addons.cdn.mozilla.net", StringComparison.OrdinalIgnoreCase));
                list.Add(new BrowserExtension(id, name ?? id, Str(a, "version"), amo ? $"https://addons.mozilla.org/firefox/addon/{Uri.EscapeDataString(id)}/" : null, amo,
                    amo ? null : "Not from addons.mozilla.org: it was installed from a file or by a program. Check it before adding it again."));
            }
        }
        return list;
    }

    /// <summary>"__MSG_appName__" names resolved from _locales\&lt;default_locale&gt;\messages.json.</summary>
    static string? Localized(string folder, string? name, string? locale, List<string> notes)
    {
        if (name is null || !name.StartsWith("__MSG_", StringComparison.Ordinal) || !name.EndsWith("__", StringComparison.Ordinal) || locale is null) return name;
        var key = name[6..^2];
        if (Json(Path.Combine(folder, "_locales", locale, "messages.json"), notes) is not { } doc) return name;
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return name;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && Str(p.Value, "message") is { } message)
                    return message;
        }
        return name;
    }

    static JsonDocument? Json(string path, List<string> notes)
    {
        if (!SourcePresence.IsFile(path)) return null;
        try
        {
            var bytes = SourceFiles.ReadAllBytes(path, MaxManifestBytes).AsMemory();
            if (bytes.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            notes.Add($"{Path.GetFileName(path)} in {Path.GetDirectoryName(path)} could not be read: {e.Message}");
            return null;
        }
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    /// <summary>A version folder's number ("0.10_0" is 0.10, newer than "0.9_0").</summary>
    static Version VersionOf(string folder) => Version.TryParse(Path.GetFileName(folder).Split('_')[0], out var v) ? v : new Version(0, 0);

    static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "another address";

    /// <summary>The password exports already moved into secrets\browsers\&lt;user&gt;\ (by <see cref="PickUpPasswordExports"/>).</summary>
    static List<PasswordExportFile> PasswordExportsIn(string backupFolder)
    {
        var root = Path.Combine(backupFolder, MigrationIds.Secrets, PasswordFolder);
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, "*.csv", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase)
            .Select(f => new PasswordExportFile(Path.GetFileName(Path.GetDirectoryName(f)!), SourceOf(HeaderOf(f)) ?? "unknown",
                Path.GetRelativePath(backupFolder, f))).ToList();
    }

    /// <summary>
    /// The guided password export (plan 7.6, running old PC only): every CSV in <paramref name="downloadsFolder"/>
    /// written since <paramref name="since"/> whose name says it is a password export and whose header has the url,
    /// username and password columns is moved into secrets\browsers\&lt;user&gt;\ of the backup; the original is deleted
    /// for good (File.Delete never uses the Recycle Bin). Its content is never read beyond the header line.
    /// </summary>
    public static IReadOnlyList<PasswordExportFile> PickUpPasswordExports(string downloadsFolder, string backupFolder, string user, DateTimeOffset since, IList<string> notes)
    {
        var picked = new List<PasswordExportFile>();
        if (!Directory.Exists(downloadsFolder)) return picked;
        var target = Path.Combine(backupFolder, MigrationIds.Secrets, PasswordFolder, NameMap.Safe(user).Name);
        foreach (var file in Directory.EnumerateFiles(downloadsFolder, "*.csv").Order(StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc < since.UtcDateTime || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (SecretPaths.Classify(info.Name) is not { Kind: SecretKind.PasswordExport } || SourceOf(HeaderOf(file)) is not { } source) continue;
            Directory.CreateDirectory(target);
            var stored = Path.Combine(target, info.Name);
            for (int n = 2; File.Exists(stored); n++) stored = Path.Combine(target, $"{Path.GetFileNameWithoutExtension(info.Name)} ({n}){info.Extension}");
            try
            {
                File.Copy(file, stored + Copier.PartialSuffix, overwrite: true);
                if (new FileInfo(stored + Copier.PartialSuffix).Length != info.Length) throw new IOException("the copy is incomplete");
                File.Move(stored + Copier.PartialSuffix, stored);
                File.Delete(file);                                   // for good: no Recycle Bin
                picked.Add(new PasswordExportFile(user, source, Path.GetRelativePath(backupFolder, stored)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(stored + Copier.PartialSuffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                notes.Add($"The password export {info.Name} could not be moved into the secrets folder ({e.Message}); delete it from Downloads by hand.");
            }
        }
        return picked;
    }

    static string? HeaderOf(string file)
    {
        try
        {
            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[4096];
            int n = reader.ReadBlock(buffer, 0, buffer.Length);
            var text = new string(buffer, 0, n);
            int end = text.IndexOfAny(['\r', '\n']);
            return end >= 0 ? text[..end] : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Which program wrote a password CSV with this header; null when it is not a password export (url, user and password columns).</summary>
    public static string? SourceOf(string? header)
    {
        if (header is null) return null;
        var cols = header.Split(',').Select(c => c.Trim().Trim('"').ToLowerInvariant()).ToList();
        bool url = cols.Any(c => c.Contains("url") || c.Contains("uri")), userName = cols.Any(c => c.Contains("user")), password = cols.Any(c => c.Contains("password"));
        if (!(url && userName && password)) return null;
        if (cols.Contains("login_uri")) return "Bitwarden";
        if (cols.Contains("httprealm") || cols.Contains("formactionorigin")) return "Firefox";
        if (cols.Contains("name") && cols.Contains("url")) return "Chrome or Edge";
        return "a password manager";
    }
}
