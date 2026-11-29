using System.Windows;
using System.Windows.Controls;
using PCPorter.App.Move;

namespace PCPorter.App.Views;

/// <summary>The backup wizard (task 6.2); a placeholder until then.</summary>
public partial class BackupWizard : UserControl
{
    public BackupWizard() => InitializeComponent();

    public MoveTools Tools { get; set; } = null!;
    public event EventHandler? Closed;
    public bool Busy => false;
    public void Begin(bool thisPc) { }
    void BackToMove_Click(object sender, RoutedEventArgs e) => Closed?.Invoke(this, EventArgs.Empty);
}
