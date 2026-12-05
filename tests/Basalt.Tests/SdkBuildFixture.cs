using Basalt.Workspace;
using Basalt.Workspace.Immediate;

namespace Basalt.Tests;

internal static class SdkBuildFixture
{
    internal static async Task<string> PinAsync(string directory, int sdkMajor = 11)
    {
        var startInfo = DotnetProcess.CreateStartInfo(directory);
        startInfo.ArgumentList.Add("--list-sdks");
        var sdkList = await ChildProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(15));
        Assert.True(sdkList.ExitCode == 0, sdkList.Error);
        var sdk = sdkList.Output.Split('\n')
            .Select(line => line.Split(' ')[0])
            .LastOrDefault(version => version.StartsWith($"{sdkMajor}.0.", StringComparison.Ordinal) && !version.Contains('-'));
        Assert.SkipWhen(sdk is null, $"The .NET {sdkMajor} SDK is required for this fixture.");
        await File.WriteAllTextAsync(Path.Combine(directory, "global.json"), $$"""
            { "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }
            """);
        return sdk!;
    }
}
