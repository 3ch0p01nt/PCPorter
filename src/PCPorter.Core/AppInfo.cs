using System.Reflection;
using System.Security.Principal;

namespace PCPorter.Core;

/// <summary>The one place that says which build this is and whether it runs as administrator.</summary>
public static class AppInfo
{
    /// <summary>The full stamped version (&lt;Version&gt;+&lt;commit date&gt;.&lt;hash&gt;, see Directory.Build.props), so a report says which build made it.</summary>
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    /// <summary>True when this process runs with administrator rights (an elevated token).</summary>
    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
