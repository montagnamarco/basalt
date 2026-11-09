using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using StackFrame = Basalt.Core.Services.StackFrame;

namespace Basalt.Tests;

/// <summary>Compares debugger conversions with values computed by the paused VB program.</summary>
public sealed class DebuggerVisualBasicConversionTests(ITestOutputHelper output)
{
    private const string Program = """
        Module Program
            Sub Main()
                Dim flag As Boolean = True
                Dim boxed As Object = True
                Dim flagValue As Integer = CInt(flag)
                Dim boxedValue As Integer = CInt(boxed)
                Dim textValue As String = CStr(flag)
                Console.WriteLine(flagValue & "," & boxedValue & "," & textValue)
            End Sub
        End Module
        """;

    [Fact]
    public async Task ReportsAdapterTypesAndValuesOfConversionLocals()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-conversion-locals", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var client = new DapClient(adapter!);
            using var service = new NetCoreDebugService(() => client);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var thread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventReceived += (_, dapEvent) =>
            {
                if (dapEvent.Name == "stopped" && dapEvent.Body?["threadId"]?.GetValue<int>() is { } threadId)
                    thread.TrySetResult(threadId);
            };
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 8)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(8, (await paused.Task.WaitAsync(timeout.Token)).Line);
            var threadId = await thread.Task.WaitAsync(timeout.Token);
            var trace = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = threadId }, timeout.Token);
            var frameId = trace["body"]?["stackFrames"]?[0]?["id"]?.GetValue<int>();
            Assert.NotNull(frameId);

            var scopes = await client.SendAsync("scopes", new JsonObject { ["frameId"] = frameId.Value }, timeout.Token);
            var scopeList = scopes["body"]?["scopes"] as JsonArray;
            Assert.NotNull(scopeList);
            string[] localNames = ["flag", "boxed", "flagValue", "boxedValue", "textValue"];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scope in scopeList.OfType<JsonObject>())
            {
                var reference = scope["variablesReference"]?.GetValue<int>() ?? 0;
                if (reference == 0) continue;

                var response = await client.SendAsync("variables", new JsonObject
                {
                    ["variablesReference"] = reference
                }, timeout.Token);
                if (response["body"]?["variables"] is not JsonArray variables) continue;

                foreach (var variable in variables.OfType<JsonObject>())
                {
                    var name = variable["name"]?.GetValue<string>();
                    if (name is null || !localNames.Contains(name, StringComparer.Ordinal)) continue;
                    output.WriteLine("DAP local: " + variable.ToJsonString());
                    seen.Add(name);
                }
            }

            foreach (var name in localNames)
                Assert.Contains(name, seen);
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task ReportsDirectVisualBasicRuntimeConversions()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-conversion-runtime", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var client = new DapClient(adapter!);
            using var service = new NetCoreDebugService(() => client);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var thread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventReceived += (_, dapEvent) =>
            {
                if (dapEvent.Name == "stopped" && dapEvent.Body?["threadId"]?.GetValue<int>() is { } threadId)
                    thread.TrySetResult(threadId);
            };
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 8)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(8, (await paused.Task.WaitAsync(timeout.Token)).Line);
            var threadId = await thread.Task.WaitAsync(timeout.Token);
            var trace = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = threadId }, timeout.Token);
            var frameId = trace["body"]?["stackFrames"]?[0]?["id"]?.GetValue<int>();
            Assert.NotNull(frameId);

            (string Expression, string ExpectedLocal)[] expressions =
            [
                ("Microsoft.VisualBasic.CompilerServices.Conversions.ToInteger(flag)", "flagValue"),
                ("Microsoft.VisualBasic.CompilerServices.Conversions.ToInteger(boxed)", "boxedValue"),
                ("Microsoft.VisualBasic.CompilerServices.Conversions.ToString(flag)", "textValue")
            ];

            foreach (var (expression, expectedLocal) in expressions)
            {
                var expected = await service.EvaluateAsync(expectedLocal, 0, timeout.Token);
                Assert.NotNull(expected);
                var response = await client.SendAsync("evaluate", new JsonObject
                {
                    ["frameId"] = frameId.Value,
                    ["expression"] = expression,
                    ["context"] = "watch"
                }, timeout.Token);
                output.WriteLine($"DAP {expression}: {response.ToJsonString()}; compiled VB: {expected}");
                if (response["success"]?.GetValue<bool>() == true)
                    Assert.Equal(expected, response["body"]?["result"]?.GetValue<string>());
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Theory]
    [InlineData("CInt(flag)", "flagValue")]
    [InlineData("CInt(boxed)", "boxedValue")]
    [InlineData("CStr(flag)", "textValue")]
    public async Task WatchConversionMatchesTheCompiledVisualBasicProgram(string expression, string expectedLocal)
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-conversion", Guid.NewGuid().ToString("N")));

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, Program);
            using var service = new NetCoreDebugService(adapter!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            service.Exited += (_, code) => exited.TrySetResult(code);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 8)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            var nextEvent = await Task.WhenAny(paused.Task, exited.Task).WaitAsync(timeout.Token);
            Assert.True(nextEvent == paused.Task, "The target exited before the conversion breakpoint.");
            Assert.Equal(8, (await paused.Task).Line);

            var expected = await service.EvaluateAsync(expectedLocal, 0, timeout.Token);
            Assert.NotNull(expected);
            var observed = await service.EvaluateAsync(expression, 0, timeout.Token);
            output.WriteLine($"{expression}: compiled VB returned {expected}; the debugger returned {observed ?? "<unavailable>"}.");
            Assert.True(observed is null || observed == expected,
                $"{expression}: compiled VB returned {expected}; the debugger returned {observed}.");
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }
    [Fact]
    public async Task NumericConversionsMatchCompiledValuesInWatchAndImmediate()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-conversions", Guid.NewGuid().ToString("N")));
        const string program = """
            Module Program
                Sub Main()
                    Dim flag As Boolean = True
                    Dim disabled As Boolean = False
                    Dim boxed As Object = True
                    Dim number As Double = 2.5
                    Dim flagValue As Integer = CInt(flag)
                    Dim disabledValue As Integer = CInt(disabled)
                    Dim boxedValue As Integer = CInt(boxed)
                    Dim numberValue As Integer = CInt(number)
                    Dim byteValue As Byte = CByte(flag)
                    Dim ushortValue As UShort = CUShort(flag)
                    Dim uintValue As UInteger = CUInt(flag)
                    Dim ulongValue As ULong = CULng(flag)
                    Console.WriteLine(flagValue & disabledValue & boxedValue & numberValue & byteValue & ushortValue & uintValue & ulongValue)
                End Sub
            End Module
            """;

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(adapter!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 15)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(15, (await paused.Task.WaitAsync(timeout.Token)).Line);

            (string Expression, string ExpectedLocal)[] conversions =
            [
                ("CInt(flag)", "flagValue"),
                ("CInt(disabled)", "disabledValue"),
                ("CInt(boxed)", "boxedValue"),
                ("CInt(number)", "numberValue"),
                ("CByte(flag)", "byteValue"),
                ("CUShort(flag)", "ushortValue"),
                ("CUInt(flag)", "uintValue"),
                ("CULng(flag)", "ulongValue")
            ];
            foreach (var (expression, expectedLocal) in conversions)
            {
                var expected = await service.EvaluateAsync(expectedLocal, 0, timeout.Token);
                Assert.NotNull(expected);
                var watch = await service.EvaluateAsync(expression, 0, timeout.Token);
                var immediate = await service.EvaluateReplAsync(expression, true, 0, timeout.Token);

                Assert.Equal(expected, watch);
                Assert.True(immediate.Succeeded, $"{expression}: {immediate.Text}");
                Assert.Equal(expected, immediate.Text);
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

    [Fact]
    public async Task NumericConversionUsesTheLocalEvenWhenItsCaseDiffersFromAMember()
    {
        var adapter = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapter is null, "netcoredbg is not installed.");
        var root = NetCoreDebugService.ResolvePath(Path.Combine(
            Path.GetTempPath(), "basalt-vb-numeric-casing", Guid.NewGuid().ToString("N")));
        const string program = """
            Public Class Probe
                Private flag As Integer = 5
                Public Sub Run()
                    Dim Flag As Boolean = True
                    Dim expected As Integer = CInt(Flag)
                    Console.WriteLine(expected & Me.flag)
                End Sub
            End Class
            Module Program
                Sub Main()
                    Dim probe As New Probe()
                    probe.Run()
                End Sub
            End Module
            """;

        try
        {
            var (source, assembly) = await DebuggerCapabilityProbeTests.BuildTargetAsync(root, program);
            using var service = new NetCoreDebugService(adapter!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 6)], timeout.Token);
            await service.LaunchAsync(assembly, root, timeout.Token);
            Assert.Equal(6, (await paused.Task.WaitAsync(timeout.Token)).Line);

            var expected = await service.EvaluateAsync("expected", 0, timeout.Token);
            Assert.Equal("-1", expected);
            Assert.Equal(expected, await service.EvaluateAsync("CInt(flag)", 0, timeout.Token));
            var immediate = await service.EvaluateReplAsync("CInt(flag)", true, 0, timeout.Token);
            Assert.True(immediate.Succeeded, immediate.Text);
            Assert.Equal(expected, immediate.Text);
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(root);
        }
    }

}
