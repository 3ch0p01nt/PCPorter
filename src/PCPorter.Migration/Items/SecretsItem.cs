using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Files;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Items;

/// <param name="HasKey">The password is in the exported profile (live old PC); false: re-enter it on the new PC.</param>
/// <param name="StoredAt">The profile XML in the backup (secrets\wifi\...), for <c>netsh wlan add profile</c>.</param>
public sealed record WifiProfile(string Name, string? Authentication, bool HasKey, string? StoredAt);

/// <summary>One certificate with a private key: exported (PFX and its password file in secrets\) or why it could not be.</summary>
public sealed record CertificateExport(string Subject, string Thumbprint, string? StoredAt, string? PasswordFile, string? NotExportable);

/// <summary>A secret file the file copy put into secrets\ (SSH and GPG keys, vaults, wallets, password exports).</summary>
public sealed record SecretFile(SecretKind Kind, string Path, string StoredAt);

/// <param name="Scope">The user it belongs to, or "all users".</param>
public sealed record VpnPhonebook(string Scope, string StoredAt);

/// <summary>Item "secrets", key "secrets": what is in secrets\ and what has to be done by hand (checklist).</summary>
/// <param name="Kept">False: "Back up secrets" was off; nothing was written to secrets\.</param>
public sealed record SecretsPayload(bool Kept, IReadOnlyList<WifiProfile> Wifi, IReadOnlyList<CertificateExport> Certificates,
    IReadOnlyList<SecretFile> Files, IReadOnlyList<VpnPhonebook> Vpn, IReadOnlyList<string> Checklist, IReadOnlyList<string> Notes);

/// <summary>A certificate the exporter handled (live old PC).</summary>
/// <param name="PfxPath">The PFX it wrote into the work folder; null when the key could not be exported.</param>
/// <param name="PasswordPath">A text file with the PFX's password, beside it.</param>
public sealed record CertificateResult(string Subject, string Thumbprint, string? PfxPath, string? PasswordPath, string? NotExportable);

/// <summary>Exports the certificates with private keys of the account PCPorter runs as (live only).</summary>
public interface ICertificateExporter
{
    IReadOnlyList<CertificateResult> Export(string workFolder);
}

/// <summary>The real exporter: CurrentUser\My, each exportable key into a PFX with a fresh password. Never run by the tests.</summary>
public sealed class CurrentUserCertificateExporter : ICertificateExporter
{
    public IReadOnlyList<CertificateResult> Export(string workFolder)
    {
        Directory.CreateDirectory(workFolder);
        var list = new List<CertificateResult>();
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        foreach (var cert in store.Certificates)
        {
            using (cert)
            {
                if (!cert.HasPrivateKey) continue;
                try
                {
                    var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
                    var pfx = Path.Combine(workFolder, cert.Thumbprint + ".pfx");
                    File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, password));
                    var passwordFile = Path.Combine(workFolder, cert.Thumbprint + ".password.txt");
                    File.WriteAllText(passwordFile, password);
                    list.Add(new CertificateResult(cert.Subject, cert.Thumbprint, pfx, passwordFile, null));
                }
                catch (CryptographicException)
                {
                    list.Add(new CertificateResult(cert.Subject, cert.Thumbprint, null, null, "Its private key is marked as not exportable."));
                }
            }
        }
        return list;
    }
}

/// <summary>
/// The secrets item (plan 7.8): Wi-Fi profiles (running old PC: <c>netsh wlan export profile key=clear</c> through the
/// process runner; old drive: the profiles without their keys, and "re-enter the password" on the checklist),
/// certificates with private keys (running old PC only, through <see cref="ICertificateExporter"/>; keys that cannot be
/// exported go to the checklist), the VPN phone books (rasphone.pbk) and the list of what the file copy routed to
/// secrets\ (SSH and GPG keys, vaults, wallets). Exports are written into the case's private work folder first, then
/// moved into secrets\; nothing is left in %TEMP%. With "Back up secrets" off (the excludes' "secrets" category) nothing
/// is written. Nothing secret goes into the payload: only names, kinds and where the files are.
/// </summary>
/// <param name="wifi">The new PC's Wi-Fi profiles (restore; null: the networks go on the checklist with their netsh line).</param>
public sealed class SecretsItem(IProcessRunner? processes = null, ICertificateExporter? certificates = null, IWifiProfiles? wifi = null) : IBackupItem, IRestoreItem
{
    public const string PayloadKey = "secrets";
    public const string WifiFolder = "wifi", CertificatesFolder = "certificates", VpnFolder = "vpn";
    const string WlanProfiles = @"%ProgramData%\Microsoft\Wlansvc\Profiles\Interfaces";
    const long MaxXmlBytes = 1 << 20;
    const int MaxProfiles = 500;

    public string Id => MigrationIds.Secrets;
    public ItemCategory Category => ItemCategory.Files;

    /// <summary>
    /// The warning before a backup onto a drive without permissions (exFAT, FAT32): anyone who has the drive can read
    /// secrets\. Null on NTFS (the secrets folder gets an owner-only ACL).
    /// </summary>
    public static string? DriveWarning(string? fileSystem) =>
        TargetDrive.FormatOf(fileSystem).PrivateAcl ? null
            : $"The backup drive is {fileSystem ?? "of an unknown format"}: it cannot keep the secrets folder private. Wi-Fi passwords, browser passwords and keys in it can be read by anyone who has the drive. Untick \"Back up secrets\" to leave them out, or keep the drive somewhere safe and delete the secrets folder after the move.";

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        bool on = context.Excludes.Keeps("secrets");
        var note = on ? null : "\"Back up secrets\" is off.";
        return
        [
            new PlanEntry(Id, WifiFolder, "Wi-Fi networks", Selected: on, Note: note ?? (context.Source.Kind == SourceKind.Live ? null : "From an old drive: without their passwords (re-enter them).")),
            new PlanEntry(Id, CertificatesFolder, "Certificates with private keys", Selected: on && context.Source.Kind == SourceKind.Live,
                Note: note ?? (context.Source.Kind == SourceKind.Live ? null : "Only from the running old PC.")),
            new PlanEntry(Id, VpnFolder, "VPN connections", Selected: on, Note: note),
        ];
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var notes = new List<string>();
        var checklist = new List<string>();
        var oldPc = context.RequireOldPc();
        bool kept = context.Excludes.Keeps("secrets");
        bool live = context.Source.Kind == SourceKind.Live && oldPc.IsLive;
        var wanted = kept ? selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal) : [];
        var users = SettingsItem.For(context, new SettingsTools()).Users;
        var secrets = Path.Combine(context.BackupFolder, MigrationIds.Secrets);
        var work = Path.Combine(context.WorkFolder, "secrets-" + Guid.NewGuid().ToString("N")[..8]);
        var wifi = new List<WifiProfile>();
        var certs = new List<CertificateExport>();
        var vpn = new List<VpnPhonebook>();
        try
        {
            if (wanted.Contains(WifiFolder)) wifi = live ? WifiLive(work, secrets, notes, checklist) : WifiOffline(oldPc, work, secrets, notes, checklist);
            else checklist.Add("Wi-Fi: connect to your networks on the new PC (they were not backed up).");
            if (wanted.Contains(CertificatesFolder) && live && certificates is not null) certs = Certificates(work, secrets, notes, checklist);
            else checklist.Add("Certificates with private keys (for example for e-mail signing or work sign-in): export them on the old PC (certmgr.msc) or get them again from whoever issued them.");
            if (wanted.Contains(VpnFolder))
            {
                foreach (var u in users)
                    if (u.OriginalPath is { } home)
                        Phonebook(oldPc.MapForUser(home + "\\" + NetworkGroup.UserPhonebook, u), u.UserName, work, secrets, vpn, notes);
                Phonebook(oldPc.MapPath(NetworkGroup.AllUsersPhonebook), "all users", work, secrets, vpn, notes);
                if (vpn.Count > 0) checklist.Add("VPN: enter the VPN passwords again on the new PC (Windows does not keep them in the connection list).");
            }
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notes.Add($"A temporary export could not be removed from the work folder: {e.Message}"); }
        }
        var files = store.Entries(MigrationIds.Secrets, EntryStatus.Copied).Where(e => e.Kind == EntryKind.File)
            .Select(e => SecretPaths.Classify(e.RelPath) is { } m ? new SecretFile(m.Kind, Original(context, e.RelPath), Path.Combine(e.ItemId, e.StoredRelPath)) : null)
            .OfType<SecretFile>().ToList();
        if (!kept) notes.Add("\"Back up secrets\" was off: Wi-Fi passwords, certificates, keys and password exports were not backed up.");
        store.SavePayload(Id, PayloadKey, ItemJson.Write(new SecretsPayload(kept, wifi, certs, files, vpn, checklist, notes)));
        return new ItemResult(notes);
    }

    // ---- restore preview (task 3.5) ----

    /// <summary>
    /// The review's secrets: secret files (keys, vaults) into the paired user's folders like other files, Wi-Fi networks
    /// (one whose password was not kept: "enter it again"), certificates with private keys, VPN phonebooks. One locked
    /// line when the owner switched "Back up secrets" off.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return [];
        var p = ItemJson.Read<SecretsPayload>(json);
        if (!p.Kept)
            return [new RestoreAction(Id, "off", "Secrets were not backed up", "{}", false) { Group = "off", GroupLabel = "Secrets", Locked = true, Reason = "\"Back up secrets\" was off." }];
        var list = new List<RestoreAction>();
        foreach (var e in context.Backup.Entries(Id, EntryStatus.Copied).Where(e => e.Kind == EntryKind.File))
            list.Add(IsPasswordExport(e.RelPath)
                ? new RestoreAction(Id, e.RelPath, e.RelPath, "{}", false) { Group = "files", GroupLabel = "Keys, vaults and password files", Locked = true, Reason = PasswordExportNote }
                : Migration.Restore.RestorePreviews.FileStep(context, Id, e, "files", "Keys, vaults and password files"));
        foreach (var w in p.Wifi)
            list.Add(new RestoreAction(Id, "wifi:" + w.Name, $"Wi-Fi \"{w.Name}\"", ItemJson.Write(w), w.StoredAt is not null && !context.Finishing)
            {
                Group = WifiFolder, GroupLabel = "Wi-Fi networks", Locked = w.StoredAt is null || context.Finishing,
                Reason = context.Finishing ? Settings.SettingsItem.ForThePc
                    : w.HasKey ? null : w.Authentication is "open" ? "An open network." : "Its password was not kept: enter it again when you connect.",
            });
        foreach (var c in p.Certificates)
            list.Add(new RestoreAction(Id, "certificate:" + c.Thumbprint, $"Certificate \"{c.Subject}\"", ItemJson.Write(c), c.StoredAt is not null)
            {
                Group = CertificatesFolder, GroupLabel = "Certificates with private keys", Locked = c.StoredAt is null, Reason = c.NotExportable,
            });
        foreach (var v in p.Vpn)
            list.Add(new RestoreAction(Id, "vpn:" + v.Scope, $"VPN connections ({v.Scope})", ItemJson.Write(v), !(context.Finishing && v.Scope == "all users"))
            {
                Group = VpnFolder, GroupLabel = "VPN connections", Locked = context.Finishing && v.Scope == "all users",
                Reason = context.Finishing && v.Scope == "all users" ? Settings.SettingsItem.ForThePc : "Their passwords are entered again on the new PC.",
            });
        return list;
    }

    /// <summary>A browser or password-manager export (plan 7.6): imported on the browser's page by the browsers item, never written as a file.</summary>
    public static bool IsPasswordExport(string relPath) => SecretPaths.Classify(Path.GetFileName(relPath)) is { Kind: SecretKind.PasswordExport };

    public const string PasswordExportNote = "A password export: imported on the browser's page (Browsers), then deleted; it is never copied as a file.";

    // ---- restore (task 4.5) ----

    /// <summary>With the files: secret files are written on the writer thread that may set their owner.</summary>
    public RestorePhase Phase => RestorePhase.Files;

    public const string AllUsersPhonebookPath = @"C:\ProgramData\Microsoft\Network\Connections\Pbk\rasphone.pbk";

    /// <summary>
    /// Secret files (SSH and GPG keys, vaults) like other files; Wi-Fi networks added machine-wide from their profile
    /// (which may hold the password: it goes from the backup to Windows in memory and is never logged, and a network
    /// this PC already knows is left as it is); VPN connections merged into the paired user's (or all users')
    /// phonebook, their passwords entered again. Everything this writes is marked secret in the undo store.
    /// Certificates are imported by hand (the PFX and its password file are in the secrets folder).
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        using var secret = context.Target is JournalledTarget j ? j.Secret() : null;
        if (action.Key == "off") return ActionResult.Failed("\"Back up secrets\" was off.");
        if (action.Key.StartsWith("certificate:", StringComparison.Ordinal))
            return ActionResult.Failed("Import it by hand: double-click its PFX in the backup's secrets\\certificates folder; the password is in the text file beside it.");
        if (!action.Key.StartsWith(WifiFolder + ":", StringComparison.Ordinal) && !action.Key.StartsWith(VpnFolder + ":", StringComparison.Ordinal))
            return IsPasswordExport(action.Key) ? ActionResult.Failed(PasswordExportNote) : RestoreFileWriter.Write(context, action, ct);
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return ActionResult.Failed("The backup does not hold its secrets any more.");
        var p = ItemJson.Read<SecretsPayload>(json);
        var name = action.Key[(action.Key.IndexOf(':') + 1)..];
        return action.Key.StartsWith(WifiFolder + ":", StringComparison.Ordinal)
            ? Wifi(context, p.Wifi.FirstOrDefault(w => w.Name == name))
            : Vpn(context, p.Vpn.FirstOrDefault(v => v.Scope == name));
    }

    /// <summary>Removes a Wi-Fi network the run added (its files and phonebooks are undone by the journal).</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct)
    {
        if (!undo.Key.StartsWith(WifiFolder + ":", StringComparison.Ordinal)) return;
        (wifi ?? throw new InvalidOperationException("The Wi-Fi network cannot be removed here.")).Delete(undo.Key[(WifiFolder.Length + 1)..]);
    }

    ActionResult Wifi(RestoreContext context, WifiProfile? w)
    {
        if (w is null) return ActionResult.Failed("The backup does not hold this network any more.");
        if (w.StoredAt is null) return ActionResult.Failed($"The settings of \"{w.Name}\" were not kept: connect to it again.");
        if (wifi is null) return ActionResult.Failed($"Wi-Fi networks cannot be added here: run netsh wlan add profile filename=\"<backup>\\{w.StoredAt}\" user=all as an administrator.");
        if (wifi.Exists(w.Name)) return new ActionResult(true, null, null) { Notes = [$"\"{w.Name}\" is already on this PC; it was left as it is."] };
        var bytes = ReadStored(context, w.StoredAt);
        if (bytes is null || Wlan(bytes) is not { } profile || profile.Name != w.Name) return ActionResult.Failed($"The saved profile of \"{w.Name}\" is not a Wi-Fi profile; it was not added.");
        wifi.Add(bytes);
        return new ActionResult(true, null, new UndoRecord(Id, WifiFolder + ":" + w.Name, "{}"))
        {
            Notes = profile.HasKey || profile.Authentication is "open" ? [] : [$"Enter the password of \"{w.Name}\" when you connect."],
        };
    }

    ActionResult Vpn(RestoreContext context, VpnPhonebook? v)
    {
        if (v is null) return ActionResult.Failed("The backup does not hold these VPN connections any more.");
        string dest;
        if (v.Scope == "all users") dest = AllUsersPhonebookPath;
        else if (context.Pairs.FirstOrDefault(p => p.Mode == PairMode.Pair) is { Account: { } account } pair && pair.Old.Name.Equals(v.Scope, StringComparison.OrdinalIgnoreCase))
            dest = TargetRules.CheckFile(account.ProfilePath.TrimEnd('\\') + "\\" + NetworkGroup.UserPhonebook);
        else return ActionResult.Failed($"The VPN connections of {v.Scope} are restored by Finish my move.");
        if (ReadStored(context, v.StoredAt) is not { } bytes) return ActionResult.Failed("The saved VPN connections could not be read.");
        var incoming = Sections(System.Text.Encoding.UTF8.GetString(bytes));
        string existing = "";
        if (context.Target.FileExists(dest))
            using (var s = context.Target.OpenRead(dest))
            using (var reader = new StreamReader(s, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                existing = reader.ReadToEnd();
        var have = Sections(existing).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var add = incoming.Where(x => !have.Contains(x.Name)).ToList();
        if (add.Count == 0) return new ActionResult(true, null, null) { Notes = ["These VPN connections are already on this PC."] };
        var text = existing.Length == 0 || existing.EndsWith('\n') ? existing : existing + "\r\n";
        text += string.Concat(add.Select(x => x.Text));
        context.Target.WriteFile(dest, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        return new ActionResult(true, null, null) { Notes = [$"{add.Count} VPN connection(s) added ({string.Join(", ", add.Select(x => x.Name))}); enter their passwords when you connect."] };
    }

    static byte[]? ReadStored(RestoreContext context, string storedAt)
    {
        try
        {
            using var s = context.Backup.OpenStored(storedAt);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = s.Read(buffer)) > 0)
            {
                if (ms.Length + n > MaxXmlBytes) return null;
                ms.Write(buffer, 0, n);
            }
            return ms.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A phonebook's connections: each [name] section with its lines.</summary>
    static List<(string Name, string Text)> Sections(string text)
    {
        var list = new List<(string Name, System.Text.StringBuilder Text)>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2) list.Add((line[1..^1], new System.Text.StringBuilder()));
            if (list.Count > 0) list[^1].Text.Append(line).Append("\r\n");
        }
        return list.Where(x => !x.Name.Any(char.IsControl)).Select(x => (x.Name, x.Text.ToString())).ToList();
    }

    static string Original(BackupContext context, string relPath) =>
        context.Source.Roots.OrderByDescending(r => r.RelPrefix.Length).Select(r => r.OriginalOf(relPath)).FirstOrDefault(p => p is not null) ?? relPath;

    /// <summary>Running old PC: netsh writes every profile with its key in clear text into the private work folder; each is moved into secrets\wifi\.</summary>
    List<WifiProfile> WifiLive(string work, string secrets, List<string> notes, List<string> checklist)
    {
        var list = new List<WifiProfile>();
        if (processes is null) { checklist.Add("Wi-Fi: connect to your networks on the new PC (their passwords could not be exported)."); return list; }
        var folder = Directory.CreateDirectory(Path.Combine(work, WifiFolder)).FullName;
        var result = processes.Run("netsh.exe", ["wlan", "export", "profile", "key=clear", $"folder={folder}"], TimeSpan.FromSeconds(60));
        if (result.TimedOut || result.ExitCode != 0)
        {
            notes.Add($"The Wi-Fi profiles could not be exported (netsh {(result.TimedOut ? "timed out" : "exit code " + result.ExitCode)}).");
            checklist.Add("Wi-Fi: connect to your networks on the new PC and enter their passwords.");
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*.xml").Order(StringComparer.OrdinalIgnoreCase).Take(MaxProfiles))
        {
            var bytes = File.ReadAllBytes(file);
            if (Wlan(bytes) is not { } p) continue;
            var stored = MoveIn(file, secrets, WifiFolder, p.Name + ".xml");
            list.Add(new WifiProfile(p.Name, p.Authentication, p.HasKey, stored));
        }
        return list;
    }

    /// <summary>Old drive: the profiles are there, their keys are protected for that Windows only, so they are kept without the key.</summary>
    static List<WifiProfile> WifiOffline(ISystemSource oldPc, string work, string secrets, List<string> notes, List<string> checklist)
    {
        var list = new List<WifiProfile>();
        if (oldPc.MapPath(WlanProfiles) is not { } root) return list;
        foreach (var file in SourceFiles.Folders(root).Order(StringComparer.OrdinalIgnoreCase).SelectMany(i => SourceFiles.Files(i, "*.xml").Order(StringComparer.OrdinalIgnoreCase)).Take(MaxProfiles))
        {
            byte[] bytes;
            try { bytes = SourceFiles.ReadAllBytes(file, MaxXmlBytes); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notes.Add($"A Wi-Fi profile could not be read: {e.Message}"); continue; }
            if (WithoutKey(bytes) is not { } clean || Wlan(clean) is not { } p) continue;
            Directory.CreateDirectory(work);
            var staged = Path.Combine(work, Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllBytes(staged, clean);
            list.Add(new WifiProfile(p.Name, p.Authentication, false, MoveIn(staged, secrets, WifiFolder, p.Name + ".xml")));
            if (p.Authentication is not ("open" or null)) checklist.Add($"Wi-Fi \"{p.Name}\": enter its password again on the new PC (it can only be read on the running old PC).");
        }
        return list;
    }

    List<CertificateExport> Certificates(string work, string secrets, List<string> notes, List<string> checklist)
    {
        var list = new List<CertificateExport>();
        foreach (var c in certificates!.Export(Path.Combine(work, CertificatesFolder)))
        {
            if (c.PfxPath is null || !File.Exists(c.PfxPath))
            {
                list.Add(new CertificateExport(c.Subject, c.Thumbprint, null, null, c.NotExportable ?? "It could not be exported."));
                checklist.Add($"Certificate \"{c.Subject}\": {c.NotExportable ?? "it could not be exported"} Get it again from whoever issued it.");
                continue;
            }
            var pfx = MoveIn(c.PfxPath, secrets, CertificatesFolder, Path.GetFileName(c.PfxPath));
            var password = c.PasswordPath is { } pw && File.Exists(pw) ? MoveIn(pw, secrets, CertificatesFolder, Path.GetFileName(pw)) : null;
            list.Add(new CertificateExport(c.Subject, c.Thumbprint, pfx, password, null));
        }
        if (list.Count(c => c.StoredAt is not null) is > 0 and var n)
            notes.Add($"{n} certificate(s) were exported with a password file beside each PFX in the secrets folder.");
        return list;
    }

    static void Phonebook(string? path, string scope, string work, string secrets, List<VpnPhonebook> into, List<string> notes)
    {
        if (path is null || !SourcePresence.IsFile(path)) return;
        try
        {
            Directory.CreateDirectory(work);
            var staged = Path.Combine(work, Guid.NewGuid().ToString("N") + ".pbk");
            File.WriteAllBytes(staged, SourceFiles.ReadAllBytes(path, MaxXmlBytes));
            into.Add(new VpnPhonebook(scope, MoveIn(staged, secrets, VpnFolder, Path.Combine(NameMap.Safe(scope).Name, "rasphone.pbk"))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notes.Add($"The VPN connections of {scope} could not be read: {e.Message}"); }
    }

    /// <summary>Moves a staged file into secrets\&lt;area&gt;\&lt;name&gt; (a free name) and returns its path relative to the backup.</summary>
    static string MoveIn(string staged, string secrets, string area, string name)
    {
        var dir = Path.Combine(secrets, area, Path.GetDirectoryName(name) ?? "");
        Directory.CreateDirectory(dir);
        var file = NameMap.Safe(Path.GetFileName(name)).Name;
        var target = Path.Combine(dir, file);
        for (int n = 2; File.Exists(target); n++) target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)} ({n}){Path.GetExtension(file)}");
        File.Move(staged, target);
        return Path.GetRelativePath(Path.GetDirectoryName(secrets)!, target);
    }

    static readonly XmlReaderSettings Safe = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXmlBytes };

    /// <summary>A WLAN profile's name, authentication and whether it holds a key; null when it is not a WLAN profile.</summary>
    static (string Name, string? Authentication, bool HasKey)? Wlan(byte[] xml)
    {
        try
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new MemoryStream(xml), Safe)) doc.Load(reader);
            if (doc.DocumentElement is not { LocalName: "WLANProfile" } root) return null;
            var name = Child(root, "name")?.InnerText.Trim();
            if (string.IsNullOrEmpty(name)) return null;
            var auth = Descendant(root, "authentication")?.InnerText.Trim().ToLowerInvariant();
            return (name, auth, Descendant(root, "keyMaterial") is { InnerText.Length: > 0 });
        }
        catch (XmlException) { return null; }
    }

    /// <summary>The profile with its sharedKey element removed (on an old drive the key is protected for that Windows only).</summary>
    static byte[]? WithoutKey(byte[] xml)
    {
        try
        {
            var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
            using (var reader = XmlReader.Create(new MemoryStream(xml), Safe)) doc.Load(reader);
            foreach (var key in doc.GetElementsByTagName("*").OfType<XmlElement>().Where(e => e.LocalName == "sharedKey").ToList())
                key.ParentNode!.RemoveChild(key);
            using var ms = new MemoryStream();
            doc.Save(ms);
            return ms.ToArray();
        }
        catch (XmlException) { return null; }
    }

    static XmlElement? Child(XmlElement e, string localName) => e.ChildNodes.OfType<XmlElement>().FirstOrDefault(c => c.LocalName == localName);

    static XmlElement? Descendant(XmlElement e, string localName) => e.GetElementsByTagName("*").OfType<XmlElement>().FirstOrDefault(c => c.LocalName == localName);
}
