using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Tests.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.2: Migration.html in the restore run's folder, from the run's journal: per item done, skipped or failed with
/// the reason and what to do, who went where, the restore point and pre-scan, Retry and Undo, links to the checklist
/// and the before-you-wipe list. Golden text of the fixture's restore into the fake new PC; a failed step is on the To
/// do list with Retry; an undone run says so.
/// </summary>
public sealed class MigrationReportTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Fact]
    public void The_restore_writes_Migration_html_whose_text_matches_the_golden_file_and_follows_the_page_rules()
    {
        _f.BackUp();
        var (run, _) = _f.Restore(new FakeTargetSystem(MoveFixture.Me));
        Assert.Empty(run.Pages!.Problems);
        var html = File.ReadAllText(Path.Combine(_f.Paths.RunFolder(run.RunId), MoveFiles.Migration));
        MovePageRules.Dump(MoveFiles.Migration, html);
        MovePageRules.AssertHolds(html);
        var text = MovePageRules.Extract(html, _f.Scrub);
        Assert.Contains($"{MovePageRules.N(run.Done)} steps done", text, StringComparison.Ordinal);
        Assert.Contains("Delete the secrets folder from the backup drive", text, StringComparison.Ordinal);
        Golden.Check("migration-report.txt", text);
    }

    sealed class Fails : IRestoreItem
    {
        public string Id => "apps";
        public RestorePhase Phase => RestorePhase.Apps;
        public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct) =>
            [new RestoreAction(Id, "winget:Maker.Editor", "Editor", "{}"), new RestoreAction(Id, "winget:Maker.Viewer", "Viewer", "{}")];
        public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct) =>
            action.Label == "Editor" ? ActionResult.Failed("winget could not reach the internet.") : ActionResult.Done(new UndoRecord(Id, action.Key, "{}"));
        public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }
    }

    [Fact]
    public void A_failed_step_is_on_the_to_do_list_with_Retry_and_an_undone_run_says_so()
    {
        var backup = new FakeBackupReader().AddUser("S-1-5-21-9-9-9-1001", "bob");
        var target = new FakeTargetSystem(MoveFixture.Me);
        var context = new RestoreContext(backup, target) { Pairs = UserPairing.Default(backup, MoveFixture.Accounts, target) };
        var item = new Fails();
        var run = new RestoreRun(new RestoreRunOptions
        {
            Context = context, Items = [item], Selected = item.Preview(context, default), Paths = _f.Paths, WriterPrivilege = () => new GateFourTests.NoPrivilege(),
        }).Run();
        var page = Path.Combine(_f.Paths.RunFolder(run.RunId), MoveFiles.Migration);
        var text = MovePageRules.Extract(File.ReadAllText(page), _f.Scrub);
        Assert.Contains("Restored, with some problems", text, StringComparison.Ordinal);
        Assert.Contains("[Failed] Apps: Editor: winget could not reach the internet.", text, StringComparison.Ordinal);
        Assert.Contains("Retry failed", text, StringComparison.Ordinal);
        Assert.Contains("[Done] Viewer", text, StringComparison.Ordinal);
        Assert.Contains("bob | Into an account of this PC", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Delete the secrets folder", text, StringComparison.Ordinal);       // this backup kept none

        var undo = RestoreRuns.Undo(_f.Paths, run.RunId, target, new UndoServices { Items = [item], Context = context });
        Assert.True(undo.Complete, string.Join("; ", undo.Failures));
        var after = File.ReadAllText(page);
        MovePageRules.AssertHolds(after);
        Assert.Contains("This restore was undone", MovePageRules.Extract(after, _f.Scrub), StringComparison.Ordinal);
    }
}
