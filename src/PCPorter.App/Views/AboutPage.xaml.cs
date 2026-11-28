using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCPorter.App.Infrastructure;
using PCPorter.Core;

namespace PCPorter.App.Views;

public partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
        VersionText.Text = $"Version {AppInfo.Version}  -  .NET {Environment.Version}";
    }

    void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Logging.Folder);
        CaseLinks.OpenFolder(Logging.Folder);   // %windir%\explorer.exe by full path, never a lookup in the current folder
    }
}
