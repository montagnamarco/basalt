using System.Text.Json.Nodes;
using Basalt.Core.Services;
using Basalt.Workspace;
using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class DebuggerSymbolLoadingTests
{
    [Fact]
    public async Task DownloadsSymbolsForAReferencedLibraryBeforeItsBreakpoint()
    {
        var adapterPath = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapterPath is null, "netcoredbg is not installed.");

        var root = NetCoreDebugService.ResolvePath(
            Directory.CreateTempSubdirectory("basalt-library-symbols-").FullName);
        try
        {
            var framework = $"net{Environment.Version.Major}.0";
            var library = Path.Combine(root, "Library");
            Directory.CreateDirectory(library);
            await File.WriteAllTextAsync(Path.Combine(library, "Library.vbproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{framework}</TargetFramework>
                    <RootNamespace></RootNamespace>
                  </PropertyGroup>
                </Project>
                """);
            var source = Path.Combine(library, "Calculator.vb");
            await File.WriteAllTextAsync(source, """
                Public Module Calculator
                    Public Function DoubleValue(value As Integer) As Integer
                        Return value * 2
                    End Function
                End Module
                """);
            var project = NetCoreDebugTargets.ExeProject.Replace("</Project>", """
                <ItemGroup>
                  <Compile Remove="Library/**/*.vb" />
                  <ProjectReference Include="Library/Library.vbproj" />
                </ItemGroup>
                </Project>
                """, StringComparison.Ordinal);
            const string program = """
                Module Program
                    Sub Main()
                        Console.WriteLine(Calculator.DoubleValue(21))
                    End Sub
                End Module
                """;
            var (_, _, assembly) = await NetCoreDebugTargets.BuildAsync(root, "Probe", program, project, framework);
            var module = Path.Combine(Path.GetDirectoryName(assembly)!, "Library.dll");
            var symbols = Path.ChangeExtension(module, ".pdb");
            var expectedBytes = await File.ReadAllBytesAsync(symbols);
            File.Delete(symbols);

            var identity = Assert.IsType<PortablePdbIdentity>(PortablePdbIdentity.Read(module));
            await using var server = await DebuggerHttpsServer.StartAsync(
                expectedBytes, "/symbols/" + identity.SymbolStorePath);
            using var client = server.CreateClient();
            using var service = new NetCoreDebugService(adapterPath!)
            {
                SymbolServerForTests = (new Uri(server.Url, "/symbols/").AbsoluteUri, client)
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Paused += (_, frame) => paused.TrySetResult(frame);
            await service.SetBreakpointsAsync(source, [new Breakpoint(source, 3)], timeout.Token);
            await service.LaunchAsync(assembly, root, ct: timeout.Token);

            var stop = await paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(3, stop.Line);
            Assert.True(PathIdentity.Same(source, Assert.IsType<string>(stop.FilePath)));
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(symbols, timeout.Token));
            await service.StopAsync(timeout.Token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadedSidecarSymbolsBindAfterRestart()
    {
        var adapterPath = DebugAdapterLocator.Find();
        Assert.SkipWhen(adapterPath is null, "netcoredbg is not installed.");

        var root = NetCoreDebugService.ResolvePath(
            Directory.CreateTempSubdirectory("basalt-debug-symbols-").FullName);
        try
        {
            const string program = """
                Module Program
                    Sub Main()
                        While True
                            Threading.Thread.Sleep(100)
                        End While
                    End Sub
                End Module
                """;
            const int breakpointLine = 4;
            var (_, source, assembly) = await NetCoreDebugTargets.BuildAsync(
                root, "Probe", program, framework: $"net{Environment.Version.Major}.0");

            var symbols = Path.ChangeExtension(assembly, ".pdb");
            var savedSymbols = await File.ReadAllBytesAsync(symbols);
            File.Delete(symbols);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using (var client = new DapClient(adapterPath!))
            using (var service = new NetCoreDebugService(() => client))
            {
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                client.EventReceived += (_, notification) =>
                {
                    if (notification.Name == "module"
                        && notification.Body?["module"]?["path"]?.GetValue<string>() is { } path
                        && PathIdentity.Same(path, assembly))
                        loaded.TrySetResult();
                };

                await service.LaunchAsync(assembly, root, ct: timeout.Token);
                await loaded.Task.WaitAsync(timeout.Token);
                await File.WriteAllBytesAsync(symbols, savedSymbols, timeout.Token);

                var response = await client.SendAsync("setBreakpoints", new JsonObject
                {
                    ["source"] = new JsonObject { ["path"] = source },
                    ["breakpoints"] = new JsonArray(new JsonObject { ["line"] = breakpointLine })
                }, timeout.Token);
                Assert.True(response["success"]?.GetValue<bool>());
                Assert.False(response["body"]?["breakpoints"]?[0]?["verified"]?.GetValue<bool>());
                await service.StopAsync(timeout.Token);
            }

            File.Delete(symbols);
            var identity = Assert.IsType<PortablePdbIdentity>(PortablePdbIdentity.Read(assembly));
            await using var server = await DebuggerHttpsServer.StartAsync(
                savedSymbols, "/symbols/" + identity.SymbolStorePath);
            using var symbolClient = server.CreateClient();
            var serverBase = new Uri(server.Url, "/symbols/");
            using var restarted = new NetCoreDebugService(adapterPath!)
            {
                SymbolServerForTests = (serverBase.AbsoluteUri, symbolClient)
            };
            var paused = new TaskCompletionSource<StackFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            restarted.Paused += (_, frame) => paused.TrySetResult(frame);
            await restarted.SetBreakpointsAsync(source, [new Breakpoint(source, breakpointLine)], timeout.Token);
            await restarted.LaunchAsync(assembly, root, ct: timeout.Token);

            var stop = await paused.Task.WaitAsync(timeout.Token);
            Assert.Equal(breakpointLine, stop.Line);
            Assert.True(PathIdentity.Same(source, Assert.IsType<string>(stop.FilePath)));
            Assert.Equal(savedSymbols, await File.ReadAllBytesAsync(symbols, timeout.Token));
            await restarted.StopAsync(timeout.Token);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
