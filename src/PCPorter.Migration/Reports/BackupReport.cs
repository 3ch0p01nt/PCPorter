using System.Globalization;
using System.Text;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using static PCPorter.Migration.Reports.MovePage;

namespace PCPorter.Migration.Reports;

/// <summary>What Backup.html shows that backup.db does not hold: this run's pre-flight, its result and the items' outcomes.</summary>
public sealed record BackupReportFacts
{
    public PreflightResult? Preflight { get; init; }
    /// <summary>The file run; null when the page is made again from backup.db alone (then verify comes from its meta).</summary>
    public BackupRunResult? Run { get; init; }
    public IReadOnlyList<ItemOutcome> Items { get; init; } = [];
    public DateTimeOffset Generated { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Backup.html (plan 10, task 5.1), in the backup folder: what was backed up per user and item, what was skipped and why
/// (caches, cloud-only files, quarantine with reasons, live-only items on a dead drive), failures, the verify result and
/// the drive and time facts. Made from backup.db as any reader sees it (<see cref="IBackupReader"/>), so it can be made
/// again later; no secret is ever in it (only names and paths, redacted like every value).
/// </summary>
public static class BackupReport
{
    public const string FileName = MoveFiles.Backup;
    const int MaxRows = 200;

    /// <summary>backup.db meta keys of the verify result (written by <see cref="BackupJob"/>).</summary>
    public const string VerifyModeMeta = "verify_mode", VerifyCheckedMeta = "verify_checked", VerifyProblemsMeta = "verify_problems";

    static readonly (string Id, string Title)[] Sections =
        [("summary", "Summary"), ("what", "What was backed up"), ("skipped", "Skipped and why"), ("problems", "Problems"), ("verify", "Check of the copies"), ("facts", "Drive and time"), ("next", "On the new PC")];

    public static string Render(IBackupReader backup, BackupReportFacts facts)
    {
        var entries = backup.Entries();
        var files = entries.Where(e => e.Kind == EntryKind.File).ToList();
        var copied = files.Where(e => e.Status == EntryStatus.Copied).ToList();
        var failed = entries.Where(e => e.Status == EntryStatus.Failed).ToList();
        var deleted = files.Count(e => e.Status == EntryStatus.Deleted);
        var skipped = entries.Where(e => e.Status == EntryStatus.Skipped && !IsQuarantine(e)).ToList();
        var quarantine = backup.Quarantine();
        var checklist = Read<ChecklistPayload>(backup, ChecklistItem.ItemId, ChecklistItem.PayloadKey);
        var secrets = Read<SecretsPayload>(backup, MigrationIds.Secrets, SecretsItem.PayloadKey);
        var verify = Verify(backup, facts);
        var itemFailures = facts.Items.Where(i => !i.Ok).ToList();
        var state = facts.Run is { } run ? run.Cancelled ? "cancelled" : run.Pause is not null ? "paused" : "done" : backup.Meta("last_run_state") ?? "done";
        bool live = backup.Meta("source_kind") == "live";

        var (heading, line, level) = state switch
        {
            "cancelled" => ("Backup stopped", "The backup was stopped before it finished. Start it again to copy the rest: what is copied is kept.", Mark.ToDo),
            "paused" => ("Backup paused", "The backup is paused. Continue it in PCPorter: what is copied is kept.", Mark.ToDo),
            _ when failed.Count > 0 || itemFailures.Count > 0 || verify is { Problems: > 0 } =>
                ("Backup finished with problems", "Most things are backed up, but some could not be. The Problems section says what and why; Retry copies them again.", Mark.Failed),
            _ => ("Backup complete", "Everything that was picked is on the backup drive" + (verify is { Problems: 0, Checked: > 0 } ? " and was checked." : "."), Mark.Done),
        };
        var factLines = new List<string>
        {
            Count(copied.Count, "file") + " backed up (" + Size(copied.Sum(e => e.Size)) + ")",
            Count(skipped.Count + quarantine.Count, "item") + " skipped",
            Count(failed.Count, "problem"),
            live ? "From the running old PC" : backup.Meta("source_kind") == "image" ? "From a disk image of the old PC" : "From the old PC's drive",
            "Made " + When(facts.Generated),
        };

        var h = new StringBuilder(64 * 1024);
        Open(h, "PCPorter backup", "Backup of the old PC", heading, line, level, factLines, Sections);

        // What was backed up
        h.Append("<section id=\"what\"><h2>What was backed up</h2>");
        var summary = Read<FilesPayload>(backup, MigrationIds.Files, FilesItem.PayloadKey);
        if (summary is { Roots.Count: > 0 })
        {
            h.Append("<h3>Files</h3>");
            Table(h, ["Folder", "Files", "Size", "Secrets", "Skipped", "Kept out", "Problems"],
                summary.Roots.Select(r => (IReadOnlyList<string?>)[r.Path, N(r.Files), Size(r.Bytes), N(r.Secrets), N(r.Skipped), N(r.Quarantined), N(r.Failed)]));
        }
        else h.Append($"<p>{E(Count(copied.Count, "file"))} backed up.</p>");
        var users = backup.Users();
        if (users.Count > 0)
            h.Append($"<p class=\"muted\">Users on the old PC: {E(string.Join(", ", users.Select(u => u.Name + (u.Selected ? "" : " (not backed up)"))))}.</p>");
        h.Append("<h3>Apps, settings and the rest</h3>");
        foreach (var row in ItemRows(backup, secrets, checklist, deleted)) h.Append(row);
        foreach (var i in itemFailures) h.Append(Row(Mark.Failed, ItemName(i.Id), i.Error));
        h.Append("</section>");

        // Skipped and why
        h.Append("<section id=\"skipped\"><h2>Skipped and why</h2>");
        if (skipped.Count == 0 && quarantine.Count == 0) h.Append("<p class=\"muted\">Nothing was skipped.</p>");
        if (skipped.Count > 0)
        {
            h.Append("<h3>Left out on purpose</h3>");
            Table(h, ["Why", "Files and folders", "Size"],
                skipped.GroupBy(e => e.Error ?? "Left out.").OrderByDescending(g => g.Sum(e => e.Size)).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => (IReadOnlyList<string?>)[g.Key, N(g.Count()), Size(g.Sum(e => e.Size))]));
        }
        if (quarantine.Count > 0)
        {
            h.Append("<h3>Programs and scripts kept out</h3><p>Programs, scripts, macros and disk images are listed, not copied, so nothing harmful moves. Install your apps fresh on the new PC instead.</p>");
            Table(h, ["File", "Why", "Signed by", "Taken along"],
                quarantine.Take(MaxRows).Select(q => (IReadOnlyList<string?>)[q.SourcePath, QuarantineWhy(q.Reason), q.Signer ?? "Not signed", q.OptedIn ? "Yes (you picked it)" : "No"]));
            if (More(quarantine.Count, MaxRows, "backup.db") is { } more) h.Append($"<p class=\"muted\">{E(more)}</p>");
        }
        foreach (var f in summary?.Finds.Where(f => f.StoredAt is null) ?? [])
            h.Append(Row(Mark.Skipped, $"{f.Label}: {f.Path}", f.Note ?? "Not backed up."));
        var liveOnly = checklist?.Entries.Where(e => e.LiveOnly).ToList() ?? [];
        if (liveOnly.Count > 0)
        {
            h.Append("<h3>Only from the running old PC</h3><p>These cannot be read from a drive alone (Windows protects them with the old PC's sign-in). They are on the checklist.</p>");
            foreach (var e in liveOnly) h.Append(Row(Mark.ToDo, e.Title, Detail(e.Title, e.Detail)));
        }
        h.Append("</section>");

        // Problems
        h.Append("<section id=\"problems\"><h2>Problems</h2>");
        if (failed.Count == 0 && itemFailures.Count == 0) h.Append("<p class=\"ok\">No problems.</p>");
        else
        {
            if (failed.Count > 0)
            {
                h.Append($"<p>{E(Count(failed.Count, "file or folder", "files and folders"))} could not be backed up. Retry in PCPorter copies them again (a top-up).</p>");
                Table(h, ["File", "What went wrong"], failed.Take(MaxRows).Select(e => (IReadOnlyList<string?>)[e.RelPath, e.Error ?? "Not copied."]));
                if (More(failed.Count, MaxRows, "backup.db") is { } more) h.Append($"<p class=\"muted\">{E(more)}</p>");
            }
            foreach (var i in itemFailures) h.Append(Row(Mark.Failed, ItemName(i.Id), i.Error));
        }
        var notes = facts.Items.SelectMany(i => i.Notes).Distinct(StringComparer.Ordinal).ToList();
        if (notes.Count > 0)
        {
            h.Append("<h3>Notes</h3><ul>");
            foreach (var n in notes.Take(MaxRows)) h.Append($"<li>{E(n)}</li>");
            h.Append("</ul>");
        }
        h.Append("</section>");

        // Verify
        h.Append("<section id=\"verify\"><h2>Check of the copies</h2>");
        if (verify is null) h.Append("<p class=\"muted\">The copies were not checked.</p>");
        else
        {
            var how = verify.Mode == "full" ? "read back from the backup drive and compared with the originals" : "compared by size with what was copied";
            h.Append(verify.Problems == 0
                ? Row(Mark.Done, "All copies match", $"{Count(verify.Checked, "copy", "copies")} {how}.")
                : Row(Mark.Failed, $"{Count(verify.Problems, "copy", "copies")} did not match", $"Of {Count(verify.Checked, "copy", "copies")} {how}, {verify.Problems} did not match. They are listed under Problems; Retry copies them again."));
        }
        if (deleted > 0)
            h.Append(Row(Mark.Deleted, "Secrets deleted after the restore",
                $"{Count(deleted, "secret file")} (Wi-Fi passwords, keys, password exports) were deleted from the backup drive after the restore{(When(backup.Meta(SecretsCleanup.DeletedMeta)) is { } at ? " on " + at : "")}. They are not missing."));
        h.Append("</section>");

        // Drive and time
        h.Append("<section id=\"facts\"><h2>Drive and time</h2><table><tbody>");
        void Kv(string k, string? v) { if (v is not null) h.Append($"<tr><th scope=\"row\">{E(k)}</th><td>{E(v)}</td></tr>"); }
        Kv("Backed up from", live ? "The running old PC (a snapshot, so files in use were copied too)" : backup.Meta("source_kind") == "image" ? "A disk image of the old PC" : "The old PC's drive, plugged into this PC");
        Kv("Started", When(backup.Meta("last_run_started_utc")));
        Kv("Finished", When(backup.Meta("last_run_finished_utc")));
        if (facts.Preflight?.Target is { } t)
        {
            Kv("Backup drive format", t.Format.FileSystem);
            Kv("Space needed", Size(t.RequiredBytes));
        }
        Kv("Made by", "PCPorter " + (backup.Meta("pcporter_version") ?? "?"));
        h.Append("</tbody></table>");
        var warnings = (facts.Preflight?.Findings.Where(f => f.Level != PreflightLevel.Refuse).Select(f => f.Message) ?? []).Concat(facts.Preflight?.Target?.Warnings ?? []).Distinct().ToList();
        if (warnings.Count > 0)
        {
            h.Append("<h3>Before the backup</h3><ul>");
            foreach (var w in warnings) h.Append($"<li>{E(w)}</li>");
            h.Append("</ul>");
        }
        h.Append("</section>");

        // Next
        h.Append("<section id=\"next\"><h2>On the new PC</h2><ol class=\"todo\">");
        h.Append("<li>Plug in this drive, start PCPorter and pick <b>Move to my new PC &gt; Restore onto this PC</b>.</li>");
        h.Append($"<li>If Smart App Control stops PCPorter, read <a href=\"{MoveFiles.HowTo}\">{MoveFiles.HowTo}</a> in this folder: everything important can be restored by hand.</li>");
        h.Append($"<li>The manual steps are on <a href=\"{MoveFiles.Checklist}\">{MoveFiles.Checklist}</a>.</li>");
        if (secrets is { Kept: true } && deleted == 0)
            h.Append("<li>After the restore, delete the secrets folder from this drive (PCPorter offers it): anyone with the drive could read the Wi-Fi passwords and keys in it.</li>");
        h.Append("</ol></section>");

        Close(h, "Made by PCPorter. Nothing was sent anywhere; this page needs no internet.");
        return h.ToString();
    }

    /// <summary>Writes Backup.html into the backup folder.</summary>
    public static string Write(string backupFolder, IBackupReader backup, BackupReportFacts facts) =>
        PCPorter.Reports.ReportKit.Write(backupFolder, FileName, Render(backup, facts));

    sealed record VerifyFacts(string Mode, int Checked, int Problems);

    static VerifyFacts? Verify(IBackupReader backup, BackupReportFacts facts)
    {
        if (facts.Run?.Verify is { Mode: not VerifyMode.None } v) return new(v.Mode.ToString().ToLowerInvariant(), v.Checked, v.Problems.Count);
        if (backup.Meta(VerifyModeMeta) is { } mode and not "none"
            && int.TryParse(backup.Meta(VerifyCheckedMeta), CultureInfo.InvariantCulture, out var n) && int.TryParse(backup.Meta(VerifyProblemsMeta), CultureInfo.InvariantCulture, out var p))
            return new(mode, n, p);
        return null;
    }

    static IEnumerable<string> ItemRows(IBackupReader backup, SecretsPayload? secrets, ChecklistPayload? checklist, int deleted)
    {
        if (Read<AppsPayload>(backup, AppsItem.Folder, AppsItem.AppsKey) is { } apps)
        {
            int auto = apps.Apps.Count(a => a.Plan is AppPlan.Winget or AppPlan.Store);
            int hand = apps.Apps.Count(a => a.Plan is not (AppPlan.Winget or AppPlan.Store or AppPlan.Skip));
            yield return Row(Mark.Done, "Apps", $"{Count(apps.Apps.Count, "app")} listed: {auto} can be installed fresh automatically, {hand} from the maker (on the checklist). Apps are installed new on the new PC, never copied.");
        }
        var rules = backup.PayloadKeys(AppDataItem.ItemId);
        if (rules.Count > 0)
        {
            var names = rules.Select(k => Read<AppDataPayload>(backup, AppDataItem.ItemId, k)?.Name).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList();
            yield return Row(Mark.Done, "App data", $"Settings and data of {Count(names.Count, "app")}: {string.Join(", ", names)}.");
        }
        var groups = backup.PayloadKeys(SettingsItem.ItemId);
        if (groups.Count > 0)
        {
            var labels = WindowsSettings.Groups.Where(g => groups.Contains(g.Id)).Select(g => g.Label).ToList();
            yield return Row(Mark.Done, "Windows settings", string.Join(", ", labels) + ".");
        }
        if (Read<BrowsersPayload>(backup, BrowsersItem.ItemId, BrowsersItem.PayloadKey) is { } browsers)
        {
            var parts = browsers.Profiles.Select(p => $"{p.Browser} ({p.Profile}): {Count(p.Bookmarks, "bookmark")}").ToList();
            if (browsers.PasswordExports.Count > 0) parts.Add($"{Count(browsers.PasswordExports.Count, "password export")} (in the secrets folder)");
            yield return Row(Mark.Done, "Browsers", parts.Count == 0 ? "No browser profiles were found." : string.Join("; ", parts) + ".");
        }
        if (secrets is not null)
        {
            if (!secrets.Kept) yield return Row(Mark.Skipped, "Secrets", "\"Back up secrets\" was off: Wi-Fi passwords, certificates, keys and password exports were not backed up.");
            else
            {
                var withKey = secrets.Wifi.Count(w => w.HasKey);
                var text = $"{Count(secrets.Wifi.Count, "Wi-Fi network")} ({withKey} with {(withKey == 1 ? "its" : "their")} password), {Count(secrets.Certificates.Count(c => c.StoredAt is not null), "certificate")}, " +
                           $"{Count(secrets.Files.Count, "key or vault file", "key and vault files")}, {Count(secrets.Vpn.Count, "VPN phone book")}. They are in the secrets folder, never among the files.";
                yield return deleted > 0 ? Row(Mark.Deleted, "Secrets", text + " Deleted from the backup drive after the restore.") : Row(Mark.Done, "Secrets", text);
            }
        }
        if (backup.Payload(GameLibrariesItem.ItemId, GameLibrariesItem.PayloadKey) is not null)
            yield return Row(Mark.Done, "Game libraries and saves", "Where your games and saves were, so they can be found again after the games are installed.");
        if (backup.Payload(DesktopPhotoItem.ItemId, DesktopPhotoItem.PayloadKey) is not null || backup.Payload(DesktopPhotoItem.ItemId, DesktopPhotoItem.LayoutKey) is not null)
            yield return Row(Mark.Done, "Desktop photo", "How the old desktop looked, to compare on the new PC.");
        if (checklist is not null)
            yield return Row(Mark.Done, "Checklist", $"{Count(checklist.Entries.Count, "manual step")} for the new PC (sign-ins, licences, what cannot move): see {MoveFiles.Checklist}.");
    }

    internal static T? Read<T>(IBackupReader backup, string item, string key) where T : class
    {
        if (backup.Payload(item, key) is not { } json) return null;
        try { return ItemJson.Read<T>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static bool IsQuarantine(BackupEntry e) => e.Error?.StartsWith(Copier.QuarantinePrefix, StringComparison.Ordinal) == true;

    static string QuarantineWhy(string code) =>
        Enum.GetValues<Quarantine.QuarantineReason>().FirstOrDefault(r => r != Quarantine.QuarantineReason.None && Quarantine.QuarantineRules.Code(r) == code) is var r and not Quarantine.QuarantineReason.None
            ? Quarantine.QuarantineRules.Describe(r) : "Kept out.";

    /// <summary>The plain name of an item, for the move pages.</summary>
    public static string ItemName(string id) => id switch
    {
        MigrationIds.Files => "Files", MigrationIds.Secrets => "Wi-Fi, keys and other secrets", AppsItem.Folder => "Apps", AppDataItem.ItemId => "App data",
        SettingsItem.ItemId => "Windows settings", BrowsersItem.ItemId => "Browsers", ChecklistItem.ItemId => "Checklist", DesktopPhotoItem.ItemId => "Desktop photo",
        GameLibrariesItem.ItemId => "Game libraries", AppShortcutsItem.ItemId => "Shortcuts", _ => id,
    };

    static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
