using System.Text;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;
using static PCPorter.Migration.Reports.MovePage;

namespace PCPorter.Migration.Reports;

/// <summary>What Migration.html shows besides the run's journal.</summary>
public sealed record MigrationReportFacts
{
    public DateTimeOffset Generated { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>The backup holds a checklist (CHECKLIST.html is written beside the page).</summary>
    public bool HasChecklist { get; init; }
    /// <summary>The backup's secrets were deleted after the restore (backup.db meta).</summary>
    public bool SecretsDeleted { get; init; }
    /// <summary>The backup kept secrets (Wi-Fi passwords, keys) that are still on the drive.</summary>
    public bool SecretsOnDrive { get; init; }
    /// <summary>"Did we miss anything?" when it was run (task 5.5).</summary>
    public MissCheckResult? Miss { get; init; }
}

/// <summary>
/// Migration.html (plan 10, task 5.2), in the restore run's folder on the new PC: per item what was done, skipped or
/// failed, the reason and what to do; who went where; the restore point and the pre-scan; Retry and Undo (in PCPorter);
/// links to the checklist and the before-you-wipe list. Made from the run's journal, so it is the same after a crash
/// or a Continue; written again at the end of every start of the run.
/// </summary>
public static class MigrationReport
{
    public const string FileName = MoveFiles.Migration;
    /// <summary>Rows of one item listed one by one; more (thousands of files) are counted, problems still listed.</summary>
    const int MaxRowsPerItem = 60;

    static readonly (string Id, string Title)[] Sections =
        [("summary", "Summary"), ("todo", "To do"), ("items", "What moved"), ("missed", "Did we miss anything?"), ("users", "Users"), ("safety", "Safety"), ("next", "Next")];

    static readonly string[] Order = [AppsItem.Folder, AppDataItem.ItemId, MigrationIds.Files, Settings.SettingsItem.ItemId, MigrationIds.Secrets,
        BrowsersItem.ItemId, AppShortcutsItem.ItemId, DesktopPhotoItem.ItemId, ChecklistItem.ItemId];

    public static string Render(RestoreJournal journal, string runId, MigrationReportFacts facts)
    {
        var actions = journal.Actions();
        var state = journal.State;
        bool waiting = state == RunState.Pending && journal.Meta(SignOutFirst.WaitingMeta) == "signin";
        int done = actions.Count(a => a.Status == ActionStatus.Done), failed = actions.Count(a => a.Status == ActionStatus.Failed);
        int skipped = actions.Count(a => a.Status == ActionStatus.Skipped), open = actions.Count(a => a.Status is ActionStatus.Planned or ActionStatus.Pending);
        var pairs = Pairs(journal);

        var (heading, line, level) = state switch
        {
            RunState.Undone => ("This restore was undone", "Everything this restore changed was put back as it was before.", Mark.Note),
            RunState.Pending when waiting => ("Almost done: sign out and back in", "One last group of settings is applied when you sign in again (Windows would overwrite it otherwise). PCPorter opens by itself after you sign in.", Mark.Waiting),
            RunState.Pending => ("The restore stopped", "It did not finish. Open PCPorter: it offers Continue (the rest is done, nothing twice) or Undo.", Mark.ToDo),
            _ when failed > 0 => ("Restored, with some problems", "Most things moved. The To do list says what did not, and what to do.", Mark.Failed),
            _ => ("Everything moved", "Everything you picked was restored. The checklist has the steps only you can do.", Mark.Done),
        };
        var factLines = new List<string> { Count(done, "step") + " done", Count(skipped, "step") + " skipped", Count(failed, "problem") };
        if (open > 0) factLines.Add(Count(open, "step") + " not done yet");
        if (When(journal.Meta("started_utc")) is { } started) factLines.Add("Started " + started);
        factLines.Add("Run " + runId);

        var h = new StringBuilder(64 * 1024);
        Open(h, "PCPorter restore", "Restore onto this PC", heading, line, level, factLines, Sections);

        // To do
        h.Append("<section id=\"todo\"><h2>To do</h2>");
        int todo = 0;
        if (waiting) { h.Append(Row(Mark.Waiting, "Sign out and sign in again", "Then PCPorter opens by itself and applies the last settings (desktop icon positions, the one-time Start and taskbar layout).")); todo++; }
        if (state == RunState.Pending && !waiting) { h.Append(Row(Mark.ToDo, "Continue or undo the restore", "Open PCPorter: Move to my new PC shows this restore with Continue and Undo.")); todo++; }
        foreach (var a in actions.Where(a => a.Status == ActionStatus.Failed))
        {
            h.Append(Row(Mark.Failed, $"{BackupReport.ItemName(a.ItemId)}: {a.Label}", a.Note ?? "It did not work.", "Fix what the message says, then use Retry failed in PCPorter (Move to my new PC > Results)."));
            todo++;
        }
        foreach (var p in pairs.Where(p => p.Mode == PairMode.FinishMyMove))
        {
            h.Append(Row(Mark.ToDo, $"Finish the move of {p.OldName}", $"Sign in on this PC with the account for {p.OldName}, open PCPorter and pick Finish my move: their files and settings are restored then."));
            todo++;
        }
        if (facts.HasChecklist)
        {
            h.Append(Row(Mark.ToDo, "Do the manual steps", "Sign-ins, licences and what cannot move.", linkHtml: $"<a href=\"{MoveFiles.Checklist}\">Open the checklist</a>"));
            todo++;
        }
        if (facts.SecretsOnDrive && !facts.SecretsDeleted) { h.Append(Row(Mark.ToDo, "Delete the secrets folder from the backup drive", "It holds Wi-Fi passwords and keys that anyone with the drive could read. PCPorter shows what is deleted before it deletes it.")); todo++; }
        if (todo == 0) h.Append("<p class=\"ok\">Nothing left to do.</p>");
        h.Append("</section>");

        // What moved
        h.Append("<section id=\"items\"><h2>What moved</h2>");
        if (actions.Count == 0) h.Append("<p class=\"muted\">Nothing was picked to restore.</p>");
        foreach (var g in actions.GroupBy(a => a.ItemId).OrderBy(g => Array.IndexOf(Order, g.Key) is var i and >= 0 ? i : Order.Length).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var list = g.ToList();
            h.Append($"<h3>{E(BackupReport.ItemName(g.Key))}</h3>");
            int d = list.Count(a => a.Status == ActionStatus.Done), s = list.Count(a => a.Status == ActionStatus.Skipped), f = list.Count(a => a.Status == ActionStatus.Failed);
            h.Append($"<p class=\"muted\">{E($"{d} done, {s} skipped, {f} failed" + (list.Count - d - s - f > 0 ? $", {list.Count - d - s - f} not done yet" : ""))}.</p>");
            // Problems and skips first, then what was done, up to the cap.
            var shown = list.OrderBy(a => a.Status switch { ActionStatus.Failed => 0, ActionStatus.Skipped => 1, ActionStatus.Planned or ActionStatus.Pending => 2, _ => 3 }).ThenBy(a => a.Id).ToList();
            var visible = shown.Where((a, i) => i < MaxRowsPerItem || a.Status == ActionStatus.Failed).ToList();
            foreach (var a in visible)
                h.Append(Row(MarkOf(a.Status), a.Label, a.Note ?? (a.Status == ActionStatus.Skipped ? "Skipped." : null)));
            if (shown.Count > visible.Count) h.Append($"<p class=\"muted\">{E($"{shown.Count - visible.Count:N0} more done steps are in the journal.")}</p>");
        }
        h.Append("</section>");

        // Did we miss anything?
        h.Append("<section id=\"missed\"><h2>Did we miss anything?</h2>");
        if (facts.Miss is not { } miss) h.Append("<p class=\"muted\">Not checked yet: use \"Did we miss anything?\" in PCPorter to compare this PC with the backup.</p>");
        else
        {
            h.Append(miss.Missing == 0 ? "<p class=\"ok\">Everything of the backup that PCPorter can check is on this PC.</p>"
                : $"<p>{E($"{miss.Missing} thing(s) of the backup are not on this PC. Fix in PCPorter puts them back, or open the setting and do it by hand.")}</p>");
            foreach (var r in miss.Rows.OrderBy(r => r.Here).ThenBy(r => r.Group, StringComparer.Ordinal))
                h.Append(Row(r.Here ? Mark.Done : Mark.ToDo, $"{r.Group}: {r.Label}", r.Detail, linkHtml: r.Here ? null : SettingsLink(r.Setting)));
        }
        h.Append("</section>");

        // Users
        h.Append("<section id=\"users\"><h2>Users</h2>");
        if (pairs.Count == 0) h.Append("<p class=\"muted\">No users of the old PC were restored.</p>");
        else Table(h, ["Old user", "Where their files and settings went"], pairs.Select(p => (IReadOnlyList<string?>)[p.OldName, p.Mode switch
        {
            PairMode.Pair => "Into an account of this PC",
            PairMode.FinishMyMove => "Waits for that account: Finish my move",
            PairMode.Folder => "Into a \"From old PC\" folder",
            _ => "Not restored",
        }]));
        h.Append("</section>");

        // Safety
        h.Append("<section id=\"safety\"><h2>Safety</h2>");
        var point = journal.Meta("restore_point");
        h.Append(point is null or "none"
            ? Row(Mark.Note, "Restore point", journal.Meta("restore_point_note") ?? "No restore point was made. Undo comes from PCPorter's journal.")
            : Row(Mark.Done, "Restore point", journal.Meta("restore_point_note") ?? "A Windows restore point was made before anything changed."));
        h.Append(journal.Meta("prescan") switch
        {
            "clean" => Row(Mark.Done, "Virus check of the backup", "Microsoft Defender found nothing."),
            "findings" => Row(Mark.Done, "Virus check of the backup", "Microsoft Defender found threats; those files were not restored."),
            "notactive" => Row(Mark.Note, "Virus check of the backup", "Microsoft Defender is not in charge on this PC; you confirmed a check with your own antivirus."),
            "failed" => Row(Mark.Note, "Virus check of the backup", "The Defender check did not finish."),
            _ => Row(Mark.Note, "Virus check of the backup", "No Defender check was run for this restore."),
        });
        h.Append(Row(Mark.Note, "Undo", state == RunState.Undone ? "This restore was undone." : "PCPorter can undo this restore: Move to my new PC > Results > Undo. Apps it installed are uninstalled only if you ask."));
        if (journal.Meta("signin_note") is { } signin) h.Append(Row(Mark.Note, "Sign-in task", signin));
        h.Append("</section>");

        // Next
        h.Append("<section id=\"next\"><h2>Next</h2><ol class=\"todo\">");
        if (facts.HasChecklist) h.Append($"<li>Do the manual steps: <a href=\"{MoveFiles.Checklist}\">{MoveFiles.Checklist}</a>.</li>");
        if (facts.Miss is null) h.Append("<li>Use \"Did we miss anything?\" in PCPorter to compare this PC with the backup.</li>");
        h.Append($"<li>Before you wipe the old PC, go through <a href=\"{MoveFiles.BeforeYouWipe}\">{MoveFiles.BeforeYouWipe}</a>.</li>");
        h.Append("</ol></section>");

        Close(h, "Made by PCPorter on this PC. Nothing was sent anywhere; this page needs no internet.");
        return h.ToString();
    }

    static Mark MarkOf(ActionStatus s) => s switch
    {
        ActionStatus.Done => Mark.Done, ActionStatus.Failed => Mark.Failed, ActionStatus.Skipped => Mark.Skipped, _ => Mark.Waiting,
    };

    static IReadOnlyList<PairRecord> Pairs(RestoreJournal journal)
    {
        if (journal.Meta(FinishMyMove.PairsMeta) is not { } json) return [];
        try { return ItemJson.Read<List<PairRecord>>(json); }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
