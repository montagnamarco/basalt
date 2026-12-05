using Basalt.Core.Model;
using Basalt.Designer;
using Basalt.Workspace;
using Basalt.Workspace.Immediate;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

namespace Basalt.Tests;

/// <summary>
/// Generated solutions must build: a template that produces invalid code is
/// worse than not having one at all.
/// </summary>
public sealed class SolutionTemplatesTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-sln", Guid.NewGuid().ToString("N"));

    public SolutionTemplatesTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(ProjectTemplate.RazorPagesNet11)]
    [InlineData(ProjectTemplate.MvcNet11)]
    [InlineData(ProjectTemplate.BlazorNet11)]
    public Task RazorNet11TemplatesBuildTheGeneratedProject(ProjectTemplate template) =>
        AssertRazorTemplateBuildsAsync(template, "net11.0");

    [Theory]
    [InlineData(ProjectTemplate.RazorPages)]
    [InlineData(ProjectTemplate.Mvc)]
    [InlineData(ProjectTemplate.Blazor)]
    public Task RazorNet10TemplatesBuildTheGeneratedProject(ProjectTemplate template) =>
        AssertRazorTemplateBuildsAsync(template, "net10.0");

    private async Task AssertRazorTemplateBuildsAsync(ProjectTemplate template, string targetFramework)
    {
        if (targetFramework == "net11.0")
            await SdkBuildFixture.PinAsync(_root);
        const string name = "RazorProbe";
        var result = await SolutionTemplates.CreateAsync(_root, name, template);
        var projectPath = result.ProjectPath;
        var project = XDocument.Load(projectPath);
        Assert.Equal("Microsoft.NET.Sdk.Web", (string?)project.Root?.Attribute("Sdk"));
        Assert.Equal(targetFramework, Assert.Single(project.Descendants("TargetFramework")).Value);

        var feed = Environment.GetEnvironmentVariable("BASALT_RAZORVB_PACKAGES");
        var usesBundledPackages = !string.IsNullOrWhiteSpace(feed);
        var usesAspNetCore = template is not (ProjectTemplate.Blazor or ProjectTemplate.BlazorNet11);
        if (usesBundledPackages)
        {
            Assert.Empty(project.Descendants("ProjectReference"));
            var originalDirectory = Path.GetDirectoryName(result.SolutionPath)!;
            var movedDirectory = Path.Combine(_root, "Moved project & feed");
            Directory.Move(originalDirectory, movedDirectory);
            projectPath = Path.Combine(movedDirectory, Path.GetRelativePath(originalDirectory, projectPath));

            var packageDirectory = Path.Combine(Path.GetDirectoryName(projectPath)!, "BasaltRazorPackages");
            var archives = Directory.GetFiles(packageDirectory, "*.nupkg");
            Assert.Equal(usesAspNetCore ? 2 : 1, archives.Length);
            foreach (var archive in archives)
                Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(feed!, Path.GetFileName(archive))),
                    await File.ReadAllBytesAsync(archive));
        }

        var builder = new MsBuildBuildService();
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        builder.OutputReceived += (_, line) => output.Enqueue(line);
        var build = await builder.BuildAsync(projectPath);
        Assert.True(build.Succeeded, string.Join(Environment.NewLine, output));

        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var runtimeConfig = Path.Combine(projectDirectory,
            "bin", "Debug", targetFramework, $"{name}.runtimeconfig.json");
        using var configuration = JsonDocument.Parse(await File.ReadAllTextAsync(runtimeConfig));
        Assert.Equal(targetFramework, configuration.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString());
        if (usesAspNetCore || usesBundledPackages)
        {
            using var assets = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(projectDirectory, "obj", "project.assets.json")));
            if (usesBundledPackages)
            {
                var cacheRoot = Path.Combine(projectDirectory, "obj", "basalt-razor");
                var cache = Assert.Single(Directory.EnumerateDirectories(cacheRoot));
                Assert.Contains(assets.RootElement.GetProperty("packageFolders").EnumerateObject(),
                    folder => PathIdentity.Same(folder.Name, cache));
            }

            if (usesAspNetCore)
                AssertRazorRuntimeAsset(assets.RootElement, targetFramework, usesBundledPackages);
        }

        if (usesBundledPackages)
        {
            await AssertRazorPublishOutputAsync(projectPath, name, usesAspNetCore, "Debug");
            var published = await AssertRazorPublishOutputAsync(projectPath, name, usesAspNetCore, "Release");
            var expectedMarkup = template switch
            {
                ProjectTemplate.RazorPages or ProjectTemplate.RazorPagesNet11 => "Pages are .vbhtml templates",
                ProjectTemplate.Mvc or ProjectTemplate.MvcNet11 => "Rendered by a controller from a .vbhtml view.",
                _ => "Aggiungi"
            };
            await AssertPublishedRazorPageAsync(published, name, expectedMarkup);
        }
    }

    private static void AssertRazorRuntimeAsset(JsonElement assets, string targetFramework, bool usesBundledPackages)
    {
        var dependencies = assets.GetProperty("targets").GetProperty(targetFramework);
        var aspNetCore = Assert.Single(dependencies.EnumerateObject(),
            dependency => dependency.Name.StartsWith("Basalt.Razor.Vb.AspNetCore/", StringComparison.Ordinal)).Value;
        if (usesBundledPackages)
            Assert.True(aspNetCore.GetProperty("runtime").TryGetProperty(
                $"lib/{targetFramework}/Basalt.Razor.Vb.AspNetCore.dll", out _));
        else
            Assert.Equal($".NETCoreApp,Version=v{targetFramework["net".Length..]}",
                aspNetCore.GetProperty("framework").GetString());
    }

    private async Task<string> AssertRazorPublishOutputAsync(
        string projectPath, string name, bool usesAspNetCore, string configuration)
    {
        var publishDirectory = Path.Combine(_root, $"Published {configuration} application");
        var physicalDirectory = PathIdentity.Canonical(Path.GetDirectoryName(projectPath)!);
        var physicalProjectPath = Path.Combine(physicalDirectory, Path.GetFileName(projectPath));
        var startInfo = DotnetProcess.CreateStartInfo(physicalDirectory);
        foreach (var argument in new[] { "publish", physicalProjectPath, "-c", configuration, "-o", publishDirectory })
            startInfo.ArgumentList.Add(argument);
        if (configuration == "Debug")
            startInfo.ArgumentList.Add("--no-restore");

        var publish = await ChildProcessRunner.RunAsync(startInfo, TimeSpan.FromMinutes(2));
        Assert.True(publish.ExitCode == 0, publish.Output + publish.Error);
        Assert.True(File.Exists(Path.Combine(publishDirectory, $"{name}.dll")));
        Assert.Equal(usesAspNetCore, File.Exists(Path.Combine(publishDirectory, "Basalt.Razor.Vb.AspNetCore.dll")));
        Assert.Empty(Directory.EnumerateFiles(publishDirectory, "*.nupkg", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(publishDirectory, "Basalt.Razor.Vb.Generator.dll", SearchOption.AllDirectories));
        return publishDirectory;
    }

    private static async Task AssertPublishedRazorPageAsync(string publishDirectory, string name, string expectedMarkup)
    {
        var startInfo = DotnetProcess.CreateStartInfo(publishDirectory);
        startInfo.ArgumentList.Add($"{name}.dll");
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:0");
        startInfo.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        using var server = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var error = server.StandardError.ReadToEndAsync(timeout.Token);
        var output = new List<string>();
        try
        {
            const string listeningPrefix = "Now listening on: ";
            while (await server.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                output.Add(line);
                var separator = line.IndexOf(listeningPrefix, StringComparison.Ordinal);
                if (separator < 0) continue;

                var address = line[(separator + listeningPrefix.Length)..].Trim();
                using var client = new HttpClient();
                var html = await client.GetStringAsync(address, timeout.Token);
                Assert.Contains(expectedMarkup, html, StringComparison.Ordinal);
                return;
            }

            Assert.Fail(string.Join(Environment.NewLine, output) + await error);
        }
        finally
        {
            if (!server.HasExited)
                server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }

    [Theory]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.WebApi)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.WebApp)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.AvaloniaApp)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.ConsoleApp)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.ClassLibrary)]
    public async Task LaSoluzioneGenerataCompila(SourceLanguage language, ProjectTemplate template)
    {
        var name = $"Prova{language}{template}";
        var created = await SolutionTemplates.CreateAsync(_root, name, template);

        Assert.True(File.Exists(created.SolutionPath));
        Assert.True(File.Exists(created.ProjectPath));

        var build = await new MsBuildBuildService().BuildAsync(created.ProjectPath);

        var errori = build.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString());

        Assert.True(build.Succeeded, $"Compilazione non riuscita:\n{string.Join('\n', errori)}");
    }

    [Theory]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.WebApi)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.RazorPages)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.Mvc)]
    [InlineData(SourceLanguage.VisualBasic, ProjectTemplate.WebApp)]
    public async Task IWebTemplateProduconoIFileDiSupporto(
        SourceLanguage language, ProjectTemplate template)
    {
        // Every web project needs configuration and launch settings to run.
        var name = $"Support{language}{template}";
        var created = await SolutionTemplates.CreateAsync(_root, name, template);

        var directory = Path.GetDirectoryName(created.ProjectPath)!;

        Assert.True(File.Exists(Path.Combine(directory, "appsettings.json")));
        // dotnet run reads a Visual Basic project's launch settings from My Project.
        Assert.True(File.Exists(Path.Combine(directory, "My Project", "launchSettings.json")));
        Assert.True(Directory.Exists(Path.Combine(directory, "wwwroot")));
    }

    [Theory]
    [InlineData(ProjectTemplate.WebApi)]
    [InlineData(ProjectTemplate.RazorPages)]
    [InlineData(ProjectTemplate.Mvc)]
    [InlineData(ProjectTemplate.WebApp)]
    public async Task IProgettiWebUsanoIlSdkWeb(ProjectTemplate template)
    {
        var created = await SolutionTemplates.CreateAsync(
            _root, $"Sdk{template}", template);

        var project = await File.ReadAllTextAsync(created.ProjectPath);

        Assert.Contains("Microsoft.NET.Sdk.Web", project);

        // The Web SDK infers the output type; declaring it fights the SDK.
        Assert.DoesNotContain("<OutputType>", project);
    }

    [Theory]
    [InlineData(ProjectTemplate.RazorPages)]
    [InlineData(ProjectTemplate.Mvc)]
    public async Task IProgettiVbConViewCollegatoIlGeneratoreVbHtml(ProjectTemplate template)
    {
        // Razor emits C# only, so a Visual Basic project needs our generator
        // to compile its templates.
        var created = await SolutionTemplates.CreateAsync(
            _root, $"VbViews{template}", template);

        var project = await File.ReadAllTextAsync(created.ProjectPath);

        Assert.Contains("Basalt.Razor.Vb.Generator", project);
        Assert.Contains("OutputItemType=\"Analyzer\"", project);
        Assert.Contains("AdditionalFiles", project);

        var directory = Path.GetDirectoryName(created.ProjectPath)!;
        Assert.NotEmpty(Directory.GetFiles(directory, "*.vbhtml", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task IlTemplateAvaloniaProduceUnaFinestraApribileNelDesigner()
    {
        var created = await SolutionTemplates.CreateAsync(
            _root, "AppConFinestra", ProjectTemplate.AvaloniaApp);

        Assert.NotNull(created.MainWindowXamlPath);
        Assert.True(File.Exists(created.MainWindowXamlPath));

        // The code-behind must be VB, like the project.
        Assert.True(File.Exists($"{created.MainWindowXamlPath}.vb"));

        var document = Basalt.Designer.Model.XamlDocument.Load(created.MainWindowXamlPath!);
        Assert.Equal("AppConFinestra.MainWindow", document.ClassName);
    }

    [Fact]
    public async Task RifiutaUnaCartellaGiaPopolata()
    {
        await SolutionTemplates.CreateAsync(
            _root, "Doppia", ProjectTemplate.ClassLibrary);

        await Assert.ThrowsAsync<IOException>(() => SolutionTemplates.CreateAsync(
            _root, "Doppia", ProjectTemplate.ClassLibrary));
    }

    /// <summary>
    /// A project named differently from its solution — the dialog's
    /// "Solution name" field edited apart from "Name" — sits in its own
    /// subfolder under the solution's, the way Visual Studio lays a new
    /// solution out, and the .sln refers to it there under its own name.
    /// </summary>
    [Fact]
    public async Task AProjectNamedDifferentlyFromItsSolutionSitsInItsOwnFolder()
    {
        var created = await SolutionTemplates.CreateAsync(
            _root, "MySolution", ProjectTemplate.ClassLibrary, projectName: "MyProject");

        var root = Path.Combine(_root, "MySolution");

        Assert.Equal(Path.Combine(root, "MySolution.sln"), created.SolutionPath);
        Assert.Equal(Path.Combine(root, "MyProject", "MyProject.vbproj"), created.ProjectPath);
        Assert.True(File.Exists(created.SolutionPath));
        Assert.True(File.Exists(created.ProjectPath));

        var solution = await File.ReadAllTextAsync(created.SolutionPath);

        // The .sln format always uses backslashes in its paths, regardless
        // of the platform that wrote it.
        Assert.Contains(@"MyProject\MyProject.vbproj", solution);

        // The project is listed under its own name, not the solution's.
        Assert.Contains("\"MyProject\"", solution);
    }

    /// <summary>
    /// "Place solution and project in the same directory" collapses the
    /// usual extra subfolder: both files end up side by side, and the
    /// relative path the .sln records is just the project file's name.
    /// </summary>
    [Fact]
    public async Task PlacingTheProjectInTheSolutionDirectoryPutsBothFilesTogether()
    {
        var created = await SolutionTemplates.CreateAsync(
            _root, "SameDir", ProjectTemplate.ClassLibrary,
            projectName: "SameDir", placeProjectInSolutionDirectory: true);

        var root = Path.Combine(_root, "SameDir");

        Assert.Equal(root, Path.GetDirectoryName(created.ProjectPath));
        Assert.Equal(root, Path.GetDirectoryName(created.SolutionPath));

        var solution = await File.ReadAllTextAsync(created.SolutionPath);

        Assert.Contains("\"SameDir.vbproj\"", solution);

        // No subfolder in the relative path: just the project file's name.
        Assert.DoesNotContain(@"SameDir\SameDir.vbproj", solution);
    }

    [Fact]
    public async Task IlFileSolutionRiferisceIlProgettoConIlGuidDelLinguaggio()
    {
        var vb = await SolutionTemplates.CreateAsync(
            _root, "SlnVb", ProjectTemplate.ClassLibrary);

        var contenuto = await File.ReadAllTextAsync(vb.SolutionPath);

        // VB.NET project type GUID as defined by Visual Studio.
        Assert.Contains("F184B08F-C81C-45F6-A57F-5ABD9991F28F", contenuto);
        Assert.Contains("SlnVb.vbproj", contenuto);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task TheBlazorTemplateWritesAComponentAndHostsIt()
    {
        var result = await SolutionTemplates.CreateAsync(
            _root, "Sito", ProjectTemplate.Blazor);

        var directory = Path.GetDirectoryName(result.ProjectPath)!;

        Assert.True(File.Exists(Path.Combine(directory, "Components", "Home.vbrazor")));

        var project = File.ReadAllText(result.ProjectPath);

        // Declared in the project rather than left to the package's props:
        // those are imported for a PackageReference and not for a project
        // one, so a .vbrazor reached the compiler as nothing at all and the
        // component was never generated.
        Assert.Contains("*.vbrazor", project);

        var program = File.ReadAllText(Path.Combine(directory, "Program.vb"));

        // Without the root namespace, which the project deliberately leaves
        // empty: Visual Basic prepends RootNamespace to every Namespace
        // statement, so naming it here would look for Sito.Sito.Components.
        Assert.Contains("Global.Components.Home", program);

        // And the antiforgery middleware, without which a component answers
        // 500 and the error names middleware rather than the page.
        Assert.Contains("UseAntiforgery", program);
    }
}
