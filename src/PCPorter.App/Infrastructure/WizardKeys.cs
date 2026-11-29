using System.Windows.Controls;
using System.Windows.Input;
using PCPorter.App.Move;

namespace PCPorter.App.Infrastructure;

/// <summary>
/// The move wizards' keyboard (task 6.5): Tab moves through each step's controls and the Back/Next/Cancel buttons (focus
/// goes to Cancel while a step works and back to Next after it, see <see cref="LiveStatus.FocusForJob"/>), Alt+Left is
/// Back, and in a tree the arrow keys move between lines and Space ticks or unticks the line selected (its box need
/// not have the focus).
/// </summary>
public static class WizardKeys
{
    /// <summary>Alt+Left (WPF reports Alt combinations as <see cref="Key.System"/>).</summary>
    public static bool IsBack(KeyEventArgs e) => e.Key == Key.System && e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt;

    /// <summary>Space on a selected tree line flips its tick; true when it did (the caller recounts).</summary>
    public static bool ToggleSelected(TreeView tree, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is CheckBox) return false;
        if (tree.SelectedItem is not ReviewNode node || !node.Toggle()) return false;
        e.Handled = true;
        return true;
    }
}
