using System.Windows.Shell;
using PCPorter.App.Infrastructure;
using PCPorter.App.Move;

namespace PCPorter.App.Tests;

/// <summary>
/// Task 6.5, accessibility: what Narrator hears of a run (milestones, not every line), the taskbar button's progress,
/// and the sign-in task's start handing its run to a PCPorter already open.
/// </summary>
public class MoveAccessibilityTests
{
    [Fact]
    public void A_milestone_is_announced_once_when_it_is_passed_and_the_highest_one_wins_after_a_jump()
    {
        Assert.Null(MoveRules.Milestone(null, 10));
        Assert.Equal(25, MoveRules.Milestone(10, 25));
        Assert.Null(MoveRules.Milestone(25, 30));                     // already said
        Assert.Equal(50, MoveRules.Milestone(30, 51));
        Assert.Equal(75, MoveRules.Milestone(10, 90));                // a jump says the last one only
        Assert.Null(MoveRules.Milestone(80, 100));
        Assert.Equal(25, MoveRules.Milestone(null, 25));
        Assert.Equal("50% backed up, about 3 minutes left.", MoveRules.BackupMilestone(50, TimeSpan.FromMinutes(2.5)));
        Assert.Equal("25% backed up.", MoveRules.BackupMilestone(25, null));
        Assert.Equal(50, MoveRules.RestorePercent(5, 10));
        Assert.Null(MoveRules.RestorePercent(5, 0));
    }

    [Fact]
    public void The_taskbar_shows_the_run_paused_blocked_or_nothing()
    {
        Assert.Equal((TaskbarItemProgressState.None, 0d), MoveRules.Taskbar(MoveActivity.Idle, 40));
        Assert.Equal((TaskbarItemProgressState.Normal, 0.4), MoveRules.Taskbar(MoveActivity.Running, 40));
        Assert.Equal((TaskbarItemProgressState.Indeterminate, 0d), MoveRules.Taskbar(MoveActivity.Running, null));
        Assert.Equal((TaskbarItemProgressState.Paused, 0.4), MoveRules.Taskbar(MoveActivity.Paused, 40));
        Assert.Equal((TaskbarItemProgressState.Error, 0.4), MoveRules.Taskbar(MoveActivity.Blocked, 40));
        Assert.Equal((TaskbarItemProgressState.Normal, 1d), MoveRules.Taskbar(MoveActivity.Running, 140));
    }

    [Fact]
    public void A_resume_request_is_only_a_run_id()
    {
        const string run = "20261128T101500Z_3fa2c1";
        Assert.Equal(run, ResumeRequest.RunOf(ResumeRequest.Of(run)));
        Assert.Null(ResumeRequest.RunOf("resume ..\\..\\x"));
        Assert.Null(ResumeRequest.RunOf("RESUME " + run));
        Assert.Null(ResumeRequest.RunOf(run));
        Assert.Null(ResumeRequest.RunOf("resume " + run + " && calc"));
    }

    [Fact]
    public void A_later_start_hands_its_request_to_the_first_and_the_request_is_read_once()
    {
        var name = "PCPorterTest-" + Guid.NewGuid().ToString("N");
        var mailbox = Directory.CreateTempSubdirectory("pcporter-mailbox").FullName;
        try
        {
            var got = new System.Collections.Concurrent.BlockingCollection<string?>();
            using var first = SingleInstance.TryClaim(r => got.Add(r), name, null, mailbox);
            Assert.NotNull(first);

            Assert.Null(SingleInstance.TryClaim(_ => Assert.Fail("the second start must not listen"), name, "resume 20261128T101500Z_3fa2c1", mailbox));
            Assert.True(got.TryTake(out var request, TimeSpan.FromSeconds(5)), "the first instance was not woken");
            Assert.Equal("resume 20261128T101500Z_3fa2c1", request);
            Assert.Empty(Directory.GetFiles(mailbox));                                // read once: deleted

            // A plain second start (no request) only brings the window forward.
            Assert.Null(SingleInstance.TryClaim(_ => { }, name, null, mailbox));
            Assert.True(got.TryTake(out var none, TimeSpan.FromSeconds(5)));
            Assert.Null(none);
        }
        finally { Directory.Delete(mailbox, recursive: true); }
    }

    [Fact]
    public void A_request_left_while_no_PCPorter_listened_is_dropped_by_the_next_first_start()
    {
        var name = "PCPorterTest-" + Guid.NewGuid().ToString("N");
        var mailbox = Directory.CreateTempSubdirectory("pcporter-mailbox").FullName;
        try
        {
            File.WriteAllText(Path.Combine(mailbox, name + ".request"), "resume 20261128T101500Z_3fa2c1");
            using var first = SingleInstance.TryClaim(_ => { }, name, null, mailbox);
            Assert.NotNull(first);
            Assert.Empty(Directory.GetFiles(mailbox));
        }
        finally { Directory.Delete(mailbox, recursive: true); }
    }
}
