using System.Windows;
using System.Windows.Shell;
using PCPorter.App.Move;

namespace PCPorter.App.Infrastructure;

/// <summary>
/// The progress of a move wizard's run on PCPorter's taskbar button (plan 11), so it can be followed with the window
/// minimised: <see cref="MoveRules.Taskbar"/> decides, this only sets it on the window that holds <paramref name="inWindow"/>.
/// </summary>
public static class TaskbarProgress
{
    public static void Set(DependencyObject inWindow, MoveActivity activity, double? percent = null)
    {
        if (Window.GetWindow(inWindow) is not { } window) return;
        var (state, value) = MoveRules.Taskbar(activity, percent);
        var info = window.TaskbarItemInfo ??= new TaskbarItemInfo();
        info.ProgressState = state;
        info.ProgressValue = value;
    }
}
