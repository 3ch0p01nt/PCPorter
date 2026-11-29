using Microsoft.Win32;
using PCPorter.Migration.Items;
using PCPorter.Migration.Settings;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>One line of "Did we miss anything?": something of the backup, here or not.</summary>
/// <param name="Group">Apps, Files, Wi-Fi, Fonts, Printers, Network drives.</param>
/// <param name="Fix">The restore steps that would put it back ("Fix": a run of just these); empty when PCPorter cannot.</param>
/// <param name="Setting">A Windows settings page to do it by hand ("Open setting").</param>
public sealed record MissCheckRow(string Group, string Label, bool Here, string Detail)
{
    public IReadOnlyList<RestoreAction> Fix { get; init; } = [];
    public string? Setting { get; init; }
}

public sealed record MissCheckResult(IReadOnlyList<MissCheckRow> Rows)
{
    public int Missing => Rows.Count(r => !r.Here);
}

/// <summary>Whether an app of the backup is installed on the new PC; null when that cannot be told.</summary>
public interface IInstalledApps
{
    bool? IsInstalled(AppEntry app);
}

/// <summary>
/// "Did we miss anything?" (plan 10, task 5.5), after a restore: the new PC looked at again against the backup. Apps
/// (installed or not), the files of each restored folder (are they all there), Wi-Fi networks, the paired user's fonts,
/// network printers and mapped drives. Green or red per line, with "Fix" (the item's restore steps for what is
/// missing, from its own preview) or "Open setting". It only reads: the previews, the target's reads, the Wi-Fi list.
/// </summary>
public static class MissCheck
{
    const string FontsKey = FontsRestore.FontsKey;

    public static MissCheckResult Run(RestoreContext context, IWifiProfiles? wifi, IInstalledApps? apps, CancellationToken ct = default)
    {
        var rows = new List<MissCheckRow>();
        var backup = context.Backup;
        var paired = context.Pairs.FirstOrDefault(p => p.Mode == PairMode.Pair)?.Old.Name;

        // Apps: the ones PCPorter installs (winget, Store) and the backup ticked ("probably" matches and apps not used in a year are the owner's pick).
        if (apps is not null && Read<AppsPayload>(backup, AppsItem.Folder, AppsItem.AppsKey) is { } payload)
        {
            var steps = new AppsItem().Preview(context, ct);
            foreach (var a in payload.Apps.Where(a => a.Plan is AppPlan.Winget or AppPlan.Store && a.Selected))
            {
                ct.ThrowIfCancellationRequested();
                if (apps.IsInstalled(a) is not { } here) continue;
                var fix = steps.Where(s => s.Label == a.Name && !s.Locked).ToList();
                rows.Add(new MissCheckRow("Apps", a.Name, here, here ? "Installed." : fix.Count > 0 ? "Not installed. Fix installs it again." : "Not installed: install it from the maker or the Store.")
                { Fix = here ? [] : fix, Setting = here ? null : "ms-settings:appsfeatures" });
            }
        }

        // Files: every restored folder, are its files all here (a different file there means both are kept: here).
        foreach (var g in new FilesItem().Preview(context, ct).Where(a => !a.Locked).GroupBy(a => a.GroupLabel ?? a.Group))
        {
            ct.ThrowIfCancellationRequested();
            var all = g.ToList();
            var missing = all.Where(a => a.Conflict == FileConflict.None).ToList();
            rows.Add(new MissCheckRow("Files", g.Key, missing.Count == 0,
                missing.Count == 0 ? $"All {all.Count:N0} file(s) are here." : $"{missing.Count:N0} of {all.Count:N0} file(s) are not here, for example {missing[0].Label}.")
            { Fix = missing });
        }

        var secrets = Read<SecretsPayload>(backup, MigrationIds.Secrets, SecretsItem.PayloadKey);
        if (wifi is not null && secrets is { Kept: true })
        {
            var steps = new SecretsItem().Preview(context, ct);
            foreach (var w in secrets.Wifi)
            {
                bool here = wifi.Exists(w.Name);
                var fix = steps.Where(s => s.Key == "wifi:" + w.Name && !s.Locked).ToList();
                rows.Add(new MissCheckRow("Wi-Fi", w.Name, here, here ? "Known to this PC." : fix.Count > 0 ? "Not set up here. Fix adds it again." : "Not set up here: connect to it once.")
                { Fix = here ? [] : fix, Setting = here ? null : "ms-settings:network-wifi" });
            }
        }

        var settings = new SettingsItem().Preview(context, ct);
        if (paired is not null && Read<FontsPayload>(backup, SettingsItem.ItemId, FontsGroup.GroupId) is { } fonts)
            foreach (var font in fonts.Users.Where(u => u.User.Equals(paired, StringComparison.OrdinalIgnoreCase)).SelectMany(u => u.Fonts).Where(f => f.Kept is not null))
            {
                bool here = context.Target.GetValue(RegistryRoot.User, FontsKey, font.Name) is not null;
                rows.Add(new MissCheckRow("Fonts", font.Name, here, here ? "Installed for you." : "Not installed.")
                { Fix = here ? [] : settings.Where(s => s.Key == $"{FontsGroup.GroupId}:{paired}" && !s.Locked).ToList(), Setting = here ? null : "ms-settings:fonts" });
            }

        if (Read<NetworkPayload>(backup, SettingsItem.ItemId, NetworkGroup.GroupId) is { } network)
        {
            var fix = settings.Where(s => s.Group == NetworkGroup.GroupId && !s.Locked).ToList();
            bool Mine(string? user) => user is null || user.Equals(paired, StringComparison.OrdinalIgnoreCase);
            foreach (var p in network.Printers.Where(p => p.Network && Mine(p.User) && p.Name.StartsWith(@"\\", StringComparison.Ordinal)))
            {
                bool here = context.Target.KeyExists(RegistryRoot.User, @"Printers\Connections\" + p.Name.Replace('\\', ','));
                rows.Add(new MissCheckRow("Printers", p.Name, here, here ? "Connected." : "Not connected here.") { Fix = here ? [] : fix, Setting = here ? null : "ms-settings:printers" });
            }
            foreach (var d in network.Drives.Where(d => Mine(d.User)))
            {
                bool here = context.Target.KeyExists(RegistryRoot.User, @"Network\" + d.Letter);
                rows.Add(new MissCheckRow("Network drives", $"{d.Letter}: {d.RemotePath}", here, here ? "Mapped." : "Not mapped here.") { Fix = here ? [] : fix });
            }
        }
        return new MissCheckResult(rows);
    }

    static T? Read<T>(IBackupReader backup, string item, string key) where T : class => Reports.BackupReport.Read<T>(backup, item, key);
}

/// <summary>
/// The apps Windows lists as installed (Uninstall keys, machine-wide and the signed-in user's, read only): an app counts
/// as installed when a display name matches its name. Store apps are not listed there: null (cannot tell). Refused
/// inside a test run (tests fake it).
/// </summary>
public sealed class UninstallKeyApps : IInstalledApps
{
    const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    public UninstallKeyApps(string userSid)
    {
        if (TestHost.Active) throw new InvalidOperationException("The installed apps of this PC are never read inside a test run; tests use a fake.");
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            Add(hklm.OpenSubKey(Uninstall));
        }
        using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        Add(users.OpenSubKey(userSid + "\\" + Uninstall));
    }

    void Add(RegistryKey? key)
    {
        using (key)
        {
            if (key is null) return;
            foreach (var sub in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(sub);
                if (k?.GetValue("DisplayName") is string name && name.Length > 0) _names.Add(name.Trim());
            }
        }
    }

    public bool? IsInstalled(AppEntry app) =>
        app.Plan == AppPlan.Store ? null : _names.Contains(app.Name.Trim()) || _names.Any(n => n.StartsWith(app.Name.Trim(), StringComparison.OrdinalIgnoreCase));
}
