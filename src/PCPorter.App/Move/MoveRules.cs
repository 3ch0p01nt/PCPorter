using System.IO;
using System.Globalization;
using PCPorter.Core.Drives;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Move;

/// <summary>What a move wizard's run is doing, for the taskbar button.</summary>
public enum MoveActivity { Idle, Running, Paused, Blocked }

/// <summary>A restore run kept on this PC and the pairs it used (who it restored, who waits for Finish my move).</summary>
public sealed record KeptRun(RunInfo Run, IReadOnlyList<PairRecord> Pairs, string? Source);

/// <summary>The move's small decisions and wording, kept apart from the windows so the wizards and the command line share them.</summary>
public static class MoveRules
{
    /// <summary>
    /// Whether the paired account is an administrator (plan 8: the sign-in task is made only then, a requireAdministrator
    /// EXE cannot start from a standard user's task). PCPorter running elevated as the signed-in account itself proves it;
    /// otherwise the account must be a direct member of the Administrators group.
    /// </summary>
    public static bool PairedIsAdmin(bool elevated, bool differ, string pairedSid, string signedInSid, Func<IReadOnlySet<string>> admins) =>
        (elevated && !differ && pairedSid.Equals(signedInSid, StringComparison.OrdinalIgnoreCase)) || admins().Contains(pairedSid);

    /// <summary>
    /// Finish my move is offered to an account when a restore on this PC left work for it: an old user waiting for it
    /// (paired "Finish my move" with this account), or a restore made by another account that did not restore into this one
    /// (an account made after the main restore picks its old user by name). Undone runs leave nothing.
    /// </summary>
    public static bool FinishMyMoveWaiting(IEnumerable<KeptRun> runs, string mySid)
    {
        foreach (var r in runs.Where(r => r.Run.State != RunState.Undone))
        {
            if (r.Pairs.Any(p => p.Mode == PairMode.FinishMyMove && mySid.Equals(p.AccountSid, StringComparison.OrdinalIgnoreCase))) return true;
            if (r.Pairs.Count > 0 && !r.Pairs.Any(p => mySid.Equals(p.AccountSid, StringComparison.OrdinalIgnoreCase))
                && r.Pairs.Any(p => p.Mode is PairMode.FinishMyMove or PairMode.Pair)) return true;
        }
        return false;
    }

    /// <summary>"about 3 minutes left", "about 2 hours 10 minutes left"; null while the speed is not known.</summary>
    public static string? TimeLeft(TimeSpan? left)
    {
        if (left is not { } t) return null;
        if (t < TimeSpan.FromMinutes(1)) return "less than a minute left";
        if (t < TimeSpan.FromHours(1)) return $"about {Minutes((int)Math.Ceiling(t.TotalMinutes))} left";
        int hours = (int)t.TotalHours, minutes = (int)Math.Round(t.TotalMinutes - hours * 60.0);
        if (minutes == 60) { hours++; minutes = 0; }
        return $"about {hours} {(hours == 1 ? "hour" : "hours")}{(minutes > 0 ? " " + Minutes(minutes) : "")} left";
    }

    static string Minutes(int n) => n == 1 ? "1 minute" : $"{n} minutes";

    /// <summary>The backup's progress line, as the page shows it and Narrator reads it.</summary>
    public static string BackupLine(BackupProgress p) => p.Phase switch
    {
        BackupPhase.Planning => "Looking at what to back up...",
        BackupPhase.Copying => Join(
            $"Copying: {N(p.FilesDone)} of {N(p.FilesTotal)} files, {SaveDrive.Size(p.BytesDone)} of {SaveDrive.Size(p.BytesTotal)}",
            p.BytesPerSecond is { } s ? $"{SaveDrive.Size((long)s)}/s" : null, TimeLeft(p.Remaining)),
        BackupPhase.Paused => "Paused. " + (p.Message ?? ""),
        BackupPhase.Finishing => "Finishing: folders, times and the apps, settings and checklist...",
        BackupPhase.Verifying => "Checking every copy against the old PC's file...",
        _ => p.Message is { Length: > 0 } m ? "Stopped. " + m : "Backup finished.",
    };

    /// <summary>0 to 100 for the progress bar; null while the total is unknown.</summary>
    public static double? Percent(BackupProgress p) =>
        p.Phase == BackupPhase.Copying && p.BytesTotal + p.FilesTotal > 0
            ? Math.Min(100, 100.0 * (p.BytesDone + p.FilesDone * EtaModel.PerFileBytes) / (p.BytesTotal + (double)p.FilesTotal * EtaModel.PerFileBytes))
            : null;

    /// <summary>The backup's result in one line: counts, what to look at.</summary>
    public static (string Title, string Message, bool Ok) BackupSummary(BackupJobResult r)
    {
        if (r.Run is not { } run)
            return ("The backup did not start", string.Join(" ", r.Preflight.Findings.Where(f => f.Level == PreflightLevel.Refuse).Select(f => f.Message)), false);
        var quarantined = run.Skipped;
        var parts = new List<string> { $"{N(run.Copied)} {(run.Copied == 1 ? "file" : "files")} backed up ({SaveDrive.Size(run.Bytes)})" };
        if (quarantined > 0) parts.Add($"{N(quarantined)} skipped (the report says why)");
        if (run.Failed > 0) parts.Add($"{N(run.Failed)} could not be copied");
        var failedItems = r.Items.Where(i => !i.Ok).ToList();
        if (failedItems.Count > 0) parts.Add($"{failedItems.Count} {(failedItems.Count == 1 ? "part" : "parts")} need attention ({string.Join(", ", failedItems.Select(i => i.Id))})");
        if (run.Verify is { } v) parts.Add(v.Ok ? $"every copy checked ({N(v.Checked)})" : $"{N(v.Problems.Count)} copies did not match when checked");
        var message = string.Join("; ", parts) + ".";
        if (run.Cancelled) return ("Backup stopped", message + " Start the backup again on the same drive to go on: what is copied is kept.", false);
        if (run.Pause is { } pause) return ("Backup paused", pause.Message + " " + message + " Start the backup again to go on.", false);
        return r.Complete ? ("Backup done", message, true) : ("Backup done, with problems", message, false);
    }

    /// <summary>
    /// The progress milestone (25, 50 or 75 percent) passed between two readings, the highest one; null when none was.
    /// Narrator hears these, not every progress line.
    /// </summary>
    public static int? Milestone(double? before, double now)
    {
        foreach (var m in Milestones)
            if (now >= m && (before ?? -1) < m) return m;
        return null;
    }

    static readonly int[] Milestones = [75, 50, 25];

    /// <summary>"50% backed up, about 3 minutes left." What Narrator says at a milestone of the backup.</summary>
    public static string BackupMilestone(int percent, TimeSpan? left) =>
        $"{percent}% backed up" + (TimeLeft(left) is { } t ? $", {t}" : "") + ".";

    /// <summary>The restore's percent done from its step count; null while the count is unknown.</summary>
    public static double? RestorePercent(int done, int total) => total > 0 ? Math.Min(100, 100.0 * done / total) : null;

    /// <summary>The taskbar button's progress: nothing when idle, a bar while running (moving when the total is unknown), yellow when paused, red when blocked (an unplugged or full drive).</summary>
    public static (System.Windows.Shell.TaskbarItemProgressState State, double Value) Taskbar(MoveActivity activity, double? percent)
    {
        double value = Math.Clamp((percent ?? 0) / 100, 0, 1);
        return activity switch
        {
            MoveActivity.Idle => (System.Windows.Shell.TaskbarItemProgressState.None, 0),
            MoveActivity.Paused => (System.Windows.Shell.TaskbarItemProgressState.Paused, value),
            MoveActivity.Blocked => (System.Windows.Shell.TaskbarItemProgressState.Error, value),
            _ when percent is null => (System.Windows.Shell.TaskbarItemProgressState.Indeterminate, 0),
            _ => (System.Windows.Shell.TaskbarItemProgressState.Normal, value),
        };
    }

    /// <summary>The restore's progress line.</summary>
    public static string RestoreLine(int done, int total, string? label) =>
        label is null ? "Getting ready..." : $"Step {N(Math.Min(done + 1, Math.Max(total, 1)))} of {N(Math.Max(total, 1))}: {label}";

    /// <summary>The restore's result in one line.</summary>
    public static (string Title, string Message, bool Ok) RestoreSummary(RestoreRunResult r)
    {
        var message = $"{N(r.Done)} done, {N(r.Skipped)} skipped, {N(r.Failed)} failed.";
        if (r.State == RunState.Undone) return ("Undone", "Everything this restore changed was put back.", true);
        if (r.Stopped) return ("Restore stopped", message + " Nothing is lost: open Restore onto this PC again to continue or undo it.", false);
        if (r.WaitingForSignIn) return ("Almost done", message + " Sign out of Windows and in again to finish (desktop icons and pinned items); PCPorter then finishes by itself or from Finish the move.", r.Failed == 0);
        if (r.Problems.Count > 0) return ("Done, with problems", message + " " + string.Join(" ", r.Problems), false);
        return r.Failed == 0 ? ("Restore done", message, true) : ("Restore done, with problems", message + " Retry failed tries them again.", false);
    }

    /// <summary>What a conflict means, in the review tree.</summary>
    public static string? ConflictText(FileConflict c) => c switch
    {
        FileConflict.Identical => "The same file is already on this PC (not copied again).",
        FileConflict.Different => "A different file has this name here: both are kept, the old PC's as \"name (old PC)\".",
        _ => null,
    };

    /// <summary>A Windows Settings page link PCPorter opens ("ms-settings:appsfeatures"): nothing else is started.</summary>
    public static bool IsSettingsPage(string uri) =>
        uri.StartsWith("ms-settings:", StringComparison.Ordinal) && uri.Length is > 12 and < 80
        && uri[12..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    static string N(long n) => n.ToString("N0", CultureInfo.CurrentCulture);

    static string Join(params string?[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p)));
}
