using PCPorter.Collectors;
using PCPorter.Collectors.Sources;
using PCPorter.Core.IO;
using PCPorter.Migration.Apps;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Target;
using PCPorter.Migration.Quarantine;
using PCPorter.Migration.Rules;

namespace PCPorter.Migration.Items;

/// <param name="ProfilePath">Relative to the user's profile (AppData\Roaming\vlc\vlcrc), where the restore puts it.</param>
/// <param name="StoredAt">Where the copy is in the backup (files\users\bob\... or secrets\users\bob\...).</param>
public sealed record AppDataFile(string ProfilePath, string StoredAt, long Size, string? Hash);

/// <summary>A file of the app that is not in the backup, and why (an OST, a macro template in the quarantine, a cache).</summary>
public sealed record AppDataSkip(string ProfilePath, string Reason);

public sealed record RegistryValueExport(string Name, RegType Type, string Data);

/// <summary>A registry key of the app with its values and subkeys, as read from the old PC's user hive.</summary>
public sealed record RegistryKeyExport(string Key, IReadOnlyList<RegistryValueExport> Values, IReadOnlyList<RegistryKeyExport> SubKeys);

public sealed record AppDataUser(string User, string? Sid, IReadOnlyList<AppDataFile> Files, IReadOnlyList<AppDataSkip> Skipped, IReadOnlyList<RegistryKeyExport> Registry);

/// <summary>One app's data (item "appdata", key = the rule id): restored after the app is installed, with its programs closed (plan 7.3).</summary>
public sealed record AppDataPayload(string RuleId, string Name, IReadOnlyList<string> Processes, bool RestoreAfterInstall, IReadOnlyList<AppDataUser> Users);

/// <summary>
/// The per-app rule engine (plan 7.3): for every rule in force (built-in rules, the owner's rules, game saves from the
/// Ludusavi list) and every backed-up user, which of the copied files belong to the app and which registry keys hold
/// its settings (read from the old PC's user hive). The files themselves are copied by the file run, which takes
/// AppData\Local and LocalLow only where a rule lists them; this item records them per app so the restore can put
/// them back over the fresh install's defaults, with undo. A file whose copy starts like a program (MZ) is never part
/// of an app's data, whatever the quarantine setting.
/// </summary>
/// <param name="processes">Closes the app's programs before and after its data is written (restore; null: no closer, the restore refuses).</param>
public sealed class AppDataItem(IAppProcesses? processes = null) : IBackupItem, IRestoreItem
{
    /// <summary>How long an app gets to close by itself before it is ended.</summary>
    public static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(15);
    public const string ItemId = "appdata";
    const int MaxRegistryDepth = 8, MaxRegistryValues = 5000;
    const long MaxRegistryBytes = 4L << 20;

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Apps;

    /// <summary>The rules that have something in a backed-up profile (a quick look for each path, nothing is opened).</summary>
    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct)
    {
        var profiles = context.Source.Roots.Where(r => r.Kind == RootKind.Profile).ToList();
        var list = new List<PlanEntry>();
        foreach (var rule in context.Rules.Rules)
        {
            ct.ThrowIfCancellationRequested();
            if (profiles.Any(p => rule.Files.Any(f => Present(p.ReadPath, f.ProfileRelative))) || rule.Registry.Count > 0 && RegistryPresent(context.OldPc, rule))
                list.Add(new PlanEntry(Id, rule.Id, rule.Name));
        }
        return list;
    }

    /// <summary>
    /// Per-app data (plan 7.3): each rule per user, put back over the fresh install's defaults after the app is installed
    /// (it overwrites, with undo). Only for the old user paired with the signed-in account; other users get it through
    /// Finish my move.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        var list = new List<RestoreAction>();
        foreach (var key in context.Backup.PayloadKeys(Id))
        {
            ct.ThrowIfCancellationRequested();
            if (context.Backup.Payload(Id, key) is not { } json) continue;
            var p = ItemJson.Read<AppDataPayload>(json);
            foreach (var u in p.Users.Where(u => u.Files.Count > 0 || u.Registry.Count > 0))
            {
                var (now, why) = Migration.Restore.RestorePreviews.SettingsFor(context, u.Sid, u.User);
                list.Add(new RestoreAction(Id, $"{p.RuleId}:{u.User}", $"{p.Name} ({u.User})", ItemJson.Write(new { rule = p.RuleId, user = u.User }), now)
                {
                    Group = p.RuleId, GroupLabel = p.Name, Bytes = u.Files.Sum(f => f.Size), Locked = !now,
                    Reason = why ?? (p.RestoreAfterInstall ? $"After {p.Name} is installed; it replaces the new install's defaults (undo keeps them)." : "Replaces what is there (undo keeps it)."),
                });
            }
        }
        return list;
    }

    // ---- restore (task 4.3) ----

    public RestorePhase Phase => RestorePhase.AppData;

    /// <summary>
    /// One app's data for one user (plan 7.3), after the apps are installed (its phase): the app's programs are closed
    /// (an installer may have started it, and it would write its defaults over the data), then every file goes to the
    /// paired account's profile and every registry value to their hive, OVERWRITING what is there; the run's journal
    /// keeps a copy of each (undo puts the new install's defaults back; copies of secrets are marked). The programs are
    /// closed again afterwards. Nothing is written for a user who is not paired with the signed-in account, a file that
    /// starts like a program (MZ), a path that leaves the profile, or a registry key a rule may not name.
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        var step = ItemJson.Read<StepJson>(action.Json);
        if (context.Backup.Payload(Id, step.Rule) is not { } json) return ActionResult.Failed("The backup does not hold this app's data any more.");
        var p = ItemJson.Read<AppDataPayload>(json);
        if (p.Users.FirstOrDefault(u => u.User == step.User) is not { } u) return ActionResult.Failed("The backup does not hold this user's data for the app.");
        if (Migration.Restore.RestorePreviews.PairOf(context, u.Sid, u.User) is not { Mode: Migration.Restore.PairMode.Pair, Account: { } account })
            return ActionResult.Failed(Migration.Restore.RestorePreviews.SettingsFor(context, u.Sid, u.User).Why ?? "This old user is not paired with the account signed in now.");
        if (processes is null) return ActionResult.Failed($"{p.Name} could not be closed (no way to close programs here), so its data was not written.");
        if (processes.Close(p.Processes, CloseWait) is { Count: > 0 } running)
            return ActionResult.Failed($"{p.Name} is still running ({string.Join(", ", running)}): close it, then Retry. Nothing was written.");

        var notes = new List<string>();
        int files = 0, values = 0;
        foreach (var f in u.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (Destination(account.ProfilePath, f.ProfilePath) is not { } dest) { notes.Add($"{f.ProfilePath} would leave the profile; it was not written."); continue; }
            byte[] bytes;
            using (var s = context.Backup.OpenStored(f.StoredAt))
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                bytes = ms.ToArray();
            }
            if (QuarantineRules.Classify("data", bytes.AsSpan(0, Math.Min(bytes.Length, QuarantineRules.HeaderBytes))) == QuarantineReason.MzHeader)
            {
                notes.Add($"{f.ProfilePath} starts like a program (MZ); program code is never restored as app data.");
                continue;
            }
            bool secret = f.StoredAt.StartsWith(MigrationIds.Secrets + "\\", StringComparison.OrdinalIgnoreCase);
            using (secret && context.Target is Migration.Restore.JournalledTarget j ? j.Secret() : null)
                context.Target.WriteFile(dest, new MemoryStream(bytes, writable: false));
            files++;
        }
        foreach (var key in u.Registry) values += WriteKey(context.Target, key, notes, ct);
        processes.Close(p.Processes, CloseWait);                // an app that started meanwhile would save its own over it on exit
        notes.Insert(0, $"{files} file(s) and {values} setting(s) of {p.Name} put back (undo brings back the new install's own).");
        return new ActionResult(true, null, null) { Notes = notes };
    }

    /// <summary>Nothing of its own: the run's journal takes the files and values back.</summary>
    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    /// <summary>The profile path plus a relative path that stays inside it; null when it would leave it or is not a local path.</summary>
    static string? Destination(string profile, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('\\', '/').Any(s => s is "" or "." or "..")) return null;
        try { return TargetRules.CheckFile(profile.TrimEnd('\\') + "\\" + relative); }
        catch (TargetRefusedException) { return null; }
    }

    static int WriteKey(ITargetSystem target, RegistryKeyExport key, List<string> notes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!RuleFile.IsAllowedRegistryKey(key.Key))
        {
            notes.Add($"{key.Key} is not a place app settings may be written; it was left alone.");
            return 0;
        }
        var relative = key.Key[@"HKCU\".Length..];
        int n = 0;
        foreach (var v in key.Values)
        {
            if (v.Type is RegType.Other) continue;                                  // a link or an unknown type is never written
            byte[] data;
            try { data = Convert.FromBase64String(v.Data); }
            catch (FormatException) { notes.Add($"A value of {key.Key} is damaged in the backup; it was left out."); continue; }
            target.SetValue(RegistryRoot.User, relative, v.Name, new TargetValue(v.Type, data));
            n++;
        }
        foreach (var sub in key.SubKeys) n += WriteKey(target, sub, notes, ct);
        return n;
    }

    sealed record StepJson(string Rule, string User);

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        var wanted = selected.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        var profiles = context.Source.Roots.Where(r => r.Kind == RootKind.Profile).ToList();
        var rows = store.Entries().Where(e => e.ItemId is MigrationIds.Files or MigrationIds.Secrets && e.Kind is EntryKind.File or EntryKind.Dir).ToList();
        var notes = new List<string>();
        foreach (var rule in context.Rules.Rules.Where(r => wanted.Contains(r.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var users = new List<AppDataUser>();
            foreach (var profile in profiles)
            {
                var prefix = profile.RelPrefix.Trim('\\') + "\\";
                var user = context.OldPc?.Users.FirstOrDefault(u => string.Equals(u.OriginalPath, profile.OriginalPath, StringComparison.OrdinalIgnoreCase));
                var files = new List<AppDataFile>();
                var skipped = new List<AppDataSkip>();
                foreach (var e in rows)
                {
                    if (!e.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var inProfile = e.RelPath[prefix.Length..];
                    bool listed = rule.Files.Any(f => f.Pattern.Matches(inProfile));
                    var skip = rule.Skip.FirstOrDefault(s => s.Path.Pattern.Matches(inProfile));
                    if (!listed && skip is null) continue;
                    if (e.Kind == EntryKind.Dir)
                    {
                        if (e.Status == EntryStatus.Skipped && e.Error is { } why) skipped.Add(new AppDataSkip(inProfile, why));     // a folder left out as a whole
                        continue;
                    }
                    if (e.Status != EntryStatus.Copied) { skipped.Add(new AppDataSkip(inProfile, e.Error ?? "Not copied.")); continue; }
                    if (skip is not null) { skipped.Add(new AppDataSkip(inProfile, skip.Reason)); continue; }
                    if (StartsLikeProgram(BackupLayout.PathOf(context.BackupFolder, e)))
                    {
                        skipped.Add(new AppDataSkip(inProfile, "It starts like a program (MZ); program code is never restored as app data."));
                        continue;
                    }
                    files.Add(new AppDataFile(inProfile, Path.Combine(e.ItemId, e.StoredRelPath), e.Size, e.HashXx3));
                }
                var registry = user is null || rule.Registry.Count == 0 ? [] : ExportRegistry(context.OldPc!.OpenHive(Hive.NtUser, user), rule, notes);
                if (files.Count > 0 || skipped.Count > 0 || registry.Count > 0)
                    users.Add(new AppDataUser(user?.UserName ?? profile.RelPrefix, user?.Sid, files, skipped, registry));
            }
            if (users.Count == 0) continue;
            store.SavePayload(Id, rule.Id, ItemJson.Write(new AppDataPayload(rule.Id, rule.Name, rule.Processes, rule.RestoreAfterInstall, users)));
        }
        return new ItemResult(notes);
    }

    /// <summary>The copy in the backup starts with MZ/ZM (a Windows program under any name).</summary>
    static bool StartsLikeProgram(string storedPath)
    {
        try
        {
            using var fs = new FileStream(LongPath.Prefix(Path.GetFullPath(storedPath)), FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> head = stackalloc byte[QuarantineRules.HeaderBytes];
            int n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return QuarantineRules.Classify("data", head[..n]) == QuarantineReason.MzHeader;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }      // unreadable: not taken
    }

    /// <summary>Whether a rule path's fixed part (up to the first wildcard) exists in the profile.</summary>
    static bool Present(string profileReadPath, string profileRelative)
    {
        var fixedPart = string.Join('\\', profileRelative.Split('\\').TakeWhile(s => !s.Contains('*')));
        return fixedPart.Length > 0 && SourcePresence.Of(Path.Combine(profileReadPath, fixedPart)) != Presence.Missing;
    }

    static bool RegistryPresent(ISystemSource? oldPc, AppRule rule) =>
        oldPc is not null && oldPc.Users.Any(u => oldPc.OpenHive(Hive.NtUser, u) is { } hive && rule.Registry.Any(k => hive.Open(HiveRelative(k)) is not null));

    static string HiveRelative(string ruleKey) => ruleKey[@"HKCU\".Length..];

    static List<RegistryKeyExport> ExportRegistry(IRegKey? hive, AppRule rule, List<string> notes)
    {
        var list = new List<RegistryKeyExport>();
        if (hive is null) return list;
        var budget = new Budget();
        foreach (var key in rule.Registry)
            if (hive.Open(HiveRelative(key)) is { } k) list.Add(Export(k, key, 0, budget));
        if (budget.Truncated) notes.Add($"{rule.Name}: its registry settings are larger than PCPorter keeps; only part of them was saved.");
        return list;
    }

    static RegistryKeyExport Export(IRegKey key, string path, int depth, Budget budget)
    {
        var values = new List<RegistryValueExport>();
        foreach (var name in key.ValueNames)
        {
            if (key.GetRaw(name) is not { } v) continue;
            if (!budget.Take(v.Raw.Length)) break;
            values.Add(new RegistryValueExport(name, v.Type, Convert.ToBase64String(v.Raw)));
        }
        var subKeys = new List<RegistryKeyExport>();
        if (depth < MaxRegistryDepth)
            foreach (var sub in key.SubKeys)
            {
                if (budget.Truncated) break;
                subKeys.Add(Export(sub, path + "\\" + sub.Name, depth + 1, budget));
            }
        else if (key.SubKeys.Any()) budget.Truncated = true;
        return new RegistryKeyExport(path, values, subKeys);
    }

    sealed class Budget
    {
        int _values;
        long _bytes;
        public bool Truncated;

        public bool Take(int bytes)
        {
            if (++_values > MaxRegistryValues || (_bytes += bytes) > MaxRegistryBytes) { Truncated = true; return false; }
            return true;
        }
    }
}
