using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using PCPorter.Core.Drives;
using PCPorter.Core.IO;

namespace PCPorter.App.Views;

/// <summary>
/// A page's "Save the ... to" row, shared by the job pages: the folder box (remembered folder, else the best drive), Browse,
/// the list of drives found (picking one fills the box; hidden when none) and the warning shown while the box points at
/// this PC's own drive. Call <see cref="AttachAsync"/> once from the page's constructor.
/// </summary>
public partial class SaveFolderPicker : UserControl
{
    string _what = "report";

    public SaveFolderPicker()
    {
        InitializeComponent();
        What = _what;
    }

    /// <summary>What is saved ("report", "results"): used in the heading, the Browse dialog and the names Narrator reads.</summary>
    public string What
    {
        get => _what;
        set
        {
            _what = value;
            Heading.Text = $"Save the {value} to";
            AutomationProperties.SetName(OutFolder, $"Folder to save the {value} in");
            AutomationProperties.SetName(BrowseButton, $"Browse for the folder to save the {value} in");
            AutomationProperties.SetHelpText(BrowseButton, $"Pick the folder for the {value}, ideally on your backup drive");
            AutomationProperties.SetName(FoundDrives, $"Drives found to save the {value} on");
        }
    }

    /// <summary>The folder in the box, trimmed.</summary>
    public string Folder => OutFolder.Text.Trim();

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = $"Where should the {_what} be saved?", InitialDirectory = Directory.Exists(OutFolder.Text) ? OutFolder.Text : null };
        if (dlg.ShowDialog() == true) OutFolder.Text = dlg.FolderName;
    }

    /// <summary>Fills the box (<paramref name="remembered"/>, else the best drive) and the list of drives found, without blocking the window.</summary>
    public async Task AttachAsync(string? remembered)
    {
        var system = SaveDrives.SystemRoot;
        SystemDriveWarningText.Text = SaveDrives.SystemDriveWarning;
        void Update()
        {
            SystemDriveWarning.Visibility = SaveDrives.IsOnSystemDrive(OutFolder.Text, system, FileIdentity.DosDeviceTarget) ? Visibility.Visible : Visibility.Collapsed;
            var match = (FoundDrives.ItemsSource as List<SaveDrive>)?.FirstOrDefault(d => string.Equals(d.Root, OutFolder.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(FoundDrives.SelectedItem, match)) FoundDrives.SelectedItem = match;
        }
        OutFolder.TextChanged += (_, _) => Update();
        FoundDrives.SelectionChanged += (_, _) => { if (FoundDrives.SelectedItem is SaveDrive d && !string.Equals(OutFolder.Text.Trim(), d.Root, StringComparison.OrdinalIgnoreCase)) OutFolder.Text = d.Root; };
        SaveDrivesRow.Visibility = Visibility.Collapsed;

        List<SaveDrive> found;
        if (string.IsNullOrWhiteSpace(remembered)) found = await SuggestSaveFolderAsync(() => OutFolder.Text, s => OutFolder.Text = s);
        else { OutFolder.Text = remembered; found = await Task.Run(SaveDrives.Find); }
        FoundDrives.ItemsSource = found;
        SaveDrivesRow.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Update();
    }

    /// <summary>
    /// Fills a save-folder box without blocking the window: <see cref="SaveDrives.DefaultSaveFolder"/> at once, then the
    /// best drive when found, unless the person has changed the box in the meantime. Returns every drive found, best first.
    /// </summary>
    public static async Task<List<SaveDrive>> SuggestSaveFolderAsync(Func<string> get, Action<string> set, Func<List<SaveDrive>>? find = null)
    {
        set(SaveDrives.DefaultSaveFolder);
        var found = await Task.Run(find ?? SaveDrives.Find);
        if (get() == SaveDrives.DefaultSaveFolder && found.Count > 0) set(found[0].Root);
        return found;
    }
}
