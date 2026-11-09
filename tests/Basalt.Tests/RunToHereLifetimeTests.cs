using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Basalt.Core.Services;
using Basalt.Shell;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

public sealed class RunToHereLifetimeTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealTargetStopBeforeDispatchReturnsRemovesTemporaryBreakpoint(bool whileInstalling)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var directory = Directory.CreateTempSubdirectory("basalt-run-here-real-").FullName;
        HeldDebuggerResponseConnection? connection = null;
        try
        {
            var (source, assembly) = await BuildProbeAsync(directory);
            using var host = new TestWindow();
            var debug = (DebugSession)typeof(MainWindow)
                .GetField("_debug", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host.Window)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var initial = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var targetLine = whileInstalling ? 7 : 4;
            debug.Paused += (_, frame) =>
            {
                if (frame.Line == 3) initial.TrySetResult(frame);
                if (frame.Line == targetLine) target.TrySetResult(frame);
            };
            await debug.ToggleBreakpointAsync(source, 3, timeout.Token);
            var service = new NetCoreDebugService(() => connection = new HeldDebuggerResponseConnection(adapter!));
            try
            {
                await debug.StartWithAsync(service, assembly, directory, timeout.Token);
                await initial.Task.WaitAsync(timeout.Token);
                Assert.NotNull(connection);
                if (whileInstalling) await debug.ContinueAsync(timeout.Token);
                connection.HoldCommand = whileInstalling ? "setBreakpoints" : "continue";
                var command = (Task)typeof(MainWindow).GetMethod("RunToLineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(host.Window, [source, targetLine])!;
                try
                {
                    await connection.HeldResponse.Task.WaitAsync(timeout.Token);
                    if (whileInstalling) await File.WriteAllTextAsync(Path.Combine(directory, "allow-next"), "");
                    await target.Task.WaitAsync(timeout.Token);
                    Assert.False(command.IsCompleted);
                    Assert.DoesNotContain(debug.BreakpointsIn(source), breakpoint => breakpoint.Line == targetLine);
                    Assert.Contains(debug.BreakpointsIn(source), breakpoint => breakpoint.Line == 3);
                }
                finally
                {
                    connection.Release();
                    await command.WaitAsync(timeout.Token);
                }
            }
            finally { await debug.StopAsync(); }
        }
        finally
        {
            connection?.Release();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(string Source, string Assembly)> BuildProbeAsync(string directory)
    {
        var project = Path.Combine(directory, "Probe.vbproj");
        var source = Path.Combine(directory, "Program.vb");
        var config = Path.Combine(directory, "NuGet.Config");
        await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace><DebugType>portable</DebugType></PropertyGroup></Project>");
        await File.WriteAllTextAsync(source, "Module Program\n    Sub Main()\n        Dim value As Integer = 1\n        While Not IO.File.Exists(\"allow-next\")\n            Threading.Thread.Sleep(10)\n        End While\n        Console.WriteLine(value)\n        Threading.Thread.Sleep(10000)\n    End Sub\nEnd Module\n");
        await File.WriteAllTextAsync(config, "<configuration><packageSources><clear /></packageSources></configuration>");
        await RunDotnetAsync(directory, ["restore", project, "--configfile", config, "--packages", Path.Combine(directory, "packages"), "-noAutoResponse", "-p:NuGetAudit=false", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"]);
        await RunDotnetAsync(directory, ["build", project, "--no-restore", "-noAutoResponse", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"]);
        return (source, Path.Combine(directory, "bin", "Debug", "net10.0", "Probe.dll"));
    }

    private static async Task RunDotnetAsync(string directory, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["NUGET_PACKAGES"] = Path.Combine(directory, "packages");
        start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(directory, "http-cache");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        await Task.WhenAll(output, errors);
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class HeldDebuggerResponseConnection : IDapConnection
    {
        private readonly DapClient _client;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HeldDebuggerResponseConnection(string adapter)
        {
            _client = new DapClient(adapter);
            _client.EventReceived += (_, value) => EventReceived?.Invoke(this, value);
            _client.Exited += (_, value) => Exited?.Invoke(this, value);
        }
        public string? HoldCommand { get; set; }
        public bool IsRunning => _client.IsRunning;
        public TaskCompletionSource HeldResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<DapEvent>? EventReceived;
        public event EventHandler<int>? Exited;
        public async Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, CancellationToken ct = default)
        {
            var response = await _client.SendAsync(command, arguments, ct);
            if (command == HoldCommand)
            {
                HoldCommand = null;
                HeldResponse.TrySetResult();
                await _release.Task.WaitAsync(ct);
            }
            return response;
        }
        public void Send(string command, JsonObject? arguments = null) => _client.Send(command, arguments);
        public void Release() => _release.TrySetResult();
        public void Dispose() => _client.Dispose();
    }
}
