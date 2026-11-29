using System.Text.RegularExpressions;
using PCPorter.Migration.Reports;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Reports;

/// <summary>
/// Task 5.6: BEFORE-YOU-WIPE.html in the restore run's folder: backup verified, restore checked, passkeys, seats,
/// BitLocker key, browser passwords, the secrets deleted, then how to reset the old PC with the SSD/HDD note. What
/// PCPorter can see is ticked and labelled Done; the rest is for the owner. Golden text after the fixture's restore.
/// </summary>
public sealed class BeforeYouWipeTests : IDisposable
{
    readonly MoveFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Fact]
    public void BEFORE_YOU_WIPE_html_after_the_fixture_restore_matches_the_golden_file()
    {
        _f.BackUp();
        var (run, _) = _f.Restore(new FakeTargetSystem(MoveFixture.Me));
        var html = File.ReadAllText(Path.Combine(_f.Paths.RunFolder(run.RunId), MoveFiles.BeforeYouWipe));
        MovePageRules.Dump(MoveFiles.BeforeYouWipe, html);
        MovePageRules.AssertHolds(html);
        var text = MovePageRules.Extract(html, _f.Scrub);
        Assert.Contains("Settings > System > Recovery > Reset this PC", text, StringComparison.Ordinal);
        Assert.Contains("SSD or hard disk?", text, StringComparison.Ordinal);
        Assert.Contains("[x] [Done] The backup is checked", text, StringComparison.Ordinal);                      // verified in full by the fixture's backup
        Assert.Contains("[ ] Everything you need is on the new PC", text, StringComparison.Ordinal);             // not checked yet: the owner's
        Assert.Contains("[x] [Done] Browser passwords are on the new PC", text, StringComparison.Ordinal);       // the guided imports were done
        Assert.Contains("[ ] The secrets folder is deleted from the backup drive", text, StringComparison.Ordinal);
        Golden.Check("before-you-wipe.txt", text);
    }

    [Fact]
    public void What_PCPorter_knows_is_ticked_and_the_rest_is_left_to_the_owner()
    {
        var all = new WipeFacts(BackupVerified: true, RestoreDone: true, Missing: 0, PasswordsImported: true, SecretsDeleted: true) { Seats = ["Adobe Photoshop: deactivate it on the old PC"], EncryptedFiles = true };
        var html = BeforeYouWipe.Render(all, "backup-1");
        MovePageRules.AssertHolds(html);
        Assert.Equal(4, Regex.Matches(html, "data-step=\"[0-9a-f]{16}\" checked>").Count);       // verified, restore checked, passwords, secrets deleted; none else
        Assert.Contains("Adobe Photoshop", html, StringComparison.Ordinal);
        Assert.Contains("EFS certificate", html, StringComparison.Ordinal);

        var none = BeforeYouWipe.Render(new WipeFacts(false, false, 3, false, false) { FromRunningPc = false }, "backup-1");
        MovePageRules.AssertHolds(none);
        Assert.DoesNotContain(" checked>", none, StringComparison.Ordinal);
        var text = MovePageRules.Extract(none);
        Assert.Contains("found 3 thing(s) missing", text, StringComparison.Ordinal);
        Assert.Contains("run Verify in PCPorter (or back up again)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("EFS", text, StringComparison.Ordinal);
    }
}
