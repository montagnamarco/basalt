using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class DebugAdapterAvailabilityTests
{
    [Fact]
    public void ContinuousIntegrationHasARealDebugger()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")),
            "The debugger is optional on a developer machine.");

        Assert.True(DebugAdapterLocator.Find() is not null,
            "CI must install netcoredbg so the real debugger tests cannot silently skip.");
    }
}
