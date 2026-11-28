using System.Windows;
using System.Windows.Controls;
using PCPorter.Collectors.Offline;
using PCPorter.Core;
using PCPorter.Core.Config;
using PCPorter.Core.Security;

namespace PCPorter.App.Views;

/// <summary>
/// "This PC" or "Another PC's drive", with the list of connected drives that hold another Windows, Refresh and the hint
/// under it (shared by the Health and security and Web history pages). The search runs off the UI thread.
/// </summary>
public partial class OldDrivePicker : UserControl
{
    readonly bool _elevated = AppInfo.IsElevated;
    bool _seen;                                     // the page is cached for the session: Loaded fires on every visit

    public OldDrivePicker()
    {
        InitializeComponent();
        Drives.SelectionChanged += (_, _) => UpdateDriveHint();
        ThisPc.Checked += (_, _) => SourceChanged?.Invoke(this, EventArgs.Empty);
        OtherDrive.Checked += (_, _) => SourceChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>"This PC" or "Another PC's drive" was picked.</summary>
    public event EventHandler? SourceChanged;

    /// <summary>True when "Another PC's drive" is picked.</summary>
    public bool IsOtherDrive => OtherDrive.IsChecked == true;

    /// <summary>The drive picked in the list (also when "This PC" is picked; check <see cref="IsOtherDrive"/>).</summary>
    public DriveChoice? Picked => Drives.SelectedItem as DriveChoice;

    /// <summary>
    /// The first time the page is shown: look for drives, then pick the remembered drive again when it is still there
    /// and <paramref name="idle"/> (no job is running).
    /// </summary>
    public async Task FirstLoadAsync(PageMemory memory, Func<bool> idle)
    {
        if (_seen) return;
        _seen = true;
        await RefreshDrives();
        if (memory.Source == PageMemory.OtherDrive && idle()
            && Drives.ItemsSource is List<DriveChoice> found && found.FirstOrDefault(c => c.Usable && c.Root == memory.DriveRoot) is { } drive)
        { Drives.SelectedItem = drive; OtherDrive.IsChecked = true; }
    }

    /// <summary>Looks for other Windows drives off the UI thread (a sleeping USB disk can take seconds to answer).</summary>
    async Task RefreshDrives()
    {
        DriveHint.Text = "Looking for drives...";
        var candidates = await Task.Run(OldDrives.Find);
        Drives.ItemsSource = candidates;
        Drives.SelectedItem = candidates.FirstOrDefault(c => c.Usable);
        UpdateDriveHint();
    }

    /// <summary>What was found, with the picked drive's warning (not shut down cleanly) first.</summary>
    void UpdateDriveHint()
    {
        if (Drives.ItemsSource is List<DriveChoice> found) DriveHint.Text = OldDrives.Hint(found, _elevated, Picked);
    }

    async void RefreshDrives_Click(object sender, RoutedEventArgs e) => await RefreshDrives();
}
