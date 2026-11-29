using PCPorter.App.Move;
using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Tests;

/// <summary>Task 6.3: the review tree's three-state ticks, locked steps, sizes and conflicts; the restore's Pause and the guided steps' wait.</summary>
public sealed class ReviewTreeTests
{
    static ReviewEntry E(string key, bool on = true, bool locked = false, long bytes = 10, FileConflict c = FileConflict.None) =>
        new(key, key, on, locked, bytes, c, null, "{}");

    static IReadOnlyList<ReviewNode> Tree() => ReviewNode.Build(new RestoreReview(
    [
        new ReviewItem("files", "files",
        [
            new ReviewGroup("docs", "Documents", [E("a"), E("b", c: FileConflict.Different), E("c", on: false, c: FileConflict.Identical)]),
            new ReviewGroup("kept", "Kept out", [E("q", on: false, locked: true)]),
        ], null),
        new ReviewItem("checklist", "checklist", [new ReviewGroup("c", "Checklist", [E("x", on: false, locked: true, bytes: 0)])], null),
        new ReviewItem("settings", "settings", [], "backup.db could not be read"),
    ], [], null));

    [Fact]
    public void A_parent_shows_ticked_unticked_or_partly_from_the_steps_that_can_be_ticked()
    {
        var files = Tree()[0];
        var docs = files.Children[0];
        Assert.Null(docs.IsChecked);                         // a, b ticked; c (same file here) not
        Assert.Null(files.IsChecked);
        Assert.False(files.Children[1].IsChecked);           // only locked steps: shown unticked and locked
        Assert.True(files.Children[1].Locked);
        Assert.Contains("2 of 3 ticked", docs.Detail, StringComparison.Ordinal);
        Assert.Contains("both are kept", docs.Children[1].Detail, StringComparison.Ordinal);
        Assert.Contains("already on this PC", docs.Children[2].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Ticking_a_parent_ticks_every_step_under_it_except_locked_ones_and_the_parents_follow()
    {
        var tree = Tree();
        var files = tree[0];
        var docs = files.Children[0];
        files.IsChecked = true;
        Assert.All(docs.Children, c => Assert.True(c.IsChecked));
        Assert.False(files.Children[1].Children[0].IsChecked);          // the locked kept-out file stays as it was
        Assert.True(files.IsChecked);
        Assert.Contains("3 of 3 ticked", docs.Detail, StringComparison.Ordinal);

        docs.Children[0].IsChecked = false;
        Assert.Null(docs.IsChecked);
        Assert.Null(files.IsChecked);
        files.IsChecked = null;                                           // a click on a partly ticked box ticks all
        Assert.True(files.IsChecked);
        files.IsChecked = false;
        Assert.All(docs.Children, c => Assert.False(c.IsChecked));
        Assert.Empty(ReviewNode.Selected(tree));
    }

    [Fact]
    public void A_locked_step_cannot_be_ticked_and_is_never_selected()
    {
        var tree = Tree();
        var locked = tree[0].Children[1].Children[0];
        locked.IsChecked = true;
        Assert.False(locked.IsChecked);
        tree[1].IsChecked = true;                                          // the checklist: done by hand
        Assert.DoesNotContain(ReviewNode.Selected(tree), a => a.ItemId == "checklist" || a.Key == "q");
    }

    [Fact]
    public void The_selection_and_totals_are_the_ticked_steps_with_their_items()
    {
        var tree = Tree();
        var selected = ReviewNode.Selected(tree);
        Assert.Equal(["a", "b"], selected.Select(a => a.Key));
        Assert.All(selected, a => Assert.Equal("files", a.ItemId));
        Assert.Equal((2, 20L), ReviewNode.Totals(tree));
    }

    [Fact]
    public void An_item_whose_preview_failed_is_a_locked_line_with_the_reason()
    {
        var failed = Assert.Single(Tree(), n => n.ItemId == "settings");
        Assert.True(failed.Locked);
        Assert.Contains("could not be read", failed.Detail, StringComparison.Ordinal);
        Assert.Empty(failed.Children);
    }

    [Fact]
    public void Pause_waits_between_steps_until_Continue_or_Stop_and_Cancel_wakes_it()
    {
        var pause = new RestorePause();
        pause.RequestPause();
        Assert.True(pause.PauseRequested);
        pause.Paused += pause.Continue;
        Assert.True(pause.WaitToContinue(default));
        Assert.False(pause.PauseRequested);

        var stop = new RestorePause();
        stop.Paused += stop.Stop;
        Assert.False(stop.WaitToContinue(default));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.False(new RestorePause().WaitToContinue(cts.Token));
    }

    [Fact]
    public void A_guided_step_waits_for_Done_or_Skip_and_Cancel_ends_the_wait()
    {
        var gate = new GuidedStepGate();
        var step = new GuidedStep("Import your bookmarks", "Pick the file.", null);
        GuidedStep? seen = null;
        gate.Asked += s => { seen = s; Task.Run(() => { Thread.Sleep(100); gate.Answer(false); }); };
        Assert.False(gate.WaitUntilDone(step, default));
        Assert.Same(step, seen);

        var done = new GuidedStepGate();
        done.Asked += _ => done.Answer(true);
        Assert.True(done.WaitUntilDone(step, default));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.ThrowsAny<OperationCanceledException>(() => new GuidedStepGate().WaitUntilDone(step, cts.Token));
    }
}
