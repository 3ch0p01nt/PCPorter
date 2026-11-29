using System.Reflection;

namespace PCPorter.Migration;

/// <summary>
/// True inside a test run (the test host or xunit is the entry assembly). Everything that would act on this PC for real
/// (its files and registry, restore points, scheduled tasks, PCPorter's admin folders) refuses to start then.
/// </summary>
static class TestHost
{
    public static bool Active { get; } =
        Assembly.GetEntryAssembly()?.GetName().Name is { } entry &&
        (entry.Equals("testhost", StringComparison.OrdinalIgnoreCase) || entry.StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
}
