using System.Collections.Concurrent;
using System.Diagnostics;
using Basalt.Workspace.Immediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

/// <summary>Compiles small Visual Basic programs and watches the processes that run them, for the hot reload tests.</summary>
internal static class HotReloadTestSupport
{
    public const string SourcePath = "Program.vb";

    private static readonly Lazy<IReadOnlyList<MetadataReference>> RuntimeReferences = new(() =>
    {
        var runtime = SharedFrameworkLocator.Find(10)!;

        return Directory.EnumerateFiles(runtime.Folder, "*.dll")
            .Where(IsManaged)
            .Select(file => (MetadataReference)MetadataReference.CreateFromFile(file))
            .ToList();
    });

    /// <summary>The reference assemblies of the runtime the programs are compiled against.</summary>
    public static IReadOnlyList<MetadataReference> References => RuntimeReferences.Value;

    public static InstalledRuntime? FindRuntime(int major = 10) => SharedFrameworkLocator.Find(major);

    /// <summary>A Debug compilation of one file, as the build makes it: the PDB asks for the maps hot reload needs.</summary>
    public static VisualBasicCompilation Compile(string source, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        var tree = VisualBasicSyntaxTree.ParseText(source, path: SourcePath, encoding: System.Text.Encoding.UTF8);

        return Compile([tree], kind);
    }

    /// <summary>The same compilation of a source that lives in a file, as the build read it: no byte order mark.</summary>
    public static VisualBasicCompilation CompileFile(
        string source,
        string path,
        OutputKind kind = OutputKind.ConsoleApplication,
        System.Text.Encoding? encoding = null)
    {
        var tree = VisualBasicSyntaxTree.ParseText(
            source,
            path: path,
            encoding: encoding ?? new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return Compile([tree], kind);
    }

    public static VisualBasicCompilation Compile(IEnumerable<SyntaxTree> trees, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        var options = new VisualBasicCompilationOptions(kind, rootNamespace: "")
            .WithOptimizationLevel(OptimizationLevel.Debug)
            .WithDeterministic(true);

        return VisualBasicCompilation.Create("HotApp", trees, RuntimeReferences.Value, options);
    }

    /// <summary>Writes the program with a portable PDB beside it and a runtimeconfig, and returns the dll's path.</summary>
    public static string Build(VisualBasicCompilation compilation, string folder)
    {
        Directory.CreateDirectory(folder);
        var dll = Path.Combine(folder, "HotApp.dll");

        using (var assembly = File.Create(dll))
        using (var symbols = File.Create(Path.ChangeExtension(dll, ".pdb")))
        {
            var emitted = compilation.Emit(assembly, symbols, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            Assert.True(emitted.Success, string.Join("; ", ImmediateProgram.ErrorsOf(emitted.Diagnostics)));
        }

        File.WriteAllText(Path.ChangeExtension(dll, ".runtimeconfig.json"),
            """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""");

        return dll;
    }

    /// <summary>
    /// A program that calls Compute in a loop and prints its result whenever it changes, for at most
    /// <paramref name="seconds"/> seconds, so a test that goes wrong leaves nothing running.
    /// </summary>
    public static string ProgramSource(string computeBody, int seconds = 60) => $$"""
        Imports System

        Module Program
            Function Compute() As Integer
                {{computeBody}}
            End Function

            Sub Main()
                Dim deadline As DateTime = DateTime.UtcNow.AddSeconds({{seconds}})
                Dim last As Integer = 0

                Do While DateTime.UtcNow < deadline
                    Dim value As Integer = Compute()

                    If value <> last Then
                        Console.WriteLine("value=" & value)
                        Console.Out.Flush()
                        last = value
                    End If

                    System.Threading.Thread.Sleep(20)
                Loop
            End Sub
        End Module
        """;

    public static bool IsManaged(string file)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(file);
            return true;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            return false;
        }
    }

    public static void DeleteQuietly(string folder)
    {
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A started process whose output lines can be waited for, and which is killed with its tree on disposal.</summary>
internal sealed class WatchedProcess : IDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _lines = new();

    private WatchedProcess(Process process) => _process = process;

    public IReadOnlyCollection<string> Lines => _lines;

    public static WatchedProcess Start(
        string program,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string workingDirectory)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };

        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) start.Environment[name] = value;

        var process = new Process { StartInfo = start };
        var watched = new WatchedProcess(process);
        process.OutputDataReceived += (_, e) => watched.Add(e.Data);
        process.ErrorDataReceived += (_, e) => watched.Add(e.Data is null ? null : "stderr: " + e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return watched;
    }

    public int ExitCode => _process.ExitCode;

    /// <summary>Waits for the process to end, returning false when it is still running after the time given.</summary>
    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(timeout);

        try
        {
            await _process.WaitForExitAsync(limit.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Add(string? line)
    {
        if (line is not null) _lines.Enqueue(line);
    }

    /// <summary>Waits until a line contains the text, and fails with everything printed if none does in time.</summary>
    public async Task WaitForLineAsync(string text, TimeSpan timeout)
    {
        bool Printed() => _lines.Any(line => line.Contains(text, StringComparison.Ordinal));

        // A program that has ended will print nothing more, so waiting out the time would only hide why.
        if (await PollAsync(() => Printed() || _process.HasExited, timeout) && Printed()) return;

        Assert.Fail($"No line containing '{text}' within {timeout}. Printed:\n{string.Join("\n", _lines)}");
    }

    /// <summary>Polls a condition every 50 ms until it holds or the time runs out.</summary>
    public static async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();

        while (clock.Elapsed < timeout)
        {
            if (condition()) return true;

            await Task.Delay(50);
        }

        return condition();
    }

    public void Dispose()
    {
        try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }

        _process.Dispose();
    }
}
