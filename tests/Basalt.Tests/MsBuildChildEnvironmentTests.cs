using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Basalt.Workspace;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

/// <summary>
/// The MSBuild the IDE registers for itself stays out of the processes it
/// starts, which choose their own SDK.
/// </summary>
public sealed class MsBuildChildEnvironmentTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-child-environment", Guid.NewGuid().ToString("N"));

    public MsBuildChildEnvironmentTests()
    {
        Directory.CreateDirectory(_root);
        MsBuildEnvironment.EnsureInitialized();
    }

    public void Dispose() => ScratchFolder.Delete(_root);

    [Fact]
    public void ADotnetStartDoesNotInheritTheRegisteredMsBuild()
    {
        var registeredMsBuild = Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH");
        Assert.False(string.IsNullOrEmpty(registeredMsBuild), "The registration no longer sets MSBUILD_EXE_PATH.");

        var startInfo = DotnetProcess.CreateStartInfo();

        foreach (var name in MsBuildChildEnvironment.VariableNames)
        {
            startInfo.Environment.TryGetValue(name, out var childValue);
            Assert.NotEqual(Environment.GetEnvironmentVariable(name), childValue);
        }
    }

    [Fact]
    public void OnlyTheValuesTheRegistrationWroteAreTakenBack()
    {
        // MSBuildExtensionsPath names the registered SDK before and after, as
        // when the IDE is itself started by "dotnet run" (which writes it with
        // a trailing separator): that value is the command's own plumbing and
        // a child must not keep it either.
        var valuesBeforeRegistration = new Dictionary<string, string?>
        {
            ["MSBUILD_EXE_PATH"] = null,
            ["MSBuildExtensionsPath"] = "/sdk/10/",
            ["MSBuildSDKsPath"] = "/sdk/user/Sdks"
        };
        var valuesAfterRegistration = new Dictionary<string, string?>
        {
            ["MSBUILD_EXE_PATH"] = "/sdk/10/MSBuild.dll",
            ["MSBuildExtensionsPath"] = "/sdk/10",
            ["MSBuildSDKsPath"] = "/sdk/10/Sdks"
        };
        var replacedVariables = MsBuildChildEnvironment.FindReplacedVariables(
            valuesBeforeRegistration, valuesAfterRegistration);

        var inheritingChild = new Dictionary<string, string?>(valuesAfterRegistration)
        {
            ["MSBuildExtensionsPath"] = "/sdk/10/",
            ["PATH"] = "/bin"
        };
        MsBuildChildEnvironment.Restore(inheritingChild, replacedVariables);

        Assert.False(inheritingChild.ContainsKey("MSBUILD_EXE_PATH"));
        Assert.False(inheritingChild.ContainsKey("MSBuildExtensionsPath"));
        Assert.Equal("/sdk/user/Sdks", inheritingChild["MSBuildSDKsPath"]);
        Assert.Equal("/bin", inheritingChild["PATH"]);
    }

    [Fact]
    public void AChildDoesNotInheritTheSdkPathsOfTheCommandThatStartedBasalt()
    {
        var sdkRoot = Path.Combine(_root, "sdk");
        var inheritedSdk = Path.Combine(sdkRoot, "11.0.100");
        var registeredSdk = Path.Combine(sdkRoot, "10.0.401");
        var inherited = SdkEnvironment(inheritedSdk);
        var registered = SdkEnvironment(registeredSdk);

        var replaced = MsBuildChildEnvironment.FindReplacedVariables(inherited, registered);
        MsBuildChildEnvironment.Restore(registered, replaced);
        MsBuildChildEnvironment.Restore(inherited, replaced);

        Assert.Empty(registered);
        Assert.Empty(inherited);

        var overridden = SdkEnvironment(Path.Combine(sdkRoot, "12.0.100"));
        var callerValues = new Dictionary<string, string?>(overridden);
        MsBuildChildEnvironment.Restore(overridden, replaced);
        Assert.Equal(callerValues, overridden);

        static Dictionary<string, string?> SdkEnvironment(string directory) => new()
        {
            ["MSBUILD_EXE_PATH"] = Path.Combine(directory, "MSBuild.dll"),
            ["MSBuildExtensionsPath"] = directory + Path.DirectorySeparatorChar,
            ["MSBuildSDKsPath"] = Path.Combine(directory, "Sdks")
        };
    }

    [Fact]
    public void AVariableTheCallerSetIsKept()
    {
        var replacedVariables = new[]
        {
            new MsBuildChildEnvironment.ReplacedVariable("MSBUILD_EXE_PATH", null, "/sdk/10/MSBuild.dll")
        };
        var childEnvironment = new Dictionary<string, string?>
        {
            ["MSBUILD_EXE_PATH"] = "/chosen/by/the/caller/MSBuild.dll"
        };

        MsBuildChildEnvironment.Restore(childEnvironment, replacedVariables);

        Assert.Equal("/chosen/by/the/caller/MSBuild.dll", childEnvironment["MSBUILD_EXE_PATH"]);
    }

    /// <remarks>
    /// Red-proof on a machine with SDK 11 beside SDK 10: without the restore in
    /// DotnetProcess the MSBuild 11 scheduler starts ten MSBuild 10 nodes it
    /// cannot talk to, the build fails without an error, and the nodes outlive
    /// it holding its output pipe, so reading the output never ends. Where
    /// "dotnet" resolves the SDK the IDE registered the build passes either way.
    /// </remarks>
    [Theory(Timeout = 180_000)]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ABuildOnASecondNodeSucceedsFromTheIdeProcess(int sdkMajor)
    {
        var sdkVersion = await SdkBuildFixture.PinAsync(_root, sdkMajor);
        var libraryFolder = Directory.CreateDirectory(Path.Combine(_root, "Library")).FullName;
        var applicationFolder = Directory.CreateDirectory(Path.Combine(_root, "Application")).FullName;

        await File.WriteAllTextAsync(Path.Combine(libraryFolder, "Library.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="VerifySdk" BeforeTargets="CoreCompile">
                <Error Condition="'$(NETCoreSdkVersion)' != '$(ExpectedSdkVersion)'"
                       Text="Library was built with SDK $(NETCoreSdkVersion), expected $(ExpectedSdkVersion)." />
              </Target>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(libraryFolder, "Helper.vb"), "Public Class Helper\nEnd Class\n");

        await File.WriteAllTextAsync(Path.Combine(applicationFolder, "Application.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Library/Library.vbproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(applicationFolder, "Consumer.vb"),
            "Public Class Consumer\n    Public Property Helper As Library.Helper\nEnd Class\n");

        var startInfo = DotnetProcess.CreateStartInfo(applicationFolder);
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add("-m:2");
        startInfo.ArgumentList.Add("-nr:false");
        startInfo.ArgumentList.Add("-nologo");
        startInfo.ArgumentList.Add($"-p:ExpectedSdkVersion={sdkVersion}");

        // Every project is built outside the "dotnet build" process, which is
        // what a large solution does on its own and where the wrong MSBuild shows.
        startInfo.Environment["MSBUILDNOINPROCNODE"] = "1";

        using var build = Process.Start(startInfo)!;
        var errorOutput = build.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = await build.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await build.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(build.ExitCode == 0, output + await errorOutput);
    }

    [Theory(Timeout = 180_000)]
    [InlineData(10, 11)]
    [InlineData(11, 10)]
    public async Task ReopeningSolutionsWithDifferentSdksMatchesTheCliEvaluation(int firstSdk, int secondSdk)
    {
        using var language = new RoslynLanguageService();
        foreach (var sdkMajor in new[] { firstSdk, secondSdk, firstSdk })
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, $"Sdk{sdkMajor}")).FullName;
            await SdkBuildFixture.PinAsync(folder, sdkMajor);
            var project = Path.Combine(folder, "Probe.vbproj");
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <UseNewSdk>$([System.String]::Copy('$(NETCoreSdkVersion)').StartsWith('11.'))</UseNewSdk>
                    <TargetFramework Condition="'$(UseNewSdk)' == 'true'">net11.0</TargetFramework>
                    <DefineConstants Condition="'$(UseNewSdk)' == 'true'">SdkEleven=True</DefineConstants>
                  </PropertyGroup>
                  <ItemGroup Condition="'$(UseNewSdk)' != 'true'">
                    <Compile Remove="SdkEleven.vb" />
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(folder, "Common.vb"), "Public Class Common\nEnd Class");
            await File.WriteAllTextAsync(Path.Combine(folder, "SdkEleven.vb"), "Public Class SdkEleven\nEnd Class");
            var solution = Path.Combine(folder, "Probe.slnx");
            await File.WriteAllTextAsync(solution, """<Solution><Project Path="Probe.vbproj" /></Solution>""");

            var build = await new MsBuildBuildService().BuildAsync(solution);
            Assert.True(build.Succeeded, $"The CLI build for SDK {sdkMajor} failed.");
            var assembly = Path.Combine(folder, "bin", "Debug", $"net{sdkMajor}.0", "Probe.dll");
            using var image = new PEReader(File.OpenRead(assembly));
            var metadata = image.GetMetadataReader();
            var cliIncludesConditionalType = metadata.TypeDefinitions.Any(handle =>
                metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "SdkEleven");
            Assert.Equal(sdkMajor == 11, cliIncludesConditionalType);

            await language.OpenSolutionAsync(solution);
            var evaluated = Assert.Single(language.CurrentSolution!.Projects);
            var compilation = Assert.IsType<VisualBasicCompilation>(await evaluated.GetCompilationAsync());
            Assert.Equal(sdkMajor, compilation.GetSpecialType(Microsoft.CodeAnalysis.SpecialType.System_Object)
                .ContainingAssembly.Identity.Version.Major);
            Assert.Equal(cliIncludesConditionalType, evaluated.Documents.Any(document => document.Name == "SdkEleven.vb"));
            var options = Assert.IsType<VisualBasicParseOptions>(evaluated.ParseOptions);
            Assert.Equal(sdkMajor == 11, options.PreprocessorSymbols.Any(symbol => symbol.Key == "SdkEleven"));
            Assert.DoesNotContain(compilation.GetDiagnostics(), diagnostic =>
                diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        }
    }
}
