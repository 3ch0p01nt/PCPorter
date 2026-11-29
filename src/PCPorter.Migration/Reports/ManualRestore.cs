using System.Reflection;
using System.Text;
using System.Text.Json;
using PCPorter.Core.Security;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;

namespace PCPorter.Migration.Reports;

/// <summary>
/// The manual path (plan 9, task 5.4), written into the backup folder: HOW-TO-RESTORE.txt, which starts with Smart App
/// Control and then gives every important step without PCPorter (one elevated robocopy /B line per user folder, the
/// winget import line, one netsh line per Wi-Fi network, one elevated copy line per secret, the bookmarks files, the
/// settings to set by hand with their old values, the checklist), and restore-manual.ps1, which does the files, apps
/// and Wi-Fi steps with plain commands only, so it also runs in Constrained Language Mode. Plain ASCII-friendly text;
/// every value from the old PC is redacted; no secret is ever in it (only where the secret files are).
/// </summary>
public static class ManualRestore
{
    public const string HowToFileName = MoveFiles.HowTo, ScriptFileName = MoveFiles.Script;
    const string Placeholder = @"C:\Users\YOUR-NAME";

    /// <summary>restore-manual.ps1, as shipped (embedded, so it cannot be swapped next to the EXE).</summary>
    public static string Script()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("manual/restore-manual.ps1")
            ?? throw new InvalidOperationException("restore-manual.ps1 is missing from PCPorter.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <param name="backupFolder">The backup folder as the lines should name it (where it is now).</param>
    public static string HowTo(IBackupReader backup, string backupFolder)
    {
        var b = Path.TrimEndingDirectorySeparator(backupFolder);
        var t = new StringBuilder(16 * 1024);
        void L(string line = "") => t.Append(Redactor.Redact(line)).Append("\r\n");
        void Cmd(string line) => t.Append("    ").Append(Redactor.Redact(line)).Append("\r\n");

        var summary = BackupReport.Read<FilesPayload>(backup, MigrationIds.Files, FilesItem.PayloadKey);
        var secrets = BackupReport.Read<SecretsPayload>(backup, MigrationIds.Secrets, SecretsItem.PayloadKey);
        var browsers = BackupReport.Read<BrowsersPayload>(backup, BrowsersItem.ItemId, BrowsersItem.PayloadKey);
        bool secretsGone = backup.Meta(SecretsCleanup.DeletedMeta) is not null;

        L("HOW TO RESTORE THIS BACKUP");
        L("==========================");
        L($"Backup folder: {b}");
        L($"Made by PCPorter {backup.Meta("pcporter_version") ?? "?"}. If the backup drive has another letter on the new PC, change the letter in the lines below.");
        L();
        L("1. SMART APP CONTROL FIRST");
        L("--------------------------");
        L("PCPorter is not signed. A new Windows 11 PC may have Smart App Control on, which blocks unsigned programs with no");
        L("\"run anyway\". To see it: Start > Windows Security > App & browser control > Smart App Control settings.");
        L("  - Off, or Evaluation: PCPorter runs. Go to step 2.");
        L("  - On, and your Windows lets you switch it back on later (the switch is not greyed out after you turn it off):");
        L("    turn it off, do step 2, then turn it on again.");
        L("  - On, and it cannot be switched back on without resetting Windows: leave it on and use step 3 (by hand).");
        L();
        L("2. WITH PCPORTER");
        L("----------------");
        L("Copy PCPorter to the new PC, start it, pick Move to my new PC > Restore onto this PC, and pick this folder.");
        L("It shows everything first; nothing is changed before you click Restore.");
        L();
        L("3. BY HAND (when PCPorter cannot run)");
        L("-------------------------------------");
        L("Open a Command Prompt as administrator: right-click Start > Terminal (Admin), type cmd and press Enter. Then type");
        L($"the lines below. Replace {Placeholder} with your own folder on the new PC (C:\\Users\\<your name>).");
        L("Nothing here deletes anything. If Windows asked for another account's password to run as administrator,");
        L("%USERPROFILE% below is that account's folder: put your own folder there instead.");
        L();
        L("3.1 Files");
        L("The backup's permissions name the old PC's accounts; robocopy /B reads them as an administrator. Never use /MIR");
        L("(it deletes files that are not in the backup).");
        foreach (var r in summary?.Roots ?? [])
        {
            if (r.Files == 0) continue;
            var to = r.Kind switch
            {
                RootKind.Profile when r.Stored.EndsWith(@"\Public", StringComparison.OrdinalIgnoreCase) => @"C:\Users\Public",
                RootKind.Profile => Placeholder,
                _ => r.Path.Length <= 3 ? @"C:\From old PC\" + r.Path[..1] : r.Path,
            };
            L($"  {r.Path} ({r.Files} files):");
            Cmd($"robocopy \"{b}\\{r.Stored}\" \"{to}\" /E /B /COPY:DAT /DCOPY:T /XJ /R:1 /W:1");
        }
        if (summary is null || summary.Roots.All(r => r.Files == 0)) L("  (No files were backed up.)");
        var renamed = backup.Entries(MigrationIds.Files, EntryStatus.Copied).Count(e => e.StoredPath is not null);
        if (renamed > 0) L($"  {renamed} file(s) are stored under another name because the backup drive cannot hold their names; Backup.html lists them.");
        L();

        L("3.2 Apps");
        if (File.Exists(Path.Combine(backupFolder, AppsItem.Folder, AppsItem.ImportFileName)))
        {
            L("winget (Microsoft's own installer) installs them fresh from their makers:");
            Cmd($"winget import -i \"{b}\\{AppsItem.Folder}\\{AppsItem.ImportFileName}\" --ignore-versions --ignore-unavailable --accept-package-agreements --accept-source-agreements");
            L("Apps winget does not know are on the checklist with their makers' websites.");
        }
        else L("No winget import file was made; install your apps from their makers (see the checklist).");
        L();

        L("3.3 Wi-Fi");
        if (secrets is null || !secrets.Kept || secrets.Wifi.Count == 0) L("No Wi-Fi networks were backed up: connect to your networks again.");
        else if (secretsGone) L("The secrets folder was deleted after the restore: connect to your networks again.");
        else
            foreach (var w in secrets.Wifi)
            {
                if (w.StoredAt is null) { L($"  \"{w.Name}\": connect to it and enter its password."); continue; }
                Cmd($"netsh wlan add profile filename=\"{b}\\{w.StoredAt}\" user=all");
                if (!w.HasKey) L($"    (\"{w.Name}\" was saved without the password, so type it in when you connect.)");
            }
        L();

        L("3.4 Keys, password exports, certificates and other secrets");
        var secretFiles = new List<(string Stored, string What)>();
        if (secrets is { Kept: true } && !secretsGone)
        {
            secretFiles.AddRange(secrets.Files.Select(f => (f.StoredAt, f.Path)));
            secretFiles.AddRange(secrets.Certificates.Where(c => c.StoredAt is not null).Select(c => (c.StoredAt!, "Certificate " + c.Subject)));
            secretFiles.AddRange(secrets.Certificates.Where(c => c.PasswordFile is not null).Select(c => (c.PasswordFile!, "Password of the certificate " + c.Subject)));
            secretFiles.AddRange(secrets.Vpn.Select(v => (v.StoredAt, "VPN phone book (" + v.Scope + ")")));
            secretFiles.AddRange(browsers?.PasswordExports.Select(p => (p.StoredAt, "Browser passwords from " + p.Source)) ?? []);
        }
        if (secretsGone) L("The secrets folder was deleted from the backup drive after the restore.");
        else if (secretFiles.Count == 0) L("None in this backup.");
        else
        {
            L("The secrets folder is readable only by administrators. Copy each file to your desktop as administrator, use it,");
            L("then delete it from the desktop and empty the Recycle Bin:");
            foreach (var (stored, what) in secretFiles.DistinctBy(x => x.Stored, StringComparer.OrdinalIgnoreCase))
            {
                L($"  {what}:");
                Cmd($"copy \"{b}\\{stored}\" \"%USERPROFILE%\\Desktop\\\"");
            }
            L("Then: SSH keys go to %USERPROFILE%\\.ssh; a certificate (.pfx) is imported by double-clicking it (its password is in");
            L("the .password.txt beside it); browser passwords are imported in the browser's settings (Passwords > Import);");
            L("a VPN phone book (rasphone.pbk) goes to %APPDATA%\\Microsoft\\Network\\Connections\\Pbk. Password vaults open in");
            L("their own app.");
        }
        L();

        L("3.5 Bookmarks");
        var bookmarks = browsers?.Profiles.Where(p => p.BookmarksFile is not null).ToList() ?? [];
        if (bookmarks.Count == 0) L("No bookmarks files were made.");
        foreach (var p in bookmarks)
        {
            L($"  {p.Browser} ({p.Profile}), {p.Bookmarks} bookmark(s): import it in {p.ImportPage}");
            Cmd($"copy \"{b}\\{p.BookmarksFile}\" \"%USERPROFILE%\\Desktop\\\"");
        }
        L();

        L("3.6 Windows settings to set by hand");
        var groups = backup.PayloadKeys(SettingsItem.ItemId);
        if (groups.Count == 0) L("No Windows settings were backed up.");
        foreach (var g in WindowsSettings.Groups.Where(g => groups.Contains(g.Id)))
        {
            L($"  {g.Label}: {Where(g.Id)}");
            foreach (var fact in Facts(backup.Payload(SettingsItem.ItemId, g.Id)))
                L($"    - {fact}");
        }
        L();

        L("3.7 The checklist");
        L($"{MoveFiles.Checklist} in this folder lists what only you can do (sign-ins, licences, what cannot move). It works");
        L("without PCPorter and without the internet; tick the steps as you go.");
        L();

        L("3.8 The script");
        L($"{MoveFiles.Script} in this folder does 3.1 to 3.3 for you with plain commands (it also runs where Windows allows");
        L("scripts only in Constrained Language Mode). Run it in Terminal (as administrator for an NTFS backup drive):");
        var firstUser = summary?.Roots.FirstOrDefault(r => r.Kind == RootKind.Profile && r.Files > 0 && !r.Stored.EndsWith(@"\Public", StringComparison.OrdinalIgnoreCase));
        Cmd($"powershell -ExecutionPolicy Bypass -File \"{b}\\{MoveFiles.Script}\" -User {(firstUser is null ? "OLD-NAME" : Path.GetFileName(firstUser.Stored))} -To \"{Placeholder}\"");
        Cmd($"powershell -ExecutionPolicy Bypass -File \"{b}\\{MoveFiles.Script}\" -Apps -Wifi");
        L("Add -ShowOnly to see the commands first.");
        L();

        L("4. AFTERWARDS");
        L("-------------");
        L("Delete the secrets folder from the backup drive once everything works: it holds Wi-Fi passwords and keys that");
        L($"anyone with the drive could read ({b}\\{MigrationIds.Secrets}). Keep the rest of the backup for a few weeks.");
        L($"{MoveFiles.Backup} in this folder says what was backed up, what was skipped and why.");
        return t.ToString();
    }

    /// <summary>Where a settings group is set by hand (Windows' own pages).</summary>
    static string Where(string group) => group switch
    {
        "appearance" => "Settings > Personalization (ms-settings:personalization)",
        "explorer" => "File Explorer > ... > Options; pin your folders to Quick Access again",
        "input" => "Settings > Bluetooth & devices > Mouse (ms-settings:mousetouchpad)",
        "region" => "Settings > Time & language > Language & region (ms-settings:regionlanguage)",
        "accessibility" => "Settings > Accessibility (ms-settings:easeofaccess)",
        "environment" => "Start > \"Edit environment variables for your account\"",
        "fonts" => "Settings > Personalization > Fonts (ms-settings:fonts)",
        "power" => "Settings > System > Power (ms-settings:powersleep)",
        "sound" => "Control Panel > Sound > Sounds",
        "startup" => "Settings > Apps > Startup (ms-settings:startupapps), after the apps are installed",
        "network" => "Settings > Bluetooth & devices > Printers (ms-settings:printers); map network drives in File Explorer",
        "pins" => "pin your apps to Start and the taskbar again",
        "default-apps" => "Settings > Apps > Default apps (ms-settings:defaultapps)",
        _ => "Settings",
    };

    /// <summary>The plain-words old values a group kept ("facts": theme name, pointer scheme, ...), per user and for the PC.</summary>
    static IEnumerable<string> Facts(string? json)
    {
        if (json is null) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            var list = new List<string>();
            void Add(JsonElement facts, string? who)
            {
                if (facts.ValueKind != JsonValueKind.Object) return;
                foreach (var p in facts.EnumerateObject())
                    if (p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        list.Add($"{Words(p.Name)}: {p.Value}{(who is null ? "" : $" ({who})")}");
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("facts", out var top)) Add(top, null);
                if (doc.RootElement.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array)
                    foreach (var u in users.EnumerateArray())
                        if (u.ValueKind == JsonValueKind.Object && u.TryGetProperty("facts", out var f))
                            Add(f, u.TryGetProperty("user", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null);
            }
            foreach (var l in list.Take(40)) yield return l;
        }
    }

    /// <summary>"pointerScheme" -> "pointer scheme".</summary>
    static string Words(string camel)
    {
        var sb = new StringBuilder();
        foreach (var c in camel)
        {
            if (char.IsUpper(c) && sb.Length > 0) sb.Append(' ');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
