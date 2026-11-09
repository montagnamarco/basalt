using Basalt.Workspace;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

public sealed class VisualBasicSettingsMetadataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-settings-metadata-test-").FullName;
    private string ProjectPath => Path.Combine(_root, "Sample.vbproj");
    private string SettingsPath => Path.Combine(_root, "My Project", "Settings.settings");
    private string DesignerPath => Path.Combine(_root, "My Project", "Settings.Designer.vb");

    [Fact]
    public async Task StandardSdkSelectionAndFreshRevalidationObserveOptionalImportsAndNewAppConfig()
    {
        await WriteFixtureAsync();
        var first = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.True(first.Resolved is not null, first.UnavailableReason.ToString());
        Assert.Null(first.Resolved.AppConfigPath);
        Assert.Equal(PathIdentity.Canonical(DesignerPath), first.Resolved.DesignerPath);
        Assert.Contains(PathIdentity.Canonical(DesignerPath), first.Resolved.CompilePaths);
        Assert.True(await VisualBasicSettingsMetadata.RevalidateAsync(first.Resolved.Provenance));

        await File.WriteAllTextAsync(Path.Combine(_root, "Optional.props"), "<Project />");
        Assert.False(await VisualBasicSettingsMetadata.RevalidateAsync(first.Resolved.Provenance));
        var second = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.NotNull(second.Resolved);
        await File.WriteAllTextAsync(Path.Combine(_root, "App.config"), "<configuration />");
        Assert.False(await VisualBasicSettingsMetadata.RevalidateAsync(second.Resolved.Provenance));
        var third = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(PathIdentity.Canonical(Path.Combine(_root, "App.config")), third.Resolved?.AppConfigPath);
    }

    [Theory]
    [InlineData("<Target Name=\"Custom\" BeforeTargets=\"PrepareForBuild\"><WriteLinesToFile File=\"hook-marker\" Lines=\"ran\" /></Target>")]
    [InlineData("<UsingTask TaskName=\"FindAppConfigFile\" AssemblyFile=\"custom.dll\" />")]
    [InlineData("<PropertyGroup><AppConfig>custom.config</AppConfig></PropertyGroup>")]
    public async Task CustomTargetsTasksAndExplicitConfigAreRefused(string customXml)
    {
        await WriteFixtureAsync(customXml);
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Null(result.Resolved);
        Assert.NotEqual(VisualBasicSettingsMetadataUnavailableReason.NotOwned, result.UnavailableReason);
        Assert.False(File.Exists(Path.Combine(_root, "hook-marker")));
    }

    [Fact]
    public async Task SpecialCharactersAndDuplicateItemsReachTheSdkTaskWithoutReinterpretation()
    {
        await WriteFixtureAsync("<ItemGroup><None Include=\"with%253B%3Bsemi/App.config\" /><None Include=\"with%253B%3Bsemi/App.config\" /></ItemGroup>");
        var folder = Path.Combine(_root, "with%3B;semi");
        Directory.CreateDirectory(folder);
        var appConfig = Path.Combine(folder, "App.config");
        await File.WriteAllTextAsync(appConfig, "<configuration />");

        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(PathIdentity.Canonical(appConfig), result.Resolved?.AppConfigPath);
    }

    [Fact]
    public async Task ConfigurationOverridesAreEvaluatedForTheSelectedConfiguration()
    {
        await WriteFixtureAsync("<PropertyGroup Condition=\"'$(Configuration)' == 'Release'\"><AppConfig>custom.config</AppConfig></PropertyGroup>");
        var debug = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        var release = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Release");
        Assert.NotNull(debug.Resolved);
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, release.UnavailableReason);
    }

    [Fact]
    public async Task AnExistingUnownedSettingsFileIsDistinctFromAnUnknownOwner()
    {
        await WriteFixtureAsync();
        var other = Path.Combine(Path.GetTempPath(), "basalt-unowned-" + Guid.NewGuid().ToString("N") + ".settings");
        await File.WriteAllTextAsync(other, "<SettingsFile />");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, other, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.NotOwned, result.UnavailableReason);
        File.Delete(other);
    }

    [Fact]
    public async Task CapturedGlobalPropertiesAreEscapedOnceAndRetainedByRevalidation()
    {
        await WriteFixtureAsync("<ItemGroup><None Include=\"$(BasaltSourceRoot)/App.config\" /></ItemGroup>");
        var folder = Path.Combine(_root, "with%3B;semi");
        Directory.CreateDirectory(folder);
        var appConfig = Path.Combine(folder, "App.config");
        await File.WriteAllTextAsync(appConfig, "<configuration />");
        var properties = new Dictionary<string, string>
        {
            ["Configuration"] = "Debug",
            ["BasaltSourceRoot"] = folder
        };
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug", properties);
        Assert.Equal(PathIdentity.Canonical(appConfig), result.Resolved?.AppConfigPath);
        Assert.True(await VisualBasicSettingsMetadata.RevalidateAsync(result.Resolved!.Provenance));
        properties["BasaltSourceRoot"] = "changed after capture";
        Assert.True(await VisualBasicSettingsMetadata.RevalidateAsync(result.Resolved.Provenance));
    }

    [Fact]
    public async Task UnsupportedGlobalPropertiesAreNotSilentlyIgnored()
    {
        await WriteFixtureAsync();
        var properties = new Dictionary<string, string> { ["Configuration"] = "Debug", ["UnknownOverride"] = "value" };
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug", properties);
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task LanguageServicePublishesANewImmutablePropertySnapshotOnReload()
    {
        await WriteFixtureAsync();
        using var service = new RoslynLanguageService();
        await service.OpenSolutionAsync(ProjectPath, "Debug");
        var first = service.CurrentGlobalProperties;
        Assert.NotNull(first);
        Assert.Equal("Debug", first.Configuration);
        Assert.Equal("Debug", first.Properties["Configuration"]);
        await service.ReloadAsync("Release");
        var second = service.CurrentGlobalProperties;
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.Equal("Release", second.Properties["Configuration"]);
        Assert.Equal("Debug", first.Properties["Configuration"]);
        await Assert.ThrowsAnyAsync<Exception>(() => service.OpenSolutionAsync(Path.Combine(_root, "Missing.vbproj"), "Debug"));
        Assert.Null(service.CurrentGlobalProperties);
    }

    [Fact]
    public async Task EvaluationLeavesProjectFilesUnchanged()
    {
        await WriteFixtureAsync();
        var before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.NotNull(result.Resolved);
        var after = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal));
        foreach (var path in after)
            Assert.Equal(before[path], await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task RetargetingTheOriginalSettingsAliasInvalidatesProvenance()
    {
        if (OperatingSystem.IsWindows())
            return;
        await WriteFixtureAsync();
        var alias = Path.Combine(Path.GetTempPath(), "basalt-settings-alias-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.CreateSymbolicLink(alias, SettingsPath);
            var first = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, alias, "Debug");
            Assert.NotNull(first.Resolved);
            File.Delete(alias);
            var other = Path.Combine(_root, "Other.settings");
            await File.WriteAllTextAsync(other, "<SettingsFile />");
            File.CreateSymbolicLink(alias, other);
            Assert.False(await VisualBasicSettingsMetadata.RevalidateAsync(first.Resolved.Provenance));
        }
        finally
        {
            File.Delete(alias);
        }
    }

    [Fact]
    public async Task ExplicitAppConfigWithTargetPathIsNotMistakenForNoRuntimeConfig()
    {
        await WriteFixtureAsync("<ItemGroup><AppConfigWithTargetPath Include=\"custom.config\"><TargetPath>App.dll.config</TargetPath></AppConfigWithTargetPath></ItemGroup>");
        await File.WriteAllTextAsync(Path.Combine(_root, "custom.config"), "<configuration />");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-target:PrepareForBuild", "-getItem:AppConfigWithTargetPath" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var oracle = JsonDocument.Parse(await output);
        var retained = oracle.RootElement.GetProperty("Items").GetProperty("AppConfigWithTargetPath").EnumerateArray().ToArray();
        Assert.Equal("custom.config", Assert.Single(retained).GetProperty("Identity").GetString());
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Null(result.Resolved);
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task SdkCopyTargetCanProduceRuntimeConfigWithoutAnAppConfigItem()
    {
        await WriteFixtureAsync("<ItemGroup><None Update=\"custom.config\" CopyToOutputDirectory=\"Always\" TargetPath=\"Sample.dll.config\" /></ItemGroup>");
        await File.WriteAllTextAsync(Path.Combine(_root, "custom.config"), "<configuration />");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-target:_GetCopyToOutputDirectoryItemsFromThisProject", "-getTargetResult:_GetCopyToOutputDirectoryItemsFromThisProject" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var oracle = JsonDocument.Parse(await output);
        var items = oracle.RootElement.GetProperty("TargetResults")
            .GetProperty("_GetCopyToOutputDirectoryItemsFromThisProject").GetProperty("Items").EnumerateArray();
        Assert.Contains(items, item => item.GetProperty("TargetPath").GetString() == "Sample.dll.config");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task AProjectReferenceCanSupplyRuntimeConfigThroughTheSdkCopyClosure()
    {
        await WriteFixtureAsync("<ItemGroup><ProjectReference Include=\"Child/Child.csproj\" /></ItemGroup>");
        var childDirectory = Path.Combine(_root, "Child");
        Directory.CreateDirectory(childDirectory);
        await File.WriteAllTextAsync(Path.Combine(childDirectory, "payload.txt"), "payload");
        await File.WriteAllTextAsync(Path.Combine(childDirectory, "Child.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><None Update="payload.txt" CopyToOutputDirectory="Always" TargetPath="Sample.dll.config" /></ItemGroup>
            </Project>
            """);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-target:GetCopyToOutputDirectoryItems", "-getTargetResult:GetCopyToOutputDirectoryItems", "-property:SkipResolvePackageAssets=true" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var oracle = JsonDocument.Parse(await output);
        var items = oracle.RootElement.GetProperty("TargetResults")
            .GetProperty("GetCopyToOutputDirectoryItems").GetProperty("Items").EnumerateArray();
        Assert.Contains(items, item => item.GetProperty("TargetPath").GetString() == "Sample.dll.config");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyLocalReferenceCanSupplyTheProjectsRuntimeConfigSidecar(bool explicitlyNonCopyLocal)
    {
        var privateMetadata = explicitlyNonCopyLocal ? "<Private>false</Private>" : "";
        await WriteFixtureAsync("<ItemGroup><Reference Include=\"Basalt.Tests\"><HintPath>refs/Sample.dll</HintPath>" + privateMetadata + "</Reference></ItemGroup>");
        var references = Path.Combine(_root, "refs");
        Directory.CreateDirectory(references);
        File.Copy(typeof(VisualBasicSettingsMetadataTests).Assembly.Location, Path.Combine(references, "Sample.dll"));
        await File.WriteAllTextAsync(Path.Combine(references, "Sample.dll.config"), "<configuration />");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-target:ResolveAssemblyReferences", "-getItem:ReferenceCopyLocalPaths", "-property:SkipResolvePackageAssets=true", "-property:BuildingProject=true" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var oracle = JsonDocument.Parse(await output);
        var items = oracle.RootElement.GetProperty("Items").GetProperty("ReferenceCopyLocalPaths").EnumerateArray();
        if (explicitlyNonCopyLocal)
            Assert.DoesNotContain(items, item => Path.GetFileName(item.GetProperty("Identity").GetString()) == "Sample.dll.config");
        else
            Assert.Contains(items, item => Path.GetFileName(item.GetProperty("Identity").GetString()) == "Sample.dll.config");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        if (explicitlyNonCopyLocal)
            Assert.NotNull(result.Resolved);
        else
            Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task NonCopyLocalReferenceDoesNotCopyItsResolvedDependencyOrConfigSidecar()
    {
        await WriteFixtureAsync("<ItemGroup><Reference Include=\"A\"><HintPath>refs/A.dll</HintPath><Private>false</Private></Reference></ItemGroup>");
        var references = Path.Combine(_root, "refs");
        Directory.CreateDirectory(references);
        var dependencyPath = Path.Combine(references, "B.dll");
        var primaryPath = Path.Combine(references, "A.dll");
        var runtimeReference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var dependency = VisualBasicCompilation.Create("B", [VisualBasicSyntaxTree.ParseText("Public Class BType\nEnd Class")],
            [runtimeReference], new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(dependency.Emit(dependencyPath).Success);
        var primary = VisualBasicCompilation.Create("A", [VisualBasicSyntaxTree.ParseText("Public Class AType\nPublic Value As BType\nEnd Class")],
            [runtimeReference, MetadataReference.CreateFromFile(dependencyPath)],
            new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(primary.Emit(primaryPath).Success);
        await File.WriteAllTextAsync(Path.Combine(references, "B.dll.config"), "<configuration />");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "msbuild", ProjectPath, "-noAutoResponse", "-verbosity:quiet", "-target:ResolveAssemblyReferences", "-getItem:ReferenceCopyLocalPaths,ReferenceDependencyPaths", "-property:SkipResolvePackageAssets=true", "-property:BuildingProject=true" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await errors;
        Assert.Equal(0, process.ExitCode);
        using var oracle = JsonDocument.Parse(await output);
        var items = oracle.RootElement.GetProperty("Items");
        Assert.Contains(items.GetProperty("ReferenceDependencyPaths").EnumerateArray(),
            item => Path.GetFileName(item.GetProperty("Identity").GetString()) == "B.dll");
        var copies = items.GetProperty("ReferenceCopyLocalPaths").EnumerateArray().ToArray();
        Assert.DoesNotContain(copies, item =>
            Path.GetFileName(item.GetProperty("Identity").GetString()) is "A.dll" or "B.dll" or "B.dll.config");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.NotNull(result.Resolved);
    }

    [Theory]
    [InlineData("<None Update=\"payload.txt\" CopyToOutputDirectory=\"Always\" TargetPath=\"Sample.dll.CONFIG\" />")]
    [InlineData("<None Update=\"custom.config\" CopyToPublishDirectory=\"PreserveNewest\" />")]
    [InlineData("<None Update=\"payload.txt\" CopyToOutputDirectory=\"Always\" Link=\"Sample.dll.config\" />")]
    [InlineData("<None Update=\"payload.txt\" CopyToOutputDirectory=\"Unrecognized\" />")]
    [InlineData("<Compile Update=\"My Project/Settings.Designer.vb\" CopyToOutputDirectory=\"Always\" TargetPath=\"Sample.dll.config\" />")]
    [InlineData("<EmbeddedResource Include=\"payload.txt\" CopyToOutputDirectory=\"Always\" TargetPath=\"Sample.dll.config\" />")]
    public async Task ConfigShapedOrAmbiguousCopyInputsAreRefused(string item)
    {
        await WriteFixtureAsync("<ItemGroup>" + item + "</ItemGroup>");
        await File.WriteAllTextAsync(Path.Combine(_root, "payload.txt"), "payload");
        await File.WriteAllTextAsync(Path.Combine(_root, "custom.config"), "<configuration />");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task APlainTextCopyAndNeverCopiedConfigRemainSupported()
    {
        await WriteFixtureAsync("<ItemGroup><None Update=\"payload.txt\" CopyToOutputDirectory=\"Always\" /><None Update=\"custom.config\" CopyToOutputDirectory=\"Never\" /></ItemGroup>");
        await File.WriteAllTextAsync(Path.Combine(_root, "payload.txt"), "payload");
        await File.WriteAllTextAsync(Path.Combine(_root, "custom.config"), "<configuration />");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.NotNull(result.Resolved);
        Assert.Null(result.Resolved.AppConfigPath);
    }

    [Theory]
    [InlineData("<Analyzer Include=\"custom-analyzer.dll\" />")]
    [InlineData("<AdditionalFiles Include=\"generator-input.json\" />")]
    public async Task CustomAnalyzerAndGeneratorInputsAreRefused(string item)
    {
        await WriteFixtureAsync("<ItemGroup>" + item + "</ItemGroup>");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Theory]
    [InlineData("<ItemGroup><ProjectReference Include=\"Child.vbproj\" /></ItemGroup>")]
    [InlineData("<ItemGroup><PackageReference Include=\"Synthetic.Package\" Version=\"1.0.0\" /></ItemGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(DesignTimeBuild)' != 'true'\"><DefineConstants>RUNTIME_COLLISION=True</DefineConstants></PropertyGroup>")]
    [InlineData("<PropertyGroup><RootNamespace>$([System.String]::Copy('Unsafe'))</RootNamespace></PropertyGroup>")]
    [InlineData("<PropertyGroup><Outer>Configuration</Outer><RootNamespace>$($(Outer))</RootNamespace></PropertyGroup>")]
    [InlineData("<PropertyGroup><DesignTimeBuild>true</DesignTimeBuild></PropertyGroup>")]
    public async Task UnsupportedBuildContextAndReferenceInputsAreRefused(string customXml)
    {
        await WriteFixtureAsync(customXml);
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task AManifestNamedImportOutsideTheInstalledSdkIsNotTrusted()
    {
        await WriteFixtureAsync("<Import Project=\"WorkloadManifest.targets\" />");
        await File.WriteAllTextAsync(Path.Combine(_root, "WorkloadManifest.targets"),
            "<Project><Target Name=\"Injected\" BeforeTargets=\"PrepareForBuild\" /></Project>");
        var result = await VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug");
        Assert.Null(result.Resolved);
        Assert.Equal(VisualBasicSettingsMetadataUnavailableReason.Unsupported, result.UnavailableReason);
    }

    [Fact]
    public async Task CancellationPropagatesWithoutPublishing()
    {
        await WriteFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VisualBasicSettingsMetadata.ResolveAsync(ProjectPath, SettingsPath, "Debug", cancellation.Token));
    }

    private async Task WriteFixtureAsync(string customXml = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        await File.WriteAllTextAsync(SettingsPath, "<SettingsFile />");
        await File.WriteAllTextAsync(DesignerPath, "Namespace My\nEnd Namespace");
        await File.WriteAllTextAsync(ProjectPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><RootNamespace>Sample</RootNamespace></PropertyGroup>
              <Import Project="Optional.props" Condition="Exists('Optional.props')" />
              <ItemGroup>
                <None Update="My Project/Settings.settings"><Generator>SettingsSingleFileGenerator</Generator><LastGenOutput>Settings.Designer.vb</LastGenOutput></None>
              </ItemGroup>
              {{customXml}}
            </Project>
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
