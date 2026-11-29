using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>How a run paired one old user (kept in its journal, so a later Finish my move knows who waits for it).</summary>
public sealed record PairRecord(string OldSid, string OldName, PairMode Mode, string? AccountSid);

/// <summary>
/// Finish my move (plan 7.1 pairing rules, 7.4, 11; task 4.8): another account of the new PC, or one made after the
/// main restore, signs in and opens PCPorter. Its old user is paired with it (the one the main run left for this
/// account, else the owner's pick, else the old user with the same name); every other old user is left alone. The
/// plan is every item's preview in that light (<see cref="RestoreContext.Finishing"/>: the PC-wide parts are the main
/// restore's) without what an earlier run of the backup already did, so the files, settings, mapped drives,
/// printers, VPN connections, startup apps and guided steps the main run left for this account (or left because
/// PCPorter ran as another account) are done now, by the user themselves. No other user's hive is ever loaded.
/// </summary>
public static class FinishMyMove
{
    public const string PairsMeta = "pairs";

    public static string Record(IReadOnlyList<UserPair> pairs) =>
        ItemJson.Write(pairs.Select(p => new PairRecord(p.Old.OldSid, p.Old.Name, p.Mode, p.Account?.Sid)).ToList());

    /// <summary>The pairs earlier runs of this backup used (not undone ones), newest first.</summary>
    public static IReadOnlyList<PairRecord> Recorded(RestorePaths paths, string backupId)
    {
        var list = new List<PairRecord>();
        foreach (var run in RestoreRuns.All(paths).Where(r => r.BackupId == backupId && r.State != RunState.Undone).Reverse())
        {
            using var j = RestoreJournal.Open(paths.RunFolder(run.RunId));
            if (j.Meta(PairsMeta) is { } json)
                try { list.AddRange(ItemJson.Read<List<PairRecord>>(json)); }
                catch (System.Text.Json.JsonException) { }
        }
        return list;
    }

    /// <summary>
    /// The old user whose move the signed-in account finishes: <paramref name="oldSid"/> when the owner picks one, else
    /// the one an earlier run left for this account (Finish my move), else the old user with this account's name.
    /// Null when none is waiting for it.
    /// </summary>
    public static BackupUser? OldUserFor(IBackupReader backup, NewPcAccount signedIn, RestorePaths paths, string? oldSid = null)
    {
        var users = backup.Users().Where(u => u.Selected).ToList();
        if (oldSid is not null) return users.FirstOrDefault(u => u.OldSid.Equals(oldSid, StringComparison.OrdinalIgnoreCase));
        var recorded = Recorded(paths, RestoreRuns.BackupIdOf(backup));
        if (recorded.FirstOrDefault(r => r.Mode == PairMode.FinishMyMove && signedIn.Sid.Equals(r.AccountSid, StringComparison.OrdinalIgnoreCase)) is { } left
            && users.FirstOrDefault(u => u.OldSid.Equals(left.OldSid, StringComparison.OrdinalIgnoreCase)) is { } user)
            return user;
        return users.FirstOrDefault(u => u.Name.Equals(signedIn.Name, StringComparison.OrdinalIgnoreCase))
            ?? (recorded.FirstOrDefault(r => r.Mode == PairMode.Pair && signedIn.Sid.Equals(r.AccountSid, StringComparison.OrdinalIgnoreCase)) is { } mine
                ? users.FirstOrDefault(u => u.OldSid.Equals(mine.OldSid, StringComparison.OrdinalIgnoreCase)) : null);
    }

    /// <summary>The pairs of a Finish my move run: <paramref name="old"/> into the signed-in account, every other old user skipped.</summary>
    /// <exception cref="ArgumentException">The signed-in account has no profile here.</exception>
    public static IReadOnlyList<UserPair> Pairs(IBackupReader backup, IReadOnlyList<NewPcAccount> accounts, ITargetSystem target, BackupUser old, ICloudSpace? cloud = null)
    {
        var signedIn = accounts.FirstOrDefault(a => a.Sid.Equals(target.UserSid, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("The account signed in now has no profile folder on this PC.", nameof(accounts));
        var pairs = UserPairing.Default(backup, accounts, target, cloud);
        foreach (var p in pairs.ToList())
        {
            if (p.Old.OldSid == old.OldSid) pairs = UserPairing.Change(pairs, p.Old.OldSid, PairMode.Pair, signedIn.Sid, backup, accounts, target, cloud);
            else if (p.Mode != PairMode.Skip) pairs = UserPairing.Change(pairs, p.Old.OldSid, PairMode.Skip, null, backup, accounts, target, cloud);
        }
        return pairs;
    }

    /// <summary>
    /// What Finish my move would do for the signed-in user: the ticked, unlocked steps of every item, without the ones
    /// an earlier run of this backup did. Empty: no work is left for this account.
    /// </summary>
    /// <param name="context">With <see cref="Pairs"/> and <see cref="RestoreContext.Finishing"/>.</param>
    public static IReadOnlyList<RestoreAction> Plan(RestoreContext context, IReadOnlyList<IRestorePreview> items, RestorePaths paths, CancellationToken ct = default)
    {
        if (!context.Finishing) throw new ArgumentException("The context is not a Finish my move context.", nameof(context));
        var done = RestoreRuns.DoneKeys(paths, RestoreRuns.BackupIdOf(context.Backup), exceptRunId: "");
        return items.SelectMany(i => i.Preview(context, ct)).Where(a => a.Selected && !a.Locked && !done.Contains((a.ItemId, a.Key))).ToList();
    }
}
