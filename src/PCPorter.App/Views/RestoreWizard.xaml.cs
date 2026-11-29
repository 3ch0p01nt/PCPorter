using System.Windows;
using System.Windows.Controls;
using PCPorter.App.Move;

namespace PCPorter.App.Views;

/// <summary>The restore wizard (task 6.3); a placeholder until then.</summary>
public partial class RestoreWizard : UserControl
{
    public RestoreWizard() => InitializeComponent();

    public MoveTools Tools { get; set; } = null!;
    public event EventHandler? Closed;
    public bool Busy => false;
    public void Begin(bool finish, (RestoreFrom From, string Path)? source) { }
    public void ResumeAfterSignIn(string runId) { }
    void BackToMove_Click(object sender, RoutedEventArgs e) => Closed?.Invoke(this, EventArgs.Empty);
}
