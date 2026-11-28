using System.Reflection;
using System.Security.Principal;

namespace PCPorter.Core.Tests;

public class AppInfoTests
{
    [Fact]
    public void The_version_is_the_stamped_build_version_every_assembly_carries()
    {
        Assert.StartsWith("0.", AppInfo.Version);
        // Reports, the app and the CLI read this one value; it must match what each assembly was stamped with.
        Assert.Equal(typeof(AppInfoTests).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion, AppInfo.Version);
    }

    [Fact]
    public void Elevation_matches_the_process_token()
    {
        using var id = WindowsIdentity.GetCurrent();
        Assert.Equal(new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator), AppInfo.IsElevated);
    }
}
