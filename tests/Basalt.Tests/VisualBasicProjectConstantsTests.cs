using Basalt.Workspace;
using Basalt.Core.Localization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

public sealed class VisualBasicProjectConstantsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-vb-project-constants", Guid.NewGuid().ToString("N"));
    private readonly RoslynLanguageService _service = new();

    public VisualBasicProjectConstantsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ConstantsSetByAnImportedBuildTargetReachBothParseOptions()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Constants.targets"), """
            <Project>
              <Target Name="ChooseConstants" BeforeTargets="CoreCompile">
                <PropertyGroup>
                  <FinalDefineConstants>$(FinalDefineConstants),FEATURE=True,LEVEL=4,LABEL=&quot;two words, one value&quot;,ROOT=&quot;C:\folder\child&quot;,QUOTED=&quot;one &quot;&quot;quoted&quot;&quot; word&quot;</FinalDefineConstants>
                </PropertyGroup>
              </Target>
            </Project>
            """);
        var projectPath = await WriteProjectAsync("""
            <TargetFramework>net10.0</TargetFramework>
            """, "<Import Project=\"Constants.targets\" />");

        await _service.OpenSolutionAsync(projectPath);

        var project = Assert.Single(_service.CurrentSolution!.Projects);
        Assert.DoesNotContain(Localizer.Get(StringKeys.WorkspaceConstantsUnavailable, projectPath), _service.LoadWarnings);
        var parseOptions = Assert.IsType<VisualBasicParseOptions>(project.ParseOptions);
        AssertSymbol(parseOptions, "FEATURE", true);
        AssertSymbol(parseOptions, "LEVEL", 4);
        AssertSymbol(parseOptions, "LABEL", "two words, one value");
        // A real SDK build normalizes this task parameter on Unix before Vbc
        // receives it; the workspace must agree with that compiler invocation.
        var compilerPath = OperatingSystem.IsWindows() ? @"C:\folder\child" : "C:/folder/child";
        AssertSymbol(parseOptions, "ROOT", compilerPath);
        AssertSymbol(parseOptions, "QUOTED", "one \"quoted\" word");
        AssertSymbol(parseOptions, "CONFIG", "Debug");

        var compilationOptions = Assert.IsType<VisualBasicCompilationOptions>(project.CompilationOptions);
        AssertSymbol(compilationOptions.ParseOptions!, "FEATURE", true);
        AssertSymbol(compilationOptions.ParseOptions!, "LABEL", "two words, one value");
    }

    [Fact]
    public async Task EachTargetFrameworkKeepsItsOwnCompilerConstants()
    {
        var projectPath = await WriteProjectAsync("""
            <TargetFrameworks>net9.0;net10.0</TargetFrameworks>
            <DefineConstants Condition="'$(TargetFramework)' == 'net9.0'">FEATURE=False</DefineConstants>
            <DefineConstants Condition="'$(TargetFramework)' == 'net10.0'">FEATURE=True</DefineConstants>
            """);

        await _service.OpenSolutionAsync(projectPath);

        var projects = _service.CurrentSolution!.Projects.ToArray();
        Assert.DoesNotContain(Localizer.Get(StringKeys.WorkspaceConstantsUnavailable, projectPath), _service.LoadWarnings);
        Assert.Equal(2, projects.Length);
        foreach (var project in projects)
        {
            var parseOptions = Assert.IsType<VisualBasicParseOptions>(project.ParseOptions);
            var isCurrentTarget = project.OutputFilePath!.Contains("net10.0", StringComparison.Ordinal);
            AssertSymbol(parseOptions, "FEATURE", isCurrentTarget);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProjectWithoutAUsableCompilerCommandKeepsItsOptionsAndReportsTheFailure(bool malformedLog)
    {
        MsBuildEnvironment.EnsureInitialized();
        using var workspace = new AdhocWorkspace();
        using var constants = new VisualBasicProjectConstants();
        if (malformedLog)
        {
            var logDirectory = (string)typeof(VisualBasicProjectConstants)
                .GetField("_logDirectory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(constants)!;
            File.WriteAllBytes(Path.Combine(logDirectory, "invalid.binlog"), [0, 1, 2, 3, 4]);
        }

        var projectPath = Path.Combine(_root, "Missing.vbproj");
        var options = new VisualBasicParseOptions(preprocessorSymbols:
            [new KeyValuePair<string, object>("FEATURE", true)]);
        var projectInfo = ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Create(), "Missing", "Missing", LanguageNames.VisualBasic,
            filePath: projectPath, parseOptions: options);
        var project = workspace.AddProject(projectInfo);
        var original = project.Solution;

        var recovered = constants.Apply(original);

        Assert.Same(original, recovered);
        Assert.Same(options, recovered.GetProject(project.Id)!.ParseOptions);
        Assert.Equal([projectPath], constants.UnrecoveredProjects);
    }

    private async Task<string> WriteProjectAsync(string properties, string imports = "")
    {
        var projectPath = Path.Combine(_root, "Probe.vbproj");
        await File.WriteAllTextAsync(projectPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <RootNamespace></RootNamespace>
                {{properties}}
              </PropertyGroup>
              {{imports}}
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(_root, "Program.vb"), "Public Class Probe\nEnd Class\n");
        return projectPath;
    }

    private static void AssertSymbol(VisualBasicParseOptions options, string name, object expected)
    {
        var symbol = Assert.Single(options.PreprocessorSymbols,
            symbol => string.Equals(symbol.Key, name, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expected, symbol.Value);
    }

    public void Dispose()
    {
        _service.Dispose();
        ScratchFolder.Delete(_root);
    }
}
