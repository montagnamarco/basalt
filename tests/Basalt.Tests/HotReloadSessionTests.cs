using Basalt.Workspace;
using Basalt.Workspace.HotReload;
using Basalt.Workspace.Immediate;
using Microsoft.CodeAnalysis;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis.MSBuild;

namespace Basalt.Tests;

/// <summary>
/// Hot reload against real programs: a delta computed by Roslyn is applied by the agent inside a running process,
/// and the proof is what the program prints. Nothing between the session and the runtime is faked.
/// </summary>
public sealed class HotReloadSessionTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-hot-reload-").FullName;

    public void Dispose() => HotReloadTestSupport.DeleteQuietly(_root);

    private static string Program(string body) => HotReloadTestSupport.ProgramSource(body);

    /// <summary>Where the program's source lives: the build reads it, and the sessions compare against it.</summary>
    private string SourceFile => Path.Combine(_root, "src", "Program.vb");

    private Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation CompileProgram(string source) =>
        HotReloadTestSupport.CompileFile(source, SourceFile);

    /// <summary>The compilation of a program whose source is first written to its file, as a build reads it.</summary>
    private Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation CompileBuiltProgram(string source)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SourceFile)!);
        File.WriteAllText(SourceFile, source, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return CompileProgram(source);
    }

    private static async Task<HotReloadSession> StartAsync(Compilation compilation, string dll, InstalledRuntime runtime)
    {
        var session = await HotReloadSession.PrepareAsync(dll, runtime, CancellationToken.None);
        await session.InitializeAsync(compilation, CancellationToken.None);

        return session;
    }

    private static async Task WaitUntilConnectedAsync(HotReloadSession session, WatchedProcess program)
    {
        var connected = await WatchedProcess.PollAsync(() => session.IsConnected, Patience);

        Assert.True(connected, "The program did not connect to the session. Printed:\n" + string.Join("\n", program.Lines));
    }

    [Fact(Timeout = 180_000)]
    public async Task EditsAreAppliedToARunningProgramGenerationAfterGeneration()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await StartAsync(first, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);

        await program.WaitForLineAsync("value=1", Patience);
        await WaitUntilConnectedAsync(session, program);

        var second = CompileProgram(Program("Return 2"));
        var applied = await session.ApplyAsync(second, CancellationToken.None);

        Assert.True(applied.Outcome == HotReloadOutcome.Applied, $"{applied.Outcome} {applied.Detail}");
        Assert.Equal(["Program.Compute"], applied.UpdatedMembers);
        await program.WaitForLineAsync("value=2", Patience);

        // Generation 2 is computed against the baseline generation 1 left, not against the build.
        var third = CompileProgram(Program("Return 3"));
        var appliedAgain = await session.ApplyAsync(third, CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Applied, appliedAgain.Outcome);
        await program.WaitForLineAsync("value=3", Patience);

        var nothingNew = await session.ApplyAsync(third, CancellationToken.None);
        Assert.Equal(HotReloadOutcome.NoChanges, nothingNew.Outcome);
    }

    [Fact(Timeout = 180_000)]
    public async Task AnEditThatCannotBeAppliedLeavesTheNextOneWorking()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await StartAsync(first, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);

        await program.WaitForLineAsync("value=1", Patience);
        await WaitUntilConnectedAsync(session, program);

        var broken = await session.ApplyAsync(CompileProgram(Program("Return missing")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.CompileErrors, broken.Outcome);
        Assert.Contains("BC30451", broken.Detail, StringComparison.Ordinal);

        var added = Program("Return 1").Replace("Function Compute", "Function Extra() As Integer\n Return 0\n End Function\n Function Compute");
        // Errors come first: an edit that adds a method and does not compile is not yet a question of restarting.
        var addedWithError = await session.ApplyAsync(CompileProgram(added.Replace("Return 1", "Return missing")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.CompileErrors, addedWithError.Outcome);

        var restart = await session.ApplyAsync(CompileProgram(added), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.NeedsRestart, restart.Outcome);
        Assert.Equal(HotReloadRestartReason.DeclarationsChanged, restart.RestartReason);

        var lambda = await session.ApplyAsync(CompileProgram(Program("Return (Function() 5)()")), CancellationToken.None);
        Assert.Equal(HotReloadRestartReason.UnsupportedMethod, lambda.RestartReason);

        var applied = await session.ApplyAsync(CompileProgram(Program("Return 7")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.Applied, applied.Outcome);
        await program.WaitForLineAsync("value=7", Patience);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASessionNobodyConnectedToSaysSo()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await StartAsync(first, dll, runtime!);

        Assert.False(session.IsConnected);
        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.NotConnected, result.Outcome);
    }

    [Fact]
    public void TheEnvironmentNamesTheTargetByItsModuleVersionIdAndKeepsTheUsersHooks()
    {
        var moduleVersionId = Guid.NewGuid();

        var environment = HotReloadAgent.EnvironmentFor("/hooks/agent.dll", "basalt-hr-1", moduleVersionId, "/user/hook.dll");

        Assert.Equal("/hooks/agent.dll" + Path.PathSeparator + "/user/hook.dll", environment["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal("/user/hook.dll", environment["BASALT_USER_STARTUP_HOOKS"]);
        Assert.Equal("basalt-hr-1", environment[HotReloadAgent.PipeVariable]);
        Assert.Equal(moduleVersionId.ToString("D"), environment[HotReloadAgent.ModuleVersionIdVariable]);
        Assert.Equal("debug", environment["DOTNET_MODIFIABLE_ASSEMBLIES"]);
    }

    [Fact(Timeout = 120_000)]
    public async Task ThePreparedEnvironmentCarriesTheMvidOfTheFileThatWillRun()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await HotReloadSession.PrepareAsync(dll, runtime!, CancellationToken.None);

        using var file = File.OpenRead(dll);
        using var reader = new System.Reflection.PortableExecutable.PEReader(file);
        var metadata = reader.GetMetadataReader();
        var expected = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        Assert.Equal(expected.ToString("D"), session.Environment[HotReloadAgent.ModuleVersionIdVariable]);
    }

    [Fact(Timeout = 120_000)]
    public async Task AUnixSessionRemovesItsSocketWhenDisposed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows named pipes are not socket files.");
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var compilation = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(compilation, Path.Combine(_root, "app"));
        string socketPath;
        await using (var session = await HotReloadSession.PrepareAsync(dll, runtime!, CancellationToken.None))
        {
            socketPath = session.Environment[HotReloadAgent.PipeVariable];
            Assert.True(Path.IsPathFullyQualified(socketPath));
            Assert.Single(Directory.EnumerateFileSystemEntries(
                Path.GetDirectoryName(socketPath)!, Path.GetFileName(socketPath)));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(
            Path.GetDirectoryName(socketPath)!, Path.GetFileName(socketPath)));
    }

    [Fact(Timeout = 120_000)]
    public async Task ASessionAskedToApplyBeforeItWasInitializedIsDisabled()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await HotReloadSession.PrepareAsync(dll, runtime!, CancellationToken.None);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Disabled, result.Outcome);
    }

    [Fact(Timeout = 120_000)]
    public async Task ALaunchCompilationWithErrorsDisablesTheSessionWithTheReason()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        // The sources are the built ones; only the compilation lacks a reference, as a workspace that failed to load one.
        var withoutConsole = built.RemoveReferences(built.References.Where(reference => reference.Display!.Contains("System.Console")));

        await using var session = await StartAsync(withoutConsole, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Disabled, result.Outcome);
        Assert.Equal(HotReloadDisabledReason.LaunchCompilationHasErrors, result.DisabledReason);
        Assert.Contains("BC30451", result.Detail, StringComparison.Ordinal);
        Assert.Equal(HotReloadDisabledReason.LaunchCompilationHasErrors, session.DisabledReason);
        Assert.Equal(result.Detail, session.DisabledDetail);
    }

    [Fact(Timeout = 120_000)]
    public async Task ALaunchCompilationWithOtherConstantsThanTheBuildDisablesTheSession()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        // The same source, compiled as the workspace compiled it on macOS and Linux: without a constant the build had.
        var defaults = Microsoft.CodeAnalysis.VisualBasic.VisualBasicParseOptions.Default;
        var parseOptions = defaults.WithPreprocessorSymbols(
            defaults.PreprocessorSymbols.Append(new KeyValuePair<string, object>("EXTRA", 1)).ToArray());
        var tree = Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree.ParseText(
            Program("Return 1"),
            parseOptions,
            SourceFile,
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var mismatched = HotReloadTestSupport.Compile([tree], OutputKind.ConsoleApplication);
        mismatched = mismatched.WithOptions(((Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions)mismatched.Options).WithParseOptions(parseOptions));

        await using var session = await StartAsync(mismatched, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Disabled, result.Outcome);
        Assert.Equal(HotReloadDisabledReason.BuildOptionsDiffer, result.DisabledReason);
        Assert.Equal("constants", result.Detail);
    }

    /// <remarks>
    /// Typed after the build and not saved when the program was launched: the baseline must be the built text, and
    /// the typing an ordinary edit, applied when it is saved.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task TextTypedButNotSavedAtTheLaunchIsAnOrdinaryEditNotAStaleBaseline()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        // The file still holds what was built; the compilation was taken from a buffer typed after the build.
        await using var session = await StartAsync(CompileProgram(Program("Return 2")), dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await program.WaitForLineAsync("value=1", Patience);
        await WaitUntilConnectedAsync(session, program);

        Assert.Null(session.DisabledReason);
        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Applied, result.Outcome);
        await program.WaitForLineAsync("value=2", Patience);
    }

    /// <remarks>
    /// A file added to the project after the build is not in the running program. It stays out of the baseline,
    /// so that the first save sees it as added and asks for a restart.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task AFileAddedAfterTheBuildStaysOutOfTheBaselineAndTheNextSaveAsksForARestart()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        var extraFile = Path.Combine(Path.GetDirectoryName(SourceFile)!, "Extra.vb");
        const string extraSource = "Friend Module Extra\n    Friend Function Twice() As Integer\n        Return 2\n    End Function\nEnd Module\n";
        File.WriteAllText(extraFile, extraSource, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Microsoft.CodeAnalysis.SyntaxTree[] TreesWithExtra(string program) =>
        [
            HotReloadTestSupport.CompileFile(program, SourceFile).SyntaxTrees.Single(),
            HotReloadTestSupport.CompileFile(extraSource, extraFile).SyntaxTrees.Single(),
        ];

        await using var session = await StartAsync(
            HotReloadTestSupport.Compile(TreesWithExtra(Program("Return 1")), OutputKind.ConsoleApplication),
            dll,
            runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        Assert.Null(session.DisabledReason);
        var current = HotReloadTestSupport.Compile(TreesWithExtra(Program("Return 2")), OutputKind.ConsoleApplication);
        var result = await session.ApplyAsync(current, CancellationToken.None);

        Assert.Equal(HotReloadOutcome.NeedsRestart, result.Outcome);
        Assert.Equal(HotReloadRestartReason.DocumentsAddedOrRemoved, result.RestartReason);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASourceFileSavedInAnotherEncodingThanUtf8StillInitializes()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        // An accented letter in Latin-1 is a byte that is not valid UTF-8 on its own.
        // The accented letter sits outside any method body, where a different reading of it is a declaration change.
        var source = Program("Return 1") + "\nFriend Module Labels\n    Friend Const Title As String = \"Città\"\nEnd Module\n";
        Directory.CreateDirectory(Path.GetDirectoryName(SourceFile)!);
        File.WriteAllText(SourceFile, source, System.Text.Encoding.Latin1);
        var built = HotReloadTestSupport.CompileFile(source, SourceFile, encoding: System.Text.Encoding.Latin1);
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        await using var session = await StartAsync(built, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        Assert.Null(session.DisabledReason);
        var edited = HotReloadTestSupport.CompileFile(
            source.Replace("Return 1", "Return 4"),
            SourceFile,
            encoding: System.Text.Encoding.Latin1);
        var result = await session.ApplyAsync(edited, CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Applied, result.Outcome);
        await program.WaitForLineAsync("value=4", Patience);
    }

    /// <summary>
    /// A source generator in Visual Basic, compiled here and used by the SDK as an analyzer: it adds one module.
    /// </summary>
    private string BuildGenerator()
    {
        const string source = """
            Imports Microsoft.CodeAnalysis

            <Generator(LanguageNames.VisualBasic)>
            Public Class HelloGenerator
                Implements IIncrementalGenerator

                Public Sub Initialize(context As IncrementalGeneratorInitializationContext) Implements IIncrementalGenerator.Initialize
                    context.RegisterPostInitializationOutput(Sub(output) output.AddSource("hello.g.vb", "Friend Module Hello" & System.Environment.NewLine & "    Friend Function Answer() As Integer" & System.Environment.NewLine & "        Return 42" & System.Environment.NewLine & "    End Function" & System.Environment.NewLine & "End Module" & System.Environment.NewLine))
                End Sub
            End Class
            """;
        var references = HotReloadTestSupport.References
            .Append(MetadataReference.CreateFromFile(typeof(IIncrementalGenerator).Assembly.Location));
        var compilation = Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation.Create(
            "HelloGenerator",
            [Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree.ParseText(source)],
            references,
            new Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary, rootNamespace: ""));

        Directory.CreateDirectory(Path.Combine(_root, "generator"));
        var path = Path.Combine(_root, "generator", "HelloGenerator.dll");
        var emitted = compilation.Emit(path);
        Assert.True(emitted.Success, string.Join("; ", ImmediateProgram.ErrorsOf(emitted.Diagnostics)));

        return path;
    }

    /// <remarks>
    /// Measured on an SDK build: the generated tree is listed in the PDB, and by the workspace, as
    /// obj/Debug/net10.0/HelloGenerator/HelloGenerator/hello.g.vb, a rooted path to a file that is not on disk. It
    /// is the project's source-generated documents that say it is not a source the build read.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task AProjectWithASourceGeneratorInitializesAndTakesABodyEditInItsOwnFile()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var projectFile = await BuildProjectAsync(Program("Return 1"), BuildGenerator());
        var project = Path.GetDirectoryName(projectFile)!;

        await using var run = await StartThroughWorkspaceAsync(projectFile, runtime!);
        Assert.Null(run.Session.DisabledReason);

        using var program = WatchedProcess.Start(
            "dotnet",
            ["run", "--project", projectFile, "-c", "Debug", "--no-build"],
            run.Session.Environment,
            project);

        await program.WaitForLineAsync("value=1", Patience);
        await WaitUntilConnectedAsync(run.Session, program);

        var result = await run.ApplyAsync(Program("Return 6"));

        Assert.True(result.Outcome == HotReloadOutcome.Applied, $"{result.Outcome} {result.RestartReason} {result.DisabledReason} {result.Detail}");
        await program.WaitForLineAsync("value=6", Patience);
    }

    [Fact(Timeout = 120_000)]
    public async Task AProgramWhoseDebugInformationLacksTheCompilerOptionsIsRefusedBeforeTheLaunch()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        // The record is found by its kind; changing one byte of that kind makes it a record nobody knows.
        var pdbPath = Path.ChangeExtension(dll, ".pdb");
        var pdb = File.ReadAllBytes(pdbPath);
        var recordKind = new Guid("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8").ToByteArray();
        var at = pdb.AsSpan().IndexOf(recordKind);
        Assert.True(at >= 0, "The options record was not found in the PDB.");
        pdb[at] ^= 0xFF;
        File.WriteAllBytes(pdbPath, pdb);

        var refused = await Assert.ThrowsAsync<HotReloadUnavailableException>(
            () => HotReloadSession.PrepareAsync(dll, runtime!, CancellationToken.None));

        Assert.Equal(HotReloadUnavailableReason.BuildOptionsUnreadable, refused.Reason);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASourceFileChangedOnDiskAfterTheBuildDisablesTheSession()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        // Saved after the build and before the launch, and the compilation agrees with the file: only the PDB's
        // hash tells.
        var edited = CompileBuiltProgram(Program("Return 2"));

        await using var session = await StartAsync(edited, dll, runtime!);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);
        await WaitUntilConnectedAsync(session, program);

        var result = await session.ApplyAsync(CompileProgram(Program("Return 3")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Disabled, result.Outcome);
        Assert.Equal(HotReloadDisabledReason.SourceChangedAfterBuild, result.DisabledReason);
        Assert.Equal(SourceFile, result.Detail);
    }

    /// <remarks>
    /// The files are read when the session is prepared. A save made after that, while the baseline is still being
    /// built, is an edit to apply and not a build that went stale.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task ASaveBetweenPrepareAndInitializeIsAnEditToApplyNotAStaleBuild()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var built = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(built, Path.Combine(_root, "app"));

        await using var session = await HotReloadSession.PrepareAsync(dll, runtime!, CancellationToken.None);
        using var program = WatchedProcess.Start("dotnet", [dll], session.Environment, Path.GetDirectoryName(dll)!);

        // The compilation was taken at the launch; the save lands after it, before the baseline is built.
        var launched = CompileProgram(Program("Return 1"));
        var saved = CompileBuiltProgram(Program("Return 2"));
        await session.InitializeAsync(launched, CancellationToken.None);
        await WaitUntilConnectedAsync(session, program);

        Assert.Null(session.DisabledReason);
        var result = await session.ApplyAsync(saved, CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Applied, result.Outcome);
        await program.WaitForLineAsync("value=2", Patience);
    }

    /// <remarks>
    /// A program that connects and then says nothing, as one stopped in a debugger would: the wait must end, and
    /// the session must not go on from a baseline the program may or may not have moved past.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task AnUpdateTheProgramNeverAnswersDisablesTheSessionAfterTheDeadline()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));

        await using var session = await StartAsync(first, dll, runtime!);
        await using var silentAgent = new System.IO.Pipes.NamedPipeClientStream(
            ".",
            session.Environment[HotReloadAgent.PipeVariable],
            System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await silentAgent.ConnectAsync(10_000);
        Assert.True(await WatchedProcess.PollAsync(() => session.IsConnected, Patience));

        var result = await session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);

        Assert.Equal(HotReloadOutcome.Disabled, result.Outcome);
        Assert.Equal(HotReloadDisabledReason.AgentDidNotAnswer, result.DisabledReason);

        var next = await session.ApplyAsync(CompileProgram(Program("Return 3")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.Disabled, next.Outcome);
        Assert.Equal(HotReloadDisabledReason.AgentDidNotAnswer, next.DisabledReason);
    }

    /// <remarks>
    /// The apply is held inside its turn, where it reads the baseline's files. Disposing then must wait for it to
    /// let go before freeing them, and a second apply after the dispose must say the session is gone.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task DisposeWaitsForAnApplyInsideItsTurnBeforeFreeingTheReaders()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var first = CompileBuiltProgram(Program("Return 1"));
        var dll = HotReloadTestSupport.Build(first, Path.Combine(_root, "app"));
        var session = await StartAsync(first, dll, runtime!);

        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ApplyHoldForTests = async () =>
        {
            inside.SetResult();
            await release.Task;
        };

        var applying = session.ApplyAsync(CompileProgram(Program("Return 2")), CancellationToken.None);
        await inside.Task.WaitAsync(Patience);

        var disposing = session.DisposeAsync().AsTask();
        await Task.Delay(500);

        Assert.False(disposing.IsCompleted, "The session was freed while an apply was inside its turn.");
        Assert.True(session.ReadersAreUsable);

        release.SetResult();
        await disposing.WaitAsync(Patience);
        await applying.WaitAsync(Patience);

        var afterwards = await session.ApplyAsync(CompileProgram(Program("Return 3")), CancellationToken.None);
        Assert.Equal(HotReloadOutcome.NotConnected, afterwards.Outcome);
    }

    /// <remarks>
    /// The path the IDE really takes: an SDK project built with "dotnet build", its compilation taken from
    /// MSBuildWorkspace with the build's constants put back, and the program started with "dotnet run --no-build",
    /// which makes the dotnet CLI a parent process that receives the startup hook too and must leave it alone.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task AProjectBuiltByTheSdkAndRunByDotnetRunTakesAnEdit()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        var projectFile = await BuildProjectAsync(Program("Return 1"));
        var project = Path.GetDirectoryName(projectFile)!;

        await using var run = await StartThroughWorkspaceAsync(projectFile, runtime!);
        using var program = WatchedProcess.Start(
            "dotnet",
            ["run", "--project", projectFile, "-c", "Debug", "--no-build"],
            run.Session.Environment,
            project);

        await program.WaitForLineAsync("value=1", Patience);
        await WaitUntilConnectedAsync(run.Session, program);

        var result = await run.ApplyAsync(Program("Return 5"));

        Assert.True(result.Outcome == HotReloadOutcome.Applied, $"{result.Outcome} {result.RestartReason} {result.Detail}");
        await program.WaitForLineAsync("value=5", Patience);
    }

    /// <remarks>
    /// The constants an SDK build adds late (NET, NET10_0 and the *_OR_GREATER family) are not in the evaluated
    /// MSBuild property; they are in the PDB. An edit beside a #If NET must keep the branch the build compiled.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task AnEditBesideAConditionalOnTheSdksConstantsKeepsTheBranchTheBuildCompiled()
    {
        var runtime = HotReloadTestSupport.FindRuntime();
        Assert.SkipWhen(runtime is null, "No .NET 10 runtime was found.");

        const string conditionalBody = """
            Dim offset As Integer = 0
            #If NET Then
                Return 10 + offset
            #Else
                Return 20 + offset
            #End If
            """;
        var projectFile = await BuildProjectAsync(Program(conditionalBody));
        var project = Path.GetDirectoryName(projectFile)!;

        await using var run = await StartThroughWorkspaceAsync(projectFile, runtime!);
        using var program = WatchedProcess.Start(
            "dotnet",
            ["run", "--project", projectFile, "-c", "Debug", "--no-build"],
            run.Session.Environment,
            project);

        await program.WaitForLineAsync("value=10", Patience);
        await WaitUntilConnectedAsync(run.Session, program);

        var result = await run.ApplyAsync(Program(conditionalBody.Replace("offset As Integer = 0", "offset As Integer = 1")));

        Assert.True(result.Outcome == HotReloadOutcome.Applied, $"{result.Outcome} {result.RestartReason} {result.Detail}");
        await program.WaitForLineAsync("value=11", Patience);
        Assert.DoesNotContain(program.Lines, line => line.Contains("value=21", StringComparison.Ordinal));
    }

    /// <summary>A session started the way HotReloadRun starts one, and the project it was started for.</summary>
    private sealed class WorkspaceRun(HotReloadSession session, MSBuildWorkspace workspace, Project project) : IAsyncDisposable
    {
        public HotReloadSession Session { get; } = session;

        /// <summary>Applies the project with its Program.vb replaced by the given text, as saved without an encoding.</summary>
        public async Task<HotReloadResult> ApplyAsync(string programText)
        {
            var document = project.Documents.Single(candidate => candidate.Name == "Program.vb");
            var edited = document.WithText(Microsoft.CodeAnalysis.Text.SourceText.From(programText)).Project;
            var current = (await edited.GetCompilationAsync())!;

            return await Session.ApplyAsync(current, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            workspace.Dispose();
        }
    }

    private static async Task<WorkspaceRun> StartThroughWorkspaceAsync(string projectFile, InstalledRuntime runtime)
    {
        MsBuildEnvironment.EnsureInitialized();
        var workspace = MSBuildWorkspace.Create();
        var opened = await workspace.OpenProjectAsync(projectFile);
        var builtDll = opened.OutputFilePath!;

        var session = await HotReloadSession.PrepareAsync(builtDll, runtime, CancellationToken.None);
        var withDefines = HotReloadBuildDefines.Apply(opened, session.BuildDefines);
        var generated = await withDefines.GetSourceGeneratedDocumentsAsync();
        var generatedPaths = generated.Select(document => document.FilePath).OfType<string>().ToList();
        await session.InitializeAsync((await withDefines.GetCompilationAsync())!, generatedPaths, CancellationToken.None);

        return new WorkspaceRun(session, workspace, withDefines);
    }

    /// <summary>Writes a console project around the program text and builds it with "dotnet build".</summary>
    private async Task<string> BuildProjectAsync(string programText, string? analyzerPath = null)
    {
        var project = Path.Combine(_root, "Hot");
        Directory.CreateDirectory(project);
        var projectFile = Path.Combine(project, "Hot.vbproj");
        File.WriteAllText(projectFile, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);

        if (analyzerPath is not null)
        {
            var withAnalyzer = File.ReadAllText(projectFile)
                .Replace("</Project>", $"<ItemGroup><Analyzer Include=\"{analyzerPath}\" /></ItemGroup></Project>", StringComparison.Ordinal);
            File.WriteAllText(projectFile, withAnalyzer);
        }

        File.WriteAllText(Path.Combine(project, "Program.vb"), programText);

        await RunToEndAsync("dotnet", ["build", projectFile, "-c", "Debug", "-v", "q"], project);

        return projectFile;
    }

    private static async Task RunToEndAsync(string program, string[] arguments, string workingDirectory)
    {
        using var build = WatchedProcess.Start(program, arguments, new Dictionary<string, string>(), workingDirectory);

        var finished = await build.WaitForExitAsync(TimeSpan.FromMinutes(4));

        Assert.True(finished && build.ExitCode == 0, $"{program} {string.Join(' ', arguments)} failed:\n{string.Join("\n", build.Lines)}");
    }
}
