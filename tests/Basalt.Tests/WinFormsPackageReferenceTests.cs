using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Basalt.Core.Model;
using Basalt.Core.Platform;
using Basalt.Designer;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// How a project gets Basalt.WinForms: from the Basalt sources while they exist,
/// otherwise from the NuGet packages the IDE ships, restored from a folder the
/// IDE passes to restore (so no nuget.org publication is needed and the user's
/// project names no path of this machine).
/// </summary>
[Collection(WindowsDesktopCollection.Name)]
public sealed class WinFormsPackageReferenceTests : IDisposable
{
    private const string Version = "9.8.7";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "basalt-winforms-package-" + Guid.NewGuid().ToString("N"));

    public WinFormsPackageReferenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // The private NuGet cache links into the user's real cache: remove the
        // links themselves first so no recursive delete can ever follow them.
        var cache = Path.Combine(_root, "nuget-packages");
        if (Directory.Exists(cache))
        {
            foreach (var link in Directory.EnumerateFileSystemEntries(cache))
            {
                if (new DirectoryInfo(link).LinkTarget is not null)
                    Directory.Delete(link);
            }
        }

        WindowsDesktopSamples.DeleteQuietly(_root);
    }

    private BasaltWinFormsPackages Packages(string? source = null)
    {
        source ??= Path.Combine(_root, "feed");
        Directory.CreateDirectory(source);
        foreach (var packageId in new[] { "Basalt.WinForms", "Basalt.Drawing" })
        {
            var archive = Path.Combine(source, $"{packageId}.{Version}.nupkg");
            if (File.Exists(archive)) continue;

            using var package = ZipFile.Open(archive, ZipArchiveMode.Create);
            package.CreateEntry("placeholder");
        }

        return new BasaltWinFormsPackages(Version, source);
    }

    private string FakeSources()
    {
        var sources = Path.Combine(_root, "src");
        Directory.CreateDirectory(Path.Combine(sources, "Basalt.Forms"));
        File.WriteAllText(Path.Combine(sources, "Basalt.Forms", "Basalt.Forms.csproj"), "<Project />");
        return sources;
    }

    private string WriteProject(string name, string body)
    {
        var path = Path.Combine(_root, name, name + ".vbproj");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"<Project Sdk=\"Microsoft.NET.Sdk\">{body}</Project>");
        return path;
    }

    private const string WindowsProject =
        "<PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms></PropertyGroup>";

    // ---- the decision -----------------------------------------------------

    [Fact]
    public void SourcesWinWhenBothExistAndAFolderWithoutBasaltFormsIsNoSource()
    {
        var sources = FakeSources();
        var both = BasaltWinFormsReference.Resolve(sources, Packages());
        Assert.True(both.UsesSources);
        Assert.False(both.UsesPackages);

        var empty = BasaltWinFormsReference.Resolve(_root, Packages());
        Assert.True(empty.UsesPackages);

        var neither = BasaltWinFormsReference.Resolve(null, null);
        Assert.False(neither.IsAvailable);
        Assert.Throws<DirectoryNotFoundException>(() => neither.Require());
    }

    [Fact]
    public void PackagesNeedBothNupkgFilesOfTheBuiltVersion()
    {
        Assert.Null(BasaltWinFormsPackages.TryFind(_root, Version));
        File.WriteAllText(Path.Combine(_root, $"Basalt.WinForms.{Version}.nupkg"), "");
        Assert.Null(BasaltWinFormsPackages.TryFind(_root, Version));
        File.WriteAllText(Path.Combine(_root, $"Basalt.Drawing.{Version}.nupkg"), "");
        Assert.Equal(Path.GetFullPath(_root), BasaltWinFormsPackages.TryFind(_root, Version)?.Source);
        Assert.Null(BasaltWinFormsPackages.TryFind(_root, "1.0.0"));
        Assert.Null(BasaltWinFormsPackages.TryFind(_root, ""));
    }

    [Fact]
    public void TheVersionTheIdeWritesIsTheOneThePackIsVersionedWith()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "Directory.Build.props")))
            directory = Path.GetDirectoryName(directory);
        Assert.SkipWhen(directory is null, "Directory.Build.props is not above the test output.");

        var declared = XDocument.Load(Path.Combine(directory!, "Directory.Build.props"))
            .Descendants("WinFormsVersion").Single().Value;
        Assert.Equal(declared, BasaltWinFormsPackages.BuiltVersion);
    }

    // ---- the template ------------------------------------------------------

    [Fact]
    public async Task TemplateWithoutSourcesReferencesThePackageAndWritesNoMachinePath()
    {
        var packageFolder = Path.Combine(_root, "ide-packages");
        Directory.CreateDirectory(packageFolder);
        foreach (var packageId in new[] { "Basalt.WinForms", "Basalt.Drawing" })
            await File.WriteAllTextAsync(Path.Combine(packageFolder, $"{packageId}.{Version}.nupkg"), packageId);

        var generated = await SolutionTemplates.CreateAsync(
            _root, "FromPackage", ProjectTemplate.WinFormsApp,
            winForms: BasaltWinFormsReference.Resolve(null, Packages(packageFolder)));

        var text = await File.ReadAllTextAsync(generated.ProjectPath);
        var reference = Assert.Single(XDocument.Parse(text).Descendants("PackageReference"));
        Assert.Equal("Basalt.WinForms", (string?)reference.Attribute("Include"));
        Assert.Equal(Version, (string?)reference.Attribute("Version"));
        Assert.DoesNotContain("BasaltFormsPath", text, StringComparison.Ordinal);
        Assert.Empty(XDocument.Parse(text).Descendants("ProjectReference"));
        // Neither the package folder nor any other folder of this machine.
        Assert.DoesNotContain("ide-packages", text, StringComparison.Ordinal);
        Assert.Contains("$(MSBuildProjectDirectory)/BasaltWinFormsPackages", text, StringComparison.Ordinal);
        Assert.Contains("$(MSBuildProjectExtensionsPath)basalt-winforms/", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TemplateWithSourcesKeepsTheProjectReferences()
    {
        var sources = FakeSources();
        var generated = await SolutionTemplates.CreateAsync(
            _root, "FromSources", ProjectTemplate.WinFormsApp,
            winForms: BasaltWinFormsReference.Resolve(sources, Packages()));

        var project = XDocument.Load(generated.ProjectPath);
        Assert.Equal(sources, project.Descendants("BasaltFormsPath").Single().Value);
        Assert.Equal(6, project.Descendants("ProjectReference").Count());
        Assert.Empty(project.Descendants("PackageReference"));
    }

    [Fact]
    public async Task TemplateWithNeitherSourcesNorPackagesSaysHowToFixIt()
    {
        var error = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => SolutionTemplates.CreateAsync(
            _root, "Nothing", ProjectTemplate.WinFormsApp, winForms: BasaltWinFormsReference.Resolve(null, null)));
        Assert.Contains(BasaltSourceRoot.EnvironmentVariable, error.Message, StringComparison.Ordinal);
        Assert.Contains(BasaltWinFormsPackages.SourceVariable, error.Message, StringComparison.Ordinal);
    }

    // ---- the retargeting ---------------------------------------------------

    [Fact]
    public void RetargetingWithoutSourcesReferencesThePackageAndAddsTheRestoreSource()
    {
        var app = WriteProject("App", WindowsProject);
        var packages = Packages(Path.Combine(_root, "feed"));

        var result = WindowsDesktopProjectCompatibility.Resolve(app, isWindows: false, sourceRoot: null, packages);

        Assert.False(result.SourcesMissing);
        Assert.Equal(
            ["BasaltWinFormsCacheKey", "BasaltWinFormsVersion", "BeforeMicrosoftNETSdkTargets", "CustomAfterMicrosoftCommonTargets",
             "DirectoryBuildPropsPath", "RestoreAdditionalProjectSources"],
            result.Properties.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Version, result.Properties["BasaltWinFormsVersion"]);
        Assert.Equal(packages.Source, result.Properties["RestoreAdditionalProjectSources"]);
        Assert.Contains($"-p:RestoreAdditionalProjectSources={packages.Source}", result.Arguments);
    }

    [Fact]
    public void ReplacingAShippedPackageWithTheSameVersionChangesTheRetargetingCache()
    {
        var app = WriteProject("App", WindowsProject);
        var packages = Packages();
        var before = WindowsDesktopProjectCompatibility.Resolve(app, isWindows: false, sourceRoot: null, packages);
        using (var archive = ZipFile.Open(Path.Combine(packages.Source, $"Basalt.Drawing.{Version}.nupkg"), ZipArchiveMode.Update))
            archive.CreateEntry("updated");
        var after = WindowsDesktopProjectCompatibility.Resolve(app, isWindows: false, sourceRoot: null, packages);

        Assert.Equal(before.Properties["BasaltWinFormsVersion"], after.Properties["BasaltWinFormsVersion"]);
        Assert.NotEqual(before.Properties["BasaltWinFormsCacheKey"], after.Properties["BasaltWinFormsCacheKey"]);
    }

    [Fact]
    public void RetargetingPrefersTheSourcesAndDoesNotAddPackageProperties()
    {
        var app = WriteProject("App", WindowsProject);
        var result = WindowsDesktopProjectCompatibility.Resolve(app, isWindows: false, FakeSources(), Packages());

        Assert.Contains("BasaltSourceRoot", result.Properties.Keys);
        Assert.DoesNotContain("BasaltWinFormsVersion", result.Properties.Keys);
        Assert.DoesNotContain("RestoreAdditionalProjectSources", result.Properties.Keys);
    }

    [Fact]
    public void SourcesMissingIsReportedOnlyWhenThePackagesAreMissingToo()
    {
        var app = WriteProject("App", WindowsProject);
        var plain = WriteProject("Plain", "<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>");

        Assert.True(WindowsDesktopProjectCompatibility.Resolve(app, false, null, null).SourcesMissing);
        Assert.False(WindowsDesktopProjectCompatibility.Resolve(app, false, null, Packages()).SourcesMissing);
        // A project that needs nothing gets nothing, packages or not.
        Assert.Empty(WindowsDesktopProjectCompatibility.Resolve(plain, false, null, Packages()).Properties);
    }

    [Fact]
    public void ProjectThatReferencesThePackageGetsTheRestoreSourceOnEverySystem()
    {
        var generated = WriteProject("Template", $"""
            <PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            <ItemGroup><PackageReference Include="Basalt.WinForms" Version="{Version}" /></ItemGroup>
            """);
        var packages = Packages(Path.Combine(_root, "feed"));

        foreach (var isWindows in new[] { true, false })
        {
            var result = WindowsDesktopProjectCompatibility.Resolve(generated, isWindows, null, packages);
            var property = Assert.Single(result.Properties);
            Assert.Equal("RestoreAdditionalProjectSources", property.Key);
            Assert.Equal(packages.Source, property.Value);
        }

        var other = WriteProject("Other", "<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>");
        Assert.Empty(WindowsDesktopProjectCompatibility.Resolve(other, false, null, packages).Properties);
    }

    // ---- restore from the shipped packages, end to end ------------------------
    //
    // These use the .nupkg files that the build copied beside the tests from
    // artifacts/ (build/pack.sh --winforms-only), and need NuGet for Avalonia
    // like every build test here. They skip when the packages were not packed.

    private static BasaltWinFormsPackages RequireShippedPackages(bool requireFeed = false)
    {
        var packages = BasaltWinFormsPackages.TryFind();
        const string missingFeed = "No shipped WinForms and Drawing packages were found.";
        if (requireFeed)
            Assert.True(packages is not null, missingFeed);
        else
            Assert.SkipWhen(packages is null, missingFeed + " Run build/pack.sh --winforms-only, then build again.");
        return packages!;
    }

    private async Task<string> BuildAsync(string projectPath, BasaltWinFormsPackages packages, bool isWindows)
    {
        // A copy left in the global cache by an earlier pack or restore would
        // be used without ever asking the package source, and would hide a
        // restore source that is not passed. The build gets a private cache
        // that excludes Basalt's packages and links the other existing packages
        // to avoid downloading them again. Those links share dependency cache
        // entries, but the two Basalt packages must come from the shipped source.
        var previousCache = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        var privateCache = PrivateCacheWithoutBasalt(previousCache);
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", privateCache);

        try
        {
            var builder = new MsBuildBuildService
            {
                Compatibility = new WindowsDesktopCompatibilitySession(path =>
                    WindowsDesktopProjectCompatibility.Resolve(path, isWindows, sourceRoot: null, packages)),
            };
            var output = new System.Text.StringBuilder();
            builder.OutputReceived += (_, line) =>
            {
                lock (output)
                {
                    output.AppendLine(line);
                }
            };
            var result = await builder.BuildAsync(projectPath);
            Assert.True(result.Succeeded, output.ToString());
            return output.ToString();
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", previousCache);
        }
    }

    private string PrivateCacheWithoutBasalt(string? userCache)
    {
        if (string.IsNullOrEmpty(userCache))
            userCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        var cache = Path.Combine(_root, "nuget-packages");
        Directory.CreateDirectory(cache);

        if (!Directory.Exists(userCache))
            return cache;

        foreach (var package in Directory.EnumerateDirectories(userCache))
        {
            var id = Path.GetFileName(package);
            if (id is "basalt.winforms" or "basalt.drawing")
                continue;

            try
            {
                Directory.CreateSymbolicLink(Path.Combine(cache, id), package);
            }
            catch (IOException)
            {
                // Linking needs a privilege on Windows; without it the restore
                // simply downloads that package into the private cache.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }
        }

        return cache;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedProjectRestoresAndBuildsFromTheShippedPackages(bool throughProjectReference)
    {
        var packages = RequireShippedPackages();
        var generated = await SolutionTemplates.CreateAsync(
            _root, "Shipped", ProjectTemplate.WinFormsApp,
            winForms: BasaltWinFormsReference.Resolve(null, packages),
            placeProjectInSolutionDirectory: true);

        var buildTarget = generated.ProjectPath;
        if (throughProjectReference)
        {
            buildTarget = WriteProject("Consumer", """
                <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                <ItemGroup><ProjectReference Include="..\Shipped\Shipped.vbproj" /></ItemGroup>
                """);
        }

        await BuildAsync(buildTarget, packages, OperatingSystem.IsWindows());

        var assets = Path.Combine(Path.GetDirectoryName(generated.ProjectPath)!, "obj", "project.assets.json");
        Assert.Contains("Basalt.WinForms/" + packages.Version, await File.ReadAllTextAsync(assets), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    public async Task Net11SolutionRestoresNativeWinFormsAssetsThroughAProjectReference(string directoryBuildFile)
    {
        var requireNativeAssets = Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") == "1";
        var packages = RequireShippedPackages(requireFeed: requireNativeAssets);
        using var archive = ZipFile.OpenRead(Path.Combine(packages.Source, $"Basalt.WinForms.{packages.Version}.nupkg"));
        const string formsAsset = "lib/net11.0/System.Windows.Forms.dll";
        const string drawingAsset = "lib/net11.0/System.Drawing.Common.dll";
        var hasNativeAssets = archive.GetEntry(formsAsset) is not null;
        const string missingAsset = "The shipped WinForms package does not contain .NET 11 assets.";
        if (requireNativeAssets)
            Assert.True(hasNativeAssets, missingAsset);
        else
            Assert.SkipWhen(!hasNativeAssets, missingAsset);

        await File.WriteAllTextAsync(Path.Combine(_root, "global.json"),
            """{"sdk":{"version":"11.0.100","rollForward":"latestFeature"}}""");
        var library = WriteProject("FormsLibrary", """
            <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            """);
        var libraryDirectory = Path.GetDirectoryName(library)!;
        await File.WriteAllTextAsync(Path.Combine(libraryDirectory, directoryBuildFile), """
            <Project><Import Project="$(MSBuildThisFileDirectory)DesktopPackages.props" /></Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "DesktopPackages.props"), $"""
            <Project>
              <ItemGroup><PackageReference Include="Basalt.WinForms" Version="{packages.Version}" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "FormView.vb"), """
            Public Class FormView
                Inherits System.Windows.Forms.Form
            End Class
            """);
        WriteProject("SharedLibrary", "<PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>");
        var app = WriteProject("Consumer", """
            <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            <Import Project="Build/References.props" />
            """);
        var appDirectory = Path.GetDirectoryName(app)!;
        var importsDirectory = Directory.CreateDirectory(Path.Combine(appDirectory, "Build")).FullName;
        await File.WriteAllTextAsync(Path.Combine(importsDirectory, "References.props"), """
            <Project>
              <ItemGroup><ProjectReference Include="..\SharedLibrary\SharedLibrary.vbproj; ..\FormsLibrary\FormsLibrary.vbproj" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(appDirectory, "Screen.vb"), """
            Public Class Screen
                Inherits FormsLibrary.FormView
            End Class

            Public Module Program
                Public Sub Main()
                    Dim formsAssembly = GetType(Screen).BaseType.BaseType.Assembly.GetName()
                    Console.WriteLine($"{Environment.Version.Major}/{formsAssembly.Name}/{formsAssembly.Version.Major}")
                End Sub
            End Module
            """);
        var solution = Path.Combine(_root, "Consumer.slnx");
        const string solutionXml = """<Solution><Project Path="Consumer/Consumer.vbproj" /></Solution>""";
        await File.WriteAllTextAsync(solution, solutionXml);

        await BuildAsync(solution, packages, OperatingSystem.IsWindows());

        var assets = await File.ReadAllTextAsync(Path.Combine(appDirectory, "obj", "project.assets.json"));
        Assert.Contains(formsAsset, assets, StringComparison.Ordinal);
        Assert.Contains(drawingAsset, assets, StringComparison.Ordinal);
        var outputDirectory = Path.Combine(appDirectory, "bin", "Debug", "net11.0");
        Assert.True(File.Exists(Path.Combine(outputDirectory, "Consumer.dll")));

        AssertPackagedAssembly(archive, formsAsset, outputDirectory);
        using var drawingArchive = ZipFile.OpenRead(
            Path.Combine(packages.Source, $"Basalt.Drawing.{packages.Version}.nupkg"));
        AssertPackagedAssembly(drawingArchive, drawingAsset, outputDirectory);
        Assert.Equal("11/System.Windows.Forms/11", (await RunConsumerAsync(app)).Trim());
        Assert.Equal(solutionXml, await File.ReadAllTextAsync(solution));
    }

    private static void AssertPackagedAssembly(ZipArchive archive, string asset, string outputDirectory)
    {
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry(asset));
        using var packagedAssembly = entry.Open();
        using var builtAssembly = File.OpenRead(Path.Combine(outputDirectory, entry.Name));
        Assert.Equal(SHA256.HashData(packagedAssembly), SHA256.HashData(builtAssembly));
    }

    [Theory]
    [InlineData("net10.0", 10)]
    [InlineData("net11.0", 11)]
    public async Task PackageConsumerRunsVisualBasicGeneratedSettings(string framework, int runtimeMajor)
    {
        var requiresNativeAssets = Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") == "1";
        var packages = RequireShippedPackages(requireFeed: requiresNativeAssets);
        using var formsArchive = ZipFile.OpenRead(Path.Combine(packages.Source, $"Basalt.WinForms.{packages.Version}.nupkg"));
        var formsAsset = $"lib/{framework}/System.Windows.Forms.dll";
        var drawingAsset = $"lib/{framework}/System.Drawing.Common.dll";
        if (runtimeMajor == 11)
        {
            const string missingAsset = "The shipped WinForms package does not contain .NET 11 assets.";
            var containsNativeAsset = formsArchive.GetEntry(formsAsset) is not null;
            if (requiresNativeAssets)
                Assert.True(containsNativeAsset, missingAsset);
            else
                Assert.SkipWhen(!containsNativeAsset, missingAsset);

            await File.WriteAllTextAsync(Path.Combine(_root, "global.json"),
                """{"sdk":{"version":"11.0.100","rollForward":"latestFeature"}}""");
        }

        // Keep the nonce within ConfigurationManager's truncated company name.
        var company = "BSP_" + Guid.NewGuid().ToString("N")[..16];
        var settingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), company);
        Assert.False(Directory.Exists(settingsDirectory));

        var project = WriteProject("SettingsConsumer", $"""
            <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>{framework}</TargetFramework><Company>{company}</Company></PropertyGroup>
            <ItemGroup><PackageReference Include="Basalt.WinForms" Version="{packages.Version}" /></ItemGroup>
            """);
        var source = Path.Combine(Path.GetDirectoryName(project)!, "Program.vb");
        await File.WriteAllTextAsync(source, SettingsConsumerSource);
        var originalProject = await File.ReadAllBytesAsync(project);
        var originalSource = await File.ReadAllBytesAsync(source);

        await BuildAsync(project, packages, OperatingSystem.IsWindows());
        var outputDirectory = Path.Combine(Path.GetDirectoryName(project)!, "bin", "Debug", framework);
        AssertPackagedAssembly(formsArchive, formsAsset, outputDirectory);
        using var drawingArchive = ZipFile.OpenRead(Path.Combine(packages.Source, $"Basalt.Drawing.{packages.Version}.nupkg"));
        AssertPackagedAssembly(drawingArchive, drawingAsset, outputDirectory);
        try
        {
            var output = await RunConsumerAsync(project);

            Assert.Contains($"Runtime={runtimeMajor}", output, StringComparison.Ordinal);
            Assert.Contains("Default=Guest", output, StringComparison.Ordinal);
            Assert.Contains("Updated=Ada", output, StringComparison.Ordinal);
            Assert.Contains("Persisted=Ada", output, StringComparison.Ordinal);
            Assert.Contains("Reopened=Ada", await RunConsumerAsync(project, "read"), StringComparison.Ordinal);
            Assert.Equal(originalProject, await File.ReadAllBytesAsync(project));
            Assert.Equal(originalSource, await File.ReadAllBytesAsync(source));
        }
        finally
        {
            // Both processes share this test's unique settings directory.
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    private static async Task<string> RunConsumerAsync(string project, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("--no-build");
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(project);
        if (arguments.Length > 0)
        {
            startInfo.ArgumentList.Add("--");
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(), standardOutput, standardError)
                .WaitAsync(TimeSpan.FromMinutes(1));
            var output = await standardOutput;
            var error = await standardError;
            Assert.True(process.ExitCode == 0, output + error);
            return output;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private const string SettingsConsumerSource = """
        Namespace My
            <Global.System.Runtime.CompilerServices.CompilerGeneratedAttribute(), _
             Global.System.CodeDom.Compiler.GeneratedCodeAttribute("Microsoft.VisualStudio.Editors.SettingsDesigner.SettingsSingleFileGenerator", "17.0.0.0")> _
            Partial Friend NotInheritable Class MySettings
                Inherits Global.System.Configuration.ApplicationSettingsBase

                Private Shared defaultInstance As MySettings = CType(Global.System.Configuration.ApplicationSettingsBase.Synchronized(New MySettings()), MySettings)

                Public Shared ReadOnly Property [Default]() As MySettings
                    Get
                        Return defaultInstance
                    End Get
                End Property

                <Global.System.Configuration.UserScopedSettingAttribute(), _
                 Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
                 Global.System.Configuration.DefaultSettingValueAttribute("Guest")> _
                Public Property UserName() As String
                    Get
                        Return CType(Me("UserName"), String)
                    End Get
                    Set
                        Me("UserName") = value
                    End Set
                End Property
            End Class

            <Global.Microsoft.VisualBasic.HideModuleNameAttribute(), _
             Global.System.Diagnostics.DebuggerNonUserCodeAttribute(), _
             Global.System.Runtime.CompilerServices.CompilerGeneratedAttribute()> _
            Friend Module MySettingsProperty
                ReadOnly Property Settings() As Global.SettingsConsumer.My.MySettings
                    Get
                        Return Global.SettingsConsumer.My.MySettings.Default
                    End Get
                End Property
            End Module
        End Namespace

        Public Module Program
            Public Sub Main(args As String())
                Dim company = Global.System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(
                    GetType(Global.System.Reflection.AssemblyCompanyAttribute), False)
                Dim companyName = DirectCast(company(0), Global.System.Reflection.AssemblyCompanyAttribute).Company
                Dim companyRoot = Global.System.IO.Path.GetFullPath(Global.System.IO.Path.Combine(
                    Global.System.Environment.GetFolderPath(Global.System.Environment.SpecialFolder.LocalApplicationData), companyName))
                Dim configurationPath = Global.System.IO.Path.GetFullPath(
                    Global.System.Configuration.ConfigurationManager.OpenExeConfiguration(
                        Global.System.Configuration.ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath)
                Dim pathComparison = If(Global.System.OperatingSystem.IsWindows(),
                    Global.System.StringComparison.OrdinalIgnoreCase, Global.System.StringComparison.Ordinal)
                If Not configurationPath.StartsWith(companyRoot & Global.System.IO.Path.DirectorySeparatorChar, pathComparison) Then
                    Throw New Global.System.InvalidOperationException("Settings path is outside the fresh company directory: " & configurationPath)
                End If
                If args.Length = 1 AndAlso args(0) = "read" Then
                    Global.System.Console.WriteLine("Reopened=" & My.Settings.UserName)
                    Return
                End If
                If Global.System.IO.Directory.Exists(companyRoot) Then
                    Throw New Global.System.InvalidOperationException("Settings company directory already exists: " & companyRoot)
                End If

                Global.System.Console.WriteLine("Runtime=" & Global.System.Environment.Version.Major)
                Global.System.Console.WriteLine("Default=" & My.Settings.UserName)
                My.Settings.UserName = "Ada"
                Global.System.Console.WriteLine("Updated=" & My.Settings.UserName)
                My.Settings.Save()
                If Not Global.System.IO.File.Exists(configurationPath) Then
                    Throw New Global.System.InvalidOperationException("Save did not create the expected user configuration file.")
                End If
                My.Settings.UserName = "Unsaved"
                My.Settings.Reload()
                Global.System.Console.WriteLine("Persisted=" & My.Settings.UserName)
            End Sub
        End Module
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VisualStudioProjectIsRetargetedOntoTheShippedPackages(bool centralVersions)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        var packages = RequireShippedPackages();
        var project = WriteProject("VsApp", WindowsProject);
        var centralFile = Path.Combine(_root, "Directory.Packages.props");
        const string centralMarkup = """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Basalt.WinForms" Version="9.8.7" />
                <PackageVersion Include="Basalt.Drawing" Version="0.0.1" />
              </ItemGroup>
            </Project>
            """;
        if (centralVersions) await File.WriteAllTextAsync(centralFile, centralMarkup);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "Form1.vb"), """
            Imports System.Windows.Forms

            Public Class Form1
                Inherits Form

                Public Sub New()
                    Controls.Add(New Button())
                End Sub

                <STAThread>
                Public Shared Sub Main()
                    Application.Run(New Form1())
                End Sub
            End Class
            """);
        var original = await File.ReadAllBytesAsync(project);

        await BuildAsync(project, packages, isWindows: false);

        Assert.Equal(original, await File.ReadAllBytesAsync(project));
        if (centralVersions) Assert.Equal(centralMarkup, await File.ReadAllTextAsync(centralFile));
        var assets = Path.Combine(Path.GetDirectoryName(project)!, "obj", "basalt", "project.assets.json");
        var assetsText = await File.ReadAllTextAsync(assets);
        Assert.Contains("Basalt.WinForms/" + packages.Version, assetsText, StringComparison.Ordinal);
        Assert.Contains("Basalt.Drawing/" + packages.Version, assetsText, StringComparison.Ordinal);
        using var assetsDocument = JsonDocument.Parse(assetsText);
        var cache = Assert.Single(assetsDocument.RootElement.GetProperty("packageFolders").EnumerateObject()).Name;
        var expectedCache = Path.Combine(Path.GetDirectoryName(project)!, "obj", "basalt-winforms", packages.CacheKey());
        Assert.True(PathIdentity.Same(Path.TrimEndingDirectorySeparator(cache), expectedCache), cache);
    }
}
