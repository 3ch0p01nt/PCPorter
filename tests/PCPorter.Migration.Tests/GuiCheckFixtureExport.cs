using PCPorter.TestKit;

namespace PCPorter.Migration.Tests;

/// <summary>
/// The fake old PC drive for the GUI check's Move section (scripts/regress/gui-check.ps1 -Only Move, task 6.2): written to
/// &lt;PCPORTER_MOVE_FIXTURE_OUT&gt;\oldpc only when that variable names a folder in %TEMP%; otherwise nothing happens.
/// Without the backup edge cases: their sparse file of over 4 GB stays a smoke step (lessons, Phase 5 harness).
/// </summary>
public sealed class GuiCheckFixtureExport
{
    [Fact]
    public void Export_move_fixture_for_the_gui_check()
    {
        var target = Environment.GetEnvironmentVariable("PCPORTER_MOVE_FIXTURE_OUT");
        if (string.IsNullOrWhiteSpace(target)) return;
        var full = Path.GetFullPath(target);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase);       // temp only, never the repo or OneDrive
        var oldPc = Path.Combine(full, "oldpc");
        if (Directory.Exists(oldPc)) Directory.Delete(oldPc, true);

        using var drive = OldPcDrive.Create();
        drive.AddSettings();
        drive.AddSecrets();
        drive.AddAppData();
        Copy(new DirectoryInfo(drive.Root), Directory.CreateDirectory(oldPc));
        // A program in Downloads: kept out by the quarantine, so Backup.html lists it (by the old PC's path, C:\Users\bob\...).
        var downloads = Directory.CreateDirectory(Path.Combine(oldPc, "Users", "bob", "Downloads"));
        File.WriteAllBytes(Path.Combine(downloads.FullName, "setup.exe"), [0x4D, 0x5A, 0x90, 0x00, 0x03]);
        Assert.True(File.Exists(Path.Combine(oldPc, "Windows", "System32", "config", "SOFTWARE")));
    }

    /// <summary>Folders and files only (links are not followed); last-write times kept.</summary>
    static void Copy(DirectoryInfo from, DirectoryInfo to)
    {
        foreach (var dir in from.EnumerateDirectories())
            if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) Copy(dir, to.CreateSubdirectory(dir.Name));
        foreach (var file in from.EnumerateFiles())
            if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint)) file.CopyTo(Path.Combine(to.FullName, file.Name));
    }
}
