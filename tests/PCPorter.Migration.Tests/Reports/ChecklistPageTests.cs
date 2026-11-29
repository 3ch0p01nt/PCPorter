using System.Text.RegularExpressions;
using PCPorter.Migration.Items;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.3: CHECKLIST.html, static (works without script and on paper), one tick box per step of the backup's
/// checklist, Windows settings as ms-settings: deep links (anything else as text), and one small script allowed by its
/// hash that remembers the ticks in the browser. Written into the backup folder (the manual path) and into the restore
/// run's folder.
/// </summary>
public sealed class ChecklistPageTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Fact]
    public void CHECKLIST_html_matches_the_golden_file_has_a_box_per_step_and_deep_links_only_to_Windows_settings()
    {
        _f.BackUp();
        var html = File.ReadAllText(Path.Combine(_f.Backup, MoveFiles.Checklist));
        MovePageRules.Dump(MoveFiles.Checklist, html);
        MovePageRules.AssertHolds(html);
        ChecklistPayload checklist;
        using (var reader = new FolderBackupReader(_f.Backup))
            checklist = ItemJson.Read<ChecklistPayload>(reader.Payload(ChecklistItem.ItemId, ChecklistItem.PayloadKey)!);

        Assert.Equal(checklist.Entries.Count, Regex.Matches(html, "<input type=\"checkbox\" data-step=\"[0-9a-f]{16}\"").Count);
        Assert.Contains("<a href=\"ms-settings:yourinfo\">Open the setting</a>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"ms-settings:defaultapps\">", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https:", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"url\">https://aka.ms/myrecoverykey</span>", html, StringComparison.Ordinal);       // shown, not a link
        Assert.Contains("<script>" + ChecklistPage.Script + "</script>", html, StringComparison.Ordinal);
        Assert.Contains("script-src " + PCPorter.Reports.ReportKit.ScriptHash(ChecklistPage.Script), html, StringComparison.Ordinal);
        Assert.Matches("<main id=\"main\" data-page=\"[0-9a-f]{16}\">", html);
        Golden.Check("checklist-page.txt", MovePageRules.Extract(html, _f.Scrub));

        // The restore run's folder gets the same page.
        var (run, _) = _f.Restore(new FakeTargetSystem(MoveFixture.Me));
        Assert.Equal(html, File.ReadAllText(Path.Combine(_f.Paths.RunFolder(run.RunId), MoveFiles.Checklist)));
    }

    [Fact]
    public void Values_from_the_old_PC_are_encoded_and_never_become_links()
    {
        var payload = new ChecklistPayload(true,
        [
            new ChecklistEntry("apps/app-x", "apps", "Install <img src=x onerror=alert(1)>", "Get it from \"evil\" & co", "javascript:alert(1)"),
            new ChecklistEntry("apps/app-y", "apps", "Install Y", "From the maker.", "ms-settings:x\" onclick=\"alert(1)"),
            new ChecklistEntry("licences/seat-z", "licences", "Z", "Password: " + OldPcDrive.Canary + " was here", "https://example.com/z"),
        ]);
        var html = ChecklistPage.RenderChecklist(payload, "backup-1");
        MovePageRules.AssertHolds(html);
        Assert.Contains("Install &lt;img", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"javascript", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"ms-settings:x", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https:", html, StringComparison.Ordinal);
    }
}
