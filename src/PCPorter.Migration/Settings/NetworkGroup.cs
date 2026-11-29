using System.Net;
using System.Text;
using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Items;

namespace PCPorter.Migration.Settings;

/// <param name="UserName">The account the drive was mapped with (never a password: Windows keeps those elsewhere).</param>
public sealed record MappedDrive(string User, string Letter, string RemotePath, string? UserName);

/// <param name="User">For a network printer: the user who added it; null for a printer of the PC.</param>
/// <param name="Network">A shared printer (\\server\name), added again on the new PC; else a local printer (checklist).</param>
public sealed record PrinterEntry(string Name, string? User, bool Network, string? Port, string? Driver);

/// <param name="Scope">The user it belongs to, or "all users".</param>
/// <param name="Server">The address it connects to (PhoneNumber in rasphone.pbk).</param>
public sealed record VpnEntry(string Name, string Scope, string? Server, string? Strategy);

/// <param name="Flagged">Points a well-known site elsewhere (malware does this): listed, never carried over.</param>
public sealed record HostsEntry(string Address, IReadOnlyList<string> Names, bool Flagged, string? Reason);

/// <summary>Item "settings", key "network": mapped drives, printers, VPN connections and the hosts file (plan 7.4, restore 4.5).</summary>
public sealed record NetworkPayload(IReadOnlyList<MappedDrive> Drives, IReadOnlyList<PrinterEntry> Printers, IReadOnlyList<VpnEntry> Vpn,
    IReadOnlyList<HostsEntry> Hosts, IReadOnlyList<string> Notes);

/// <summary>
/// Network settings: mapped drives (no stored passwords), network and local printers, VPN connections from
/// rasphone.pbk (names and servers; the files themselves go to secrets\) and the hosts file, where entries that point
/// a well-known site elsewhere are flagged and not carried over.
/// </summary>
public sealed class NetworkGroup : ISettingsGroup
{
    public const string GroupId = "network";
    public const string UserPhonebook = @"AppData\Roaming\Microsoft\Network\Connections\Pbk\rasphone.pbk";
    public const string AllUsersPhonebook = @"%ProgramData%\Microsoft\Network\Connections\Pbk\rasphone.pbk";
    const long MaxFileBytes = 1 << 20;
    const int MaxEntries = 5000;

    /// <summary>Printers every Windows has: not added again.</summary>
    static readonly string[] BuiltInPrinters = ["Microsoft Print to PDF", "Microsoft XPS Document Writer", "Fax", "OneNote"];

    /// <summary>Sites malware redirects in the hosts file (updates, security vendors, search, banks' usual front doors).</summary>
    static readonly string[] WellKnown =
    [
        "microsoft.com", "windowsupdate.com", "windows.com", "live.com", "office.com", "microsoftonline.com", "bing.com", "msn.com",
        "google.com", "googleapis.com", "gstatic.com", "youtube.com", "gmail.com", "facebook.com", "instagram.com", "apple.com", "icloud.com",
        "amazon.com", "paypal.com", "github.com", "mozilla.org", "mozilla.net", "norton.com", "symantec.com", "mcafee.com", "avast.com",
        "avg.com", "kaspersky.com", "eset.com", "bitdefender.com", "malwarebytes.com", "sophos.com", "trendmicro.com", "virustotal.com",
    ];

    public string Id => GroupId;
    public string Label => "Network drives, printers, VPN and hosts";

    public string Read(SettingsContext context, IList<string> notes, CancellationToken ct) => ItemJson.Write(ReadPayload(context, notes, ct));

    public NetworkPayload ReadPayload(SettingsContext context, IList<string> notes, CancellationToken ct)
    {
        var own = new List<string>();
        var drives = new List<MappedDrive>();
        var printers = new List<PrinterEntry>();
        var vpn = new List<VpnEntry>();
        foreach (var user in context.Users)
        {
            ct.ThrowIfCancellationRequested();
            var hive = context.UserHive(user);
            foreach (var d in Sorted(hive?.Open("Network")))
                if (d.GetString("RemotePath") is { Length: > 0 } remote)
                    drives.Add(new MappedDrive(user.UserName, d.Name.ToUpperInvariant(), remote, d.GetString("UserName") is { Length: > 0 } u ? u : null));
            foreach (var p in Sorted(hive?.Open(@"Printers\Connections")))
                if (p.Name.Split(',', StringSplitOptions.RemoveEmptyEntries) is [var server, var name])
                    printers.Add(new PrinterEntry($@"\\{server}\{name}", user.UserName, true, null, null));
            if (user.OriginalPath is { } home)
                Phonebook(vpn, context.OldPc.MapForUser(home + "\\" + UserPhonebook, user), user.UserName, own);
        }
        Phonebook(vpn, context.OldPc.MapPath(AllUsersPhonebook), "all users", own);
        foreach (var p in Sorted(context.ControlSet()?.Open(@"Control\Print\Printers")))
        {
            if (BuiltInPrinters.Any(b => p.Name.StartsWith(b, StringComparison.OrdinalIgnoreCase))) continue;
            printers.Add(new PrinterEntry(p.Name, null, p.Name.StartsWith(@"\\", StringComparison.Ordinal), p.GetString("Port"), p.GetString("Printer Driver")));
        }
        var hosts = Hosts(context.OldPc.MapPath(@"%SystemRoot%\System32\drivers\etc\hosts"), own);
        if (hosts.Count(h => h.Flagged) is > 0 and var flagged)
            own.Add($"The hosts file points {flagged} well-known site(s) elsewhere; those lines are not carried over (malware does this).");
        foreach (var n in own) notes.Add(n);
        return new NetworkPayload(drives, printers, vpn, hosts, own);
    }

    /// <summary>The connections in a rasphone.pbk (an INI file: one [section] per connection).</summary>
    static void Phonebook(List<VpnEntry> into, string? path, string scope, List<string> notes)
    {
        if (Text(path, notes) is not { } text) return;
        string? name = null, server = null, strategy = null;
        void Flush() { if (name is not null && into.Count < MaxEntries) into.Add(new VpnEntry(name, scope, server, strategy)); }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { Flush(); (name, server, strategy) = (line[1..^1], null, null); continue; }
            if (name is null || line.IndexOf('=') is not (> 0 and var eq)) continue;
            var (key, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            if (key.Equals("PhoneNumber", StringComparison.OrdinalIgnoreCase) && value.Length > 0) server = value;
            else if (key.Equals("VpnStrategy", StringComparison.OrdinalIgnoreCase)) strategy = value switch
            {
                "1" or "2" => "PPTP", "3" or "4" => "L2TP", "5" or "6" => "SSTP", "7" or "8" or "14" => "IKEv2", _ => "Automatic",
            };
        }
        Flush();
    }

    /// <summary>The hosts file's entries other than Windows' own localhost lines.</summary>
    public static List<HostsEntry> ParseHosts(string text)
    {
        var list = new List<HostsEntry>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out _)) continue;
            var names = parts[1..].Select(n => n.ToLowerInvariant()).ToList();
            if (names.All(n => n == "localhost")) continue;
            var site = names.FirstOrDefault(n => WellKnown.Any(w => n == w || n.EndsWith("." + w, StringComparison.Ordinal)));
            list.Add(new HostsEntry(parts[0], names, site is not null, site is null ? null : $"Points {site} elsewhere: not carried over."));
            if (list.Count >= MaxEntries) break;
        }
        return list;
    }

    static IEnumerable<IRegKey> Sorted(IRegKey? key) => key is null ? [] : key.SubKeys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase);

    static List<HostsEntry> Hosts(string? path, List<string> notes) => Text(path, notes) is { } text ? ParseHosts(text) : [];

    static string? Text(string? path, List<string> notes)
    {
        if (path is null || !SourcePresence.IsFile(path)) return null;
        try
        {
            using var reader = new StreamReader(new MemoryStream(SourceFiles.ReadAllBytes(path, MaxFileBytes)), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notes.Add($"{Path.GetFileName(path)} could not be read: {e.Message}");
            return null;
        }
    }
}
