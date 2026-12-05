using System.Diagnostics;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Measures VB watch expressions through the real adapter and service.</summary>
public sealed class DebuggerCapabilityProbeTests
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim total As Integer = 6
                Dim numbers As Integer() = {2, 4, 8}
                Dim name As String = "basalt"
                Console.WriteLine(total + numbers(0) + name.Length)
            End Sub
        End Module
        """;

    internal static async Task<(string Source, string Assembly)> BuildTargetAsync(
        string root, string program = Program, string framework = "net10.0")
    {
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "Probe.vbproj");
        var source = Path.Combine(root, "Program.vb");
        await File.WriteAllTextAsync(project, NetCoreDebugTargets.ExeProject.Replace(
            "<TargetFramework>net10.0</TargetFramework>", $"<TargetFramework>{framework}</TargetFramework>",
            StringComparison.Ordinal));
        await File.WriteAllTextAsync(source, program);

        using var build = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "build", project, "-c", "Debug", "--nologo", "-v", "q" },
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        var output = build.StandardOutput.ReadToEndAsync();
        var errors = build.StandardError.ReadToEndAsync();

        try
        {
            await build.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            build.Kill(entireProcessTree: true);
            await build.WaitForExitAsync();
            throw new TimeoutException("The capability target build exceeded 60 seconds.");
        }

        Assert.True(build.ExitCode == 0, "The capability target did not build:\n" + await output + await errors);
        return (source, Path.Combine(root, "bin", "Debug", framework, "Probe.dll"));
    }

    [Fact]
    public async Task EvaluatesRepresentativeVisualBasicWatchExpressions()
    {
        var adapterPath = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapterPath is null, "netcoredbg is not installed.");

        var root = NetCoreDebugService.ResolvePath(
            Path.Combine(Path.GetTempPath(), "basalt-capability-probe", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await BuildTargetAsync(root);
            using var service = new NetCoreDebugService(adapterPath!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);

            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)], timeout.Token);
            await service.LaunchAsync(assembly, root, ct: timeout.Token);
            var frame = await paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(6, frame.Line);

            (string Expression, string Expected)[] expressions =
            [
                ("total", "6"),
                ("total Mod 4", "2"),
                ("total <> 2", "True"),
                ("numbers(1) * 10", "40"),
                ("Not (total = 2)", "True"),
                ("total > 1 AndAlso total < 10", "True"),
                ("\"t=\" & total", "\"t=6\""),
                ("CStr(total)", "\"6\""),
                ("name.Length", "6")
            ];

            foreach (var (expression, expected) in expressions)
            {
                var actual = await service.EvaluateAsync(expression, 0, timeout.Token);
                Assert.True(actual == expected, $"{expression}: expected {expected}, observed {actual ?? "<unavailable>"}.");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
