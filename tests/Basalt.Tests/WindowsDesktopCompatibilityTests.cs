using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Core.Platform;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Basalt.Workspace.Immediate;

namespace Basalt.Tests;

/// <summary>
/// Every class that builds the Basalt projects in place runs one at a time.
///
/// A retargeted project references Basalt.Forms and its siblings from the
/// source tree and builds them there, into their own obj and bin. Two builds
/// of the same project at once race on those files. These tests also need
/// NuGet (Avalonia and the other packages of Basalt.Forms): offline they work
/// only with a warm package cache.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WindowsDesktopCollection
{
    public const string Name = "WindowsDesktop";
}

/// <summary>
/// Windows desktop projects written by Visual Studio, built unmodified on
/// macOS and Linux by retargeting them onto Basalt.Forms at build time.
///
/// The inputs are four real projects from https://github.com/dotnet/samples
/// (tests/Basalt.Tests/Fixtures/VisualStudio). Each is copied to a temporary
/// folder and built once for the whole class; the tests then read what the
/// build left behind. On Windows the real WinForms is used and there is
/// nothing to test.
/// </summary>
[Collection(WindowsDesktopCollection.Name)]
public sealed class WindowsDesktopCompatibilityTests : IClassFixture<WindowsDesktopSamples>
{
    private readonly WindowsDesktopSamples _samples;

    public WindowsDesktopCompatibilityTests(WindowsDesktopSamples samples) => _samples = samples;

    public static TheoryData<string> SampleNames => [.. WindowsDesktopSamples.Projects.Keys];

    public static TheoryData<string> DesignerFiles =>
        [.. WindowsDesktopSamples.FindDesignerFiles()];

    // The samples are built only where the Basalt sources are (see
    // WindowsDesktopSamples.InitializeAsync): without them every test that
    // reads a build skips instead of failing.
    private static void RequireUnix()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void SampleBuildsWithoutErrors(string name)
    {
        RequireUnix();
        var build = _samples.Built[name];
        Assert.True(build.Result.Succeeded, build.Output);
        Assert.DoesNotContain(build.Result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void BuildDoesNotModifyTheProjectFile(string name)
    {
        RequireUnix();
        var build = _samples.Built[name];
        Assert.Equal(build.ProjectBytesBefore, File.ReadAllBytes(build.ProjectPath));
        // The project still says what Visual Studio wrote.
        Assert.Contains("-windows", File.ReadAllText(build.ProjectPath), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void OutputGoesToBinBasaltAndNothingIsWrittenInTheBasaltSources(string name)
    {
        RequireUnix();
        var build = _samples.Built[name];
        var projectDirectory = Path.GetDirectoryName(build.ProjectPath)!;
        var output = Assert.IsType<string>(build.Result.OutputAssemblyPath);
        var expected = Path.GetFullPath(Path.Combine(projectDirectory, "bin", "basalt")) + Path.DirectorySeparatorChar;
        Assert.StartsWith(expected, Path.GetFullPath(output));
        Assert.Contains($"{Path.DirectorySeparatorChar}net10.0{Path.DirectorySeparatorChar}", output);
        Assert.True(Directory.Exists(Path.Combine(projectDirectory, "obj", "basalt")));

        // A Windows build of the same folder keeps its own bin\Debug and obj\Debug.
        Assert.False(Directory.Exists(Path.Combine(projectDirectory, "bin", "Debug")));
        Assert.False(Directory.Exists(Path.Combine(projectDirectory, "obj", "Debug")));

        Assert.Equal(build.SourceArtifactsBefore, build.SourceArtifactsAfter);
    }

    [Theory]
    [MemberData(nameof(DesignerFiles))]
    public void DesignerFileRoundTripsByteForByte(string relativePath)
    {
        // Not Unix-only: the designer model is plain parsing.
        var path = Path.Combine(WindowsDesktopSamples.FixturesRoot, relativePath);
        var original = File.ReadAllBytes(path);
        var bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom);

        var text = File.ReadAllText(path);
        var document = new WinFormsDesignerDocument(text);
        Assert.NotEmpty(document.ClassName);
        Assert.Equal(text, document.Source);
        Assert.Equal(original, encoding.GetPreamble().Concat(encoding.GetBytes(document.Source)).ToArray());
    }

    [AvaloniaTheory]
    [InlineData(false, "Debug")]
    [InlineData(true, "Debug")]
    [InlineData(true, "Verification")]
    [InlineData(true, "Verification", "Release")]
    [InlineData(true, "Verification", "Release", "net11.0")]
    public async Task ADesignerEditInTheVisualStudioFixtureBuildsWithoutRewritingTheProject(
        bool linkForm, string configuration, string? mappedConfiguration = null, string portableFramework = "net10.0")
    {
        var winForms = RequireFixtureWinFormsReference();
        const string sample = "formatting-utility";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var solution = Path.ChangeExtension(project, ".sln");
        if (portableFramework == "net11.0")
        {
            var (exitCode, installedSdks) = await RunDotnetAsync(copy.Root, ["--list-sdks"]);
            Assert.Equal(0, exitCode);
            Assert.SkipWhen(!installedSdks.Split('\n').Any(line => line.StartsWith("11.0.", StringComparison.Ordinal)),
                "The .NET 11 SDK is required for the native target.");

            var projectText = await File.ReadAllTextAsync(project);
            await File.WriteAllTextAsync(project, projectText.Replace("net6.0-windows", "net11.0-windows",
                StringComparison.Ordinal));
        }

        if (configuration != "Debug")
        {
            var solutionText = await File.ReadAllTextAsync(solution);
            solutionText = solutionText.Replace("Debug|", configuration + "|", StringComparison.Ordinal);
            if (mappedConfiguration is not null)
            {
                solutionText = solutionText.Replace($"ActiveCfg = {configuration}|", $"ActiveCfg = {mappedConfiguration}|",
                    StringComparison.Ordinal);
                solutionText = solutionText.Replace($"Build.0 = {configuration}|", $"Build.0 = {mappedConfiguration}|",
                    StringComparison.Ordinal);
            }

            await File.WriteAllTextAsync(solution, solutionText);
        }

        var designerPath = linkForm ? LinkFixtureForm(copy.Root, project) : Path.Combine(copy.Root, "vb", "Form1.Designer.vb");
        var verifyWindow = portableFramework == "net11.0" && ShouldVerifyWindowLaunch();
        var launchMarker = Path.Combine(Path.GetDirectoryName(project)!, "window-shown.txt");
        var formSource = Path.Combine(Path.GetDirectoryName(designerPath)!, "Form1.vb");
        if (verifyWindow) await AddWindowProbeAsync(formSource);

        var projectBytes = await File.ReadAllBytesAsync(project);
        var solutionBytes = await File.ReadAllBytesAsync(solution);
        var originalBytes = await File.ReadAllBytesAsync(designerPath);
        var resourcesPath = Path.Combine(Path.GetDirectoryName(project)!, "Resources.resx");
        var resourceDesignerPath = Path.Combine(Path.GetDirectoryName(project)!, "Resources.Designer.vb");
        var formSourceBytes = await File.ReadAllBytesAsync(formSource);
        var resourcesBytes = await File.ReadAllBytesAsync(resourcesPath);
        var resourceDesignerBytes = await File.ReadAllBytesAsync(resourceDesignerPath);
        const string caption = "Basalt cross-platform designer edit";
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        viewModel.FormatOnSave = false;
        await viewModel.OpenSolutionAsync(solution);
        Assert.Equal(configuration, viewModel.Configuration);
        Assert.Equal(new[] { configuration, "Release" }, viewModel.BuildConfigurations);

        SolutionTreeNode? linkedDesigner = null;
        if (linkForm)
        {
            Assert.True(viewModel.Explorer.SelectPath(designerPath));
            linkedDesigner = Assert.IsType<SolutionTreeNode>(viewModel.Explorer.SelectedNode);
            Assert.True(linkedDesigner.IsLinked);
        }

        if (linkedDesigner is null)
            await viewModel.OpenFileAsync(designerPath, inDesigner: true);
        else
            await viewModel.OpenExplorerDesignerAsync(linkedDesigner);

        var session = await WaitForDesignerSessionAsync(host);
        if (linkForm) Assert.Equal(project, viewModel.ActiveDocument!.OwningProjectPath);
        await session.SetPropertyAsync(session.Form, "Text", caption);
        Assert.Equal(caption, session.Form.Text);
        await viewModel.SaveCommand.ExecuteAsync(null);

        var savedBytes = await File.ReadAllBytesAsync(designerPath);
        Assert.Equal(originalBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble),
            savedBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Contains(caption, await File.ReadAllTextAsync(designerPath));

        var savedSession = viewModel.CaptureSession();
        viewModel.CloseActiveDocument();
        await host.SettleAsync();
        await viewModel.RestoreSessionAsync(savedSession);
        var reopened = await WaitForDesignerSessionAsync(host);
        Assert.NotSame(session, reopened);
        Assert.Equal(caption, reopened.Form.Text);
        if (linkedDesigner is not null)
        {
            Assert.Equal(project, viewModel.ActiveDocument!.OwningProjectPath);
            await viewModel.OpenExplorerDesignerAsync(linkedDesigner);
            Assert.Same(reopened, await WaitForDesignerSessionAsync(host));
        }

        await viewModel.OpenFileAsync(designerPath);
        var designerCode = Assert.IsType<EditorDocumentViewModel>(viewModel.ActiveDocument);
        Assert.False(designerCode.OpenInDesigner);
        await viewModel.RefreshDiagnosticsAsync(designerCode);

        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuBuild), Localizer.Get(StringKeys.MenuBuildRestorePackages));
        var restored = Localizer.Get(StringKeys.StatusPackagesRestored);
        for (var attempt = 0; attempt < 300 && viewModel.StatusMessage != restored; attempt++)
            await host.SettleAsync(1);

        Assert.True(viewModel.StatusMessage == restored, string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.DoesNotContain(viewModel.Diagnostics, diagnostic =>
            (diagnostic.Id == "BC30002" && (diagnostic.Message.Contains("'System.Void'", StringComparison.Ordinal)
                || diagnostic.Message.Contains("'System.Windows.Forms.Form'", StringComparison.Ordinal))
                || diagnostic.Id == "BC35000" && diagnostic.Message.Contains("AccessedThroughPropertyAttribute", StringComparison.Ordinal))
            && diagnostic.FilePath is { } path && PathIdentity.Same(path, designerPath));
        var assetsPath = Path.Combine(copy.Root, "vb", "obj", "basalt", "project.assets.json");
        Assert.True(File.Exists(assetsPath));
        var assets = await File.ReadAllTextAsync(assetsPath);
        Assert.Contains($"\"{portableFramework}\"", assets, StringComparison.Ordinal);
        if (winForms.UsesSources)
            Assert.Contains("Basalt.Forms.csproj", assets, StringComparison.Ordinal);
        else
            Assert.Contains($"\"Basalt.WinForms/{winForms.Packages!.Version}\"", assets, StringComparison.Ordinal);

        var assemblyPath = Path.Combine(copy.Root, "vb", "bin", "basalt",
            mappedConfiguration ?? configuration, portableFramework, "Formatter.dll");
        Assert.False(File.Exists(assemblyPath));
        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuBuild), Localizer.Get(StringKeys.MenuBuildBuildSolution));
        for (var attempt = 0; attempt < 300 && (viewModel.IsBusy || !File.Exists(assemblyPath)); attempt++)
            await host.SettleAsync(1);

        Assert.False(viewModel.IsBusy, viewModel.StatusMessage);
        Assert.True(File.Exists(assemblyPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        if (mappedConfiguration is not null)
        {
            Assert.True(await viewModel.CleanStartupProjectAsync(), string.Join(Environment.NewLine, viewModel.BuildOutput));
            Assert.False(File.Exists(assemblyPath));
            await viewModel.BuildStartupProjectAsync();
            Assert.True(File.Exists(assemblyPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        }

        var assembly = await File.ReadAllBytesAsync(assemblyPath);
        Assert.True(assembly.AsSpan().IndexOf(Encoding.Unicode.GetBytes(caption)) >= 0);
        using var runtimeConfig = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.ChangeExtension(assemblyPath, ".runtimeconfig.json")));
        Assert.Equal(portableFramework, runtimeConfig.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString());
        if (winForms.UsesPackages)
            AssertPackagedWinFormsOutput(winForms.Packages!, assemblyPath, portableFramework);

        if (verifyWindow)
            await VerifyWindowLaunchAsync(host, viewModel, launchMarker, $"11/{caption}");

        Assert.Equal(projectBytes, await File.ReadAllBytesAsync(project));
        Assert.Equal(solutionBytes, await File.ReadAllBytesAsync(solution));
        Assert.Equal(savedBytes, await File.ReadAllBytesAsync(designerPath));
        Assert.Equal(formSourceBytes, await File.ReadAllBytesAsync(formSource));
        Assert.Equal(resourcesBytes, await File.ReadAllBytesAsync(resourcesPath));
        Assert.Equal(resourceDesignerBytes, await File.ReadAllBytesAsync(resourceDesignerPath));
    }

    [AvaloniaFact]
    public async Task VisualStudioSudokuGridEditRebuildsOnNet11()
    {
        var winForms = RequireFixtureWinFormsReference();
        const string sample = "Sudoku";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        var (exitCode, installedSdks) = await RunDotnetAsync(copy.Root, ["--list-sdks"]);
        Assert.Equal(0, exitCode);
        Assert.SkipWhen(!installedSdks.Split('\n').Any(line => line.StartsWith("11.0.", StringComparison.Ordinal)),
            "The .NET 11 SDK is required for the native target.");

        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var projectFolder = Path.GetDirectoryName(project)!;
        var projectText = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, projectText.Replace("net7.0-windows", "net11.0-windows",
            StringComparison.Ordinal));
        var projectBytes = await File.ReadAllBytesAsync(project);
        var designerPath = Path.Combine(projectFolder, "gui", "Form1.Designer.vb");
        var resourcesPath = Path.Combine(projectFolder, "gui", "Form1.resx");
        var resourcesBytes = await File.ReadAllBytesAsync(resourcesPath);
        var verifyWindow = ShouldVerifyWindowLaunch();
        var launchMarker = Path.Combine(projectFolder, "window-shown.txt");
        if (verifyWindow)
            await AddSudokuWindowProbeAsync(Path.Combine(projectFolder, "gui", "Form1.vb"));


        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        viewModel.FormatOnSave = false;
        await viewModel.OpenSolutionAsync(project);
        await viewModel.OpenFileAsync(designerPath, inDesigner: true);
        var session = await WaitForDesignerSessionAsync(host);

        const string gridName = "DataGridView1";
        const string header = "Basalt Sudoku column";
        var state = session.Document.Collections.ReadColumns(gridName);
        Assert.True(state.IsSupported, state.UnsupportedReason);
        Assert.Equal(9, state.Columns.Count);
        var columns = state.Columns.ToArray();
        columns[0] = columns[0] with { HeaderText = header };
        await session.SetColumnsAsync(Assert.IsType<System.Windows.Forms.DataGridView>(session.FindControl(gridName)), columns);
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Contains(header, await File.ReadAllTextAsync(designerPath));

        viewModel.CloseActiveDocument();
        await host.SettleAsync();
        await viewModel.OpenFileAsync(designerPath, inDesigner: true);
        var reopened = await WaitForDesignerSessionAsync(host);
        var grid = Assert.IsType<System.Windows.Forms.DataGridView>(reopened.FindControl(gridName));
        Assert.Equal(9, grid.Columns.Count);
        Assert.Equal(header, grid.Columns[0].HeaderText);

        await viewModel.RestorePackagesAsync();
        Assert.True(viewModel.StatusMessage == Localizer.Get(StringKeys.StatusPackagesRestored),
            string.Join(Environment.NewLine, viewModel.BuildOutput));
        await viewModel.BuildStartupProjectAsync();
        var assemblyPath = Path.Combine(projectFolder, "bin", "basalt", "Debug", "net11.0", "sudoku.dll");
        Assert.True(File.Exists(assemblyPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        if (winForms.UsesPackages)
            AssertPackagedWinFormsOutput(winForms.Packages!, assemblyPath, "net11.0");
        var assembly = await File.ReadAllBytesAsync(assemblyPath);
        Assert.True(assembly.AsSpan().IndexOf(Encoding.Unicode.GetBytes(header)) >= 0);
        if (verifyWindow)
            await VerifyWindowLaunchAsync(host, viewModel, launchMarker, $"11/9/9/45/81/{header}");

        Assert.Equal(projectBytes, await File.ReadAllBytesAsync(project));
        Assert.Equal(resourcesBytes, await File.ReadAllBytesAsync(resourcesPath));
    }

    private static BasaltWinFormsReference RequireFixtureWinFormsReference()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the project with native WinForms.");
        var winForms = BasaltWinFormsReference.Current();
        if (Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") == "1")
            Assert.True(winForms.UsesPackages, "The designer must build the project from the bundled WinForms feed.");
        else
            Assert.SkipWhen(!winForms.IsAvailable, "The Basalt WinForms sources or the bundled packages are required.");

        return winForms;
    }

    private static void AssertPackagedWinFormsOutput(BasaltWinFormsPackages packages, string applicationPath, string framework)
    {
        AssertPackagedAssembly(packages, applicationPath, framework, "Basalt.WinForms", "System.Windows.Forms.dll");
        AssertPackagedAssembly(packages, applicationPath, framework, "Basalt.Drawing", "System.Drawing.Common.dll");
    }

    private static void AssertPackagedAssembly(
        BasaltWinFormsPackages packages, string applicationPath, string framework, string packageId, string assemblyName)
    {
        using var archive = ZipFile.OpenRead(Path.Combine(packages.Source, $"{packageId}.{packages.Version}.nupkg"));
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry($"lib/{framework}/{assemblyName}"));
        using var packagedAssembly = entry.Open();
        using var outputAssembly = File.OpenRead(Path.Combine(Path.GetDirectoryName(applicationPath)!, assemblyName));
        Assert.Equal(SHA256.HashData(packagedAssembly), SHA256.HashData(outputAssembly));
    }

    [AvaloniaFact]
    public async Task VisualStudioConwayCustomGridLaunchesOnNet11()
    {
        var winForms = RequireFixtureWinFormsReference();
        var requirePackagedAssets = Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") == "1";
        const string sample = "Conway's-Game-of-Life";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        var (exitCode, installedSdks) = await RunDotnetAsync(copy.Root, ["--list-sdks"]);
        Assert.Equal(0, exitCode);
        var hasNet11Sdk = installedSdks.Split('\n').Any(line => line.StartsWith("11.0.", StringComparison.Ordinal));
        const string missingSdk = "The .NET 11 SDK is required for the native target.";
        if (requirePackagedAssets)
            Assert.True(hasNet11Sdk, missingSdk);
        else
            Assert.SkipWhen(!hasNet11Sdk, missingSdk);

        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var projectFolder = Path.GetDirectoryName(project)!;
        var projectText = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, projectText.Replace("net7.0-windows", "net11.0-windows",
            StringComparison.Ordinal));
        var projectBytes = await File.ReadAllBytesAsync(project);
        var formFolder = Path.Combine(projectFolder, "Program", "gui");
        var designerPath = Path.Combine(formFolder, "Form1.Designer.vb");
        var resourcesPath = Path.Combine(formFolder, "Form1.resx");
        var resourcesBytes = await File.ReadAllBytesAsync(resourcesPath);
        var verifyWindow = ShouldVerifyWindowLaunch();
        var launchMarker = Path.Combine(projectFolder, "window-shown.txt");
        if (verifyWindow)
            await AddConwayWindowProbeAsync(Path.Combine(formFolder, "Form1.vb"));

        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        viewModel.FormatOnSave = false;
        await viewModel.OpenSolutionAsync(project);
        await viewModel.OpenFileAsync(designerPath, inDesigner: true);
        var session = await WaitForDesignerSessionAsync(host);
        const string caption = "Basalt Conway start";
        await session.SetPropertyAsync(Assert.IsType<System.Windows.Forms.Button>(session.FindControl("Button1")),
            "Text", caption);
        await viewModel.SaveCommand.ExecuteAsync(null);

        await viewModel.RestorePackagesAsync();
        Assert.True(viewModel.StatusMessage == Localizer.Get(StringKeys.StatusPackagesRestored),
            string.Join(Environment.NewLine, viewModel.BuildOutput));
        await viewModel.BuildStartupProjectAsync();
        var assemblyPath = Path.Combine(projectFolder, "bin", "basalt", "Debug", "net11.0", "Conways Game of Life.dll");
        Assert.True(File.Exists(assemblyPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        if (winForms.UsesPackages)
            AssertPackagedWinFormsOutput(winForms.Packages!, assemblyPath, "net11.0");

        var assembly = await File.ReadAllBytesAsync(assemblyPath);
        Assert.True(assembly.AsSpan().IndexOf(Encoding.Unicode.GetBytes(caption)) >= 0);

        if (Environment.Version.Major >= 11)
            await AssertConwayGridLoadedAsync(host, session, assembly);
        else
            Assert.Contains(Localizer.Get(StringKeys.DesignerBuildRequiresNewerRuntime,
                Path.GetFileName(project), "net11.0"), viewModel.BuildOutput);

        if (verifyWindow)
            await VerifyWindowLaunchAsync(host, viewModel, launchMarker, $"11/ExDGV/100/100/16/{caption}");

        Assert.Equal(projectBytes, await File.ReadAllBytesAsync(project));
        Assert.Equal(resourcesBytes, await File.ReadAllBytesAsync(resourcesPath));
    }

    private static async Task AssertConwayGridLoadedAsync(TestWindow host, WinFormsDesignerSession session, byte[] assembly)
    {
        using var image = new PEReader(new MemoryStream(assembly));
        var metadata = image.GetMetadataReader();
        var expectedModule = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        for (var attempt = 0; attempt < 300
            && session.FindControl("DataGridView1")?.GetType().Module.ModuleVersionId != expectedModule; attempt++)
            await host.SettleAsync(1);

        var grid = Assert.IsAssignableFrom<System.Windows.Forms.DataGridView>(session.FindControl("DataGridView1"));
        Assert.Equal("ExDGV", grid.GetType().Name);
        Assert.Equal(expectedModule, grid.GetType().Module.ModuleVersionId);
    }

    private static async Task AddConwayWindowProbeAsync(string formPath)
    {
        var source = await File.ReadAllTextAsync(formPath);
        source = source.Replace("DataGridView1.ShowCellToolTips = False", """
            DataGridView1.ShowCellToolTips = False
                    ComboBox1.SelectedIndex = 2
                    Dim coloredCells As Integer = 0
                    For Each row As DataGridViewRow In DataGridView1.Rows
                        For Each cell As DataGridViewCell In row.Cells
                            If cell.Style.BackColor = Color.Black Then coloredCells += 1
                        Next
                    Next
                    IO.File.WriteAllText("window-shown.txt", Environment.Version.Major.ToString() &
                        "/" & DataGridView1.GetType().Name & "/" & DataGridView1.Rows.Count.ToString() &
                        "/" & DataGridView1.Columns.Count.ToString() & "/" & coloredCells.ToString() & "/" & Button1.Text)
                    BeginInvoke(New MethodInvoker(AddressOf Close))
            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(formPath, source);
    }

    [AvaloniaFact]
    public async Task VisualStudioTaskDialogDemoReconnectsOnNet11()
    {
        var winForms = RequireFixtureWinFormsReference();
        const string sample = "TaskDialogDemo";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        var (exitCode, installedSdks) = await RunDotnetAsync(copy.Root, ["--list-sdks"]);
        Assert.Equal(0, exitCode);
        Assert.SkipWhen(!installedSdks.Split('\n').Any(line => line.StartsWith("11.0.", StringComparison.Ordinal)),
            "The .NET 11 SDK is required for the native target.");

        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var projectFolder = Path.GetDirectoryName(project)!;
        var projectText = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, projectText.Replace("net5.0-windows", "net11.0-windows",
            StringComparison.Ordinal));
        var projectBytes = await File.ReadAllBytesAsync(project);
        var sourcePath = Path.Combine(projectFolder, "Form1.vb");
        var launchMarker = Path.Combine(projectFolder, "window-shown.txt");
        var verifyWindow = ShouldVerifyWindowLaunch();
        if (verifyWindow) await AddTaskDialogWindowProbeAsync(sourcePath);
        var sourceBytes = await File.ReadAllBytesAsync(sourcePath);

        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        await viewModel.RestorePackagesAsync();
        Assert.True(viewModel.StatusMessage == Localizer.Get(StringKeys.StatusPackagesRestored),
            string.Join(Environment.NewLine, viewModel.BuildOutput));
        await viewModel.BuildStartupProjectAsync();
        var assemblyPath = Path.Combine(projectFolder, "bin", "basalt", "Debug", "net11.0", "TaskDialogDemo.dll");
        Assert.True(File.Exists(assemblyPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        if (winForms.UsesPackages)
            AssertPackagedWinFormsOutput(winForms.Packages!, assemblyPath, "net11.0");
        var formsPath = Path.Combine(Path.GetDirectoryName(assemblyPath)!, "System.Windows.Forms.dll");
        Assert.Equal(11, System.Reflection.AssemblyName.GetAssemblyName(formsPath).Version?.Major);


        if (verifyWindow)
            await VerifyWindowLaunchAsync(host, viewModel, launchMarker, "11/True/98");

        Assert.Equal(projectBytes, await File.ReadAllBytesAsync(project));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath));
    }

    private static async Task AddTaskDialogWindowProbeAsync(string formPath)
    {
        var source = await File.ReadAllTextAsync(formPath);
        source = source.Replace("    Public Sub New()", """
                Private Sub RecordReconnectDialogForTest(sender As Object, args As EventArgs) Handles Me.Shown
                    BeginInvoke(New MethodInvoker(
                        Sub()
                            Try
                                ShowAutoClosingTaskDialog()
                            Catch failure As Exception
                                IO.File.WriteAllText("window-shown.txt", failure.ToString())
                            Finally
                                Close()
                            End Try
                        End Sub))
                End Sub

                Public Sub New()
            """, StringComparison.Ordinal);
        source = source.Replace("If result = reconnectButton Then", """
            IO.File.WriteAllText("window-shown.txt", Environment.Version.Major.ToString() &
                            "/" & (result Is reconnectButton).ToString() & "/" & page.ProgressBar.Value.ToString())
                        If result = reconnectButton Then
            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(formPath, source);
    }

    [Fact]
    public async Task SourceWinFormsAssetsSurviveAlternatingSdkRestores()
    {
        RequireUnix();
        var directory = PathIdentity.Canonical(Directory.CreateTempSubdirectory("basalt-winforms-mixed-sdks-").FullName);
        try
        {
            var (exitCode, installedSdks) = await RunDotnetAsync(directory, ["--list-sdks"]);
            Assert.Equal(0, exitCode);
            var sdkLines = installedSdks.Split('\n');
            Assert.SkipWhen(!sdkLines.Any(line => line.StartsWith("10.0.", StringComparison.Ordinal))
                || !sdkLines.Any(line => line.StartsWith("11.0.", StringComparison.Ordinal)),
                "Both SDKs are required for the mixed-toolchain check.");

            var project11 = await WriteProbeAsync(11);
            var project10 = await WriteProbeAsync(10);
            await RunProbeAsync(project11, "restore");
            await RunProbeAsync(project10, "restore");
            await Task.WhenAll(RunProbeAsync(project11, "build", "--no-restore"),
                RunProbeAsync(project10, "build", "--no-restore"));

            foreach (var (project, major) in new[] { (project10, 10), (project11, 11) })
            {
                var formsPath = Path.Combine(Path.GetDirectoryName(project)!, "bin", "basalt", "Debug",
                    $"net{major}.0", "System.Windows.Forms.dll");
                Assert.Equal(major, System.Reflection.AssemblyName.GetAssemblyName(formsPath).Version?.Major);
            }
        }
        finally
        {
            WindowsDesktopSamples.DeleteQuietly(directory);
        }

        async Task<string> WriteProbeAsync(int major)
        {
            var projectFolder = Directory.CreateDirectory(Path.Combine(directory, $"sdk{major}")).FullName;
            await File.WriteAllTextAsync(Path.Combine(projectFolder, "global.json"),
                System.Text.Json.JsonSerializer.Serialize(new { sdk = new { version = $"{major}.0.100", rollForward = "latestFeature" } }));
            var project = Path.Combine(projectFolder, "Probe.vbproj");
            await File.WriteAllTextAsync(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{major}.0-windows</TargetFramework>
                    <UseWindowsForms>true</UseWindowsForms>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(projectFolder, "Probe.vb"),
                "Public Class Probe\n    Inherits System.Windows.Forms.Form\nEnd Class");
            return project;
        }

        static async Task RunProbeAsync(string project, string operation, params string[] arguments)
        {
            var compatibility = WindowsDesktopProjectCompatibility.Resolve(project);
            var (exitCode, output) = await RunDotnetAsync(Path.GetDirectoryName(project)!,
                [operation, project, "-m:1", "-nr:false", "-p:UseSharedCompilation=false",
                    .. arguments, .. compatibility.Arguments]);
            Assert.True(exitCode == 0, output);
        }
    }

    private static bool ShouldVerifyWindowLaunch() =>
        (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        && Environment.GetEnvironmentVariable("BASALT_TEST_INTERACTIVE_WINFORMS") == "1";

    private static async Task VerifyWindowLaunchAsync(
        TestWindow host, MainWindowViewModel viewModel, string markerPath, string expectedMarker)
    {
        await viewModel.RunCommand.ExecuteAsync(null);
        for (var attempt = 0; attempt < 300 && (viewModel.IsRunning || !File.Exists(markerPath)); attempt++)
            await host.SettleAsync(1);

        Assert.False(viewModel.IsRunning, string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.True(File.Exists(markerPath), string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.Equal(expectedMarker, await File.ReadAllTextAsync(markerPath));
    }

    private static async Task AddSudokuWindowProbeAsync(string formPath)
    {
        var source = await File.ReadAllTextAsync(formPath);
        source = source.Replace("Public Class Form1", """
            Public Class Form1
                Private Sub RecordShownWindowForTest(sender As Object, args As EventArgs) Handles MyBase.Shown
                    Dim clues As Integer = CountFilledCells()
                    btnSolution.PerformClick()
                    IO.File.WriteAllText("window-shown.txt", Environment.Version.Major.ToString() &
                        "/" & DataGridView1.Rows.Count.ToString() & "/" & DataGridView1.Columns.Count.ToString() &
                        "/" & clues.ToString() & "/" & CountFilledCells().ToString() & "/" &
                        DataGridView1.Columns(0).HeaderText)
                    BeginInvoke(New MethodInvoker(AddressOf Close))
                End Sub

                Private Function CountFilledCells() As Integer
                    Dim count As Integer = 0
                    For Each row As DataGridViewRow In DataGridView1.Rows
                        For Each cell As DataGridViewCell In row.Cells
                            If Not String.IsNullOrEmpty(Convert.ToString(cell.Value)) Then count += 1
                        Next
                    Next
                    Return count
                End Function
            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(formPath, source);
    }

    private static async Task AddWindowProbeAsync(string formPath)
    {
        var source = await File.ReadAllTextAsync(formPath);
        source = source.Replace("Public Class Form1", """
            Public Class Form1
                Private _designerCaptionForTest As String

                Private Sub RecordShownWindowForTest(sender As Object, args As EventArgs) Handles MyBase.Shown
                    IO.File.WriteAllText("window-shown.txt", Environment.Version.Major.ToString() &
                        "/" & _designerCaptionForTest)
                    BeginInvoke(New MethodInvoker(AddressOf Close))
                End Sub
            """, StringComparison.Ordinal);
        source = source.Replace("' Disable OK button.", """
                _designerCaptionForTest = Text
                ' Disable OK button.
            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(formPath, source);
    }

    private static string LinkFixtureForm(string root, string project)
    {
        var shared = Directory.CreateDirectory(Path.Combine(root, "Shared")).FullName;
        var projectDirectory = Path.GetDirectoryName(project)!;
        var document = XDocument.Load(project, LoadOptions.PreserveWhitespace);
        var items = new XElement("ItemGroup");

        foreach (var fileName in new[] { "Form1.vb", "Form1.Designer.vb" })
        {
            var linkedPath = Path.Combine(shared, fileName);
            File.Move(Path.Combine(projectDirectory, fileName), linkedPath);
            items.Add(new XElement("Compile",
                new XAttribute("Include", Path.GetRelativePath(projectDirectory, linkedPath)),
                new XElement("Link", $"Shared/{fileName}")));
        }

        document.Root!.Add(items);
        document.Save(project, SaveOptions.DisableFormatting);
        return Path.Combine(shared, "Form1.Designer.vb");
    }

    private static async Task<WinFormsDesignerSession> WaitForDesignerSessionAsync(TestWindow host)
    {
        await host.SettleAsync(10);
        var designer = Assert.Single(host.Window.GetVisualDescendants().OfType<WinFormsDesignerView>());
        for (var attempt = 0; attempt < 30 && designer.DesignerSession is null; attempt++)
            await host.SettleAsync(2);

        return Assert.IsType<WinFormsDesignerSession>(designer.DesignerSession);
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void OutputDependencyFileDoesNotNameTheWindowsOnlyDrawingPackage(string name)
    {
        RequireUnix();
        var build = _samples.Built[name];
        var output = Assert.IsType<string>(build.Result.OutputAssemblyPath);
        var depsFiles = Directory.GetFiles(Path.GetDirectoryName(output)!, "*.deps.json");
        Assert.NotEmpty(depsFiles);
        foreach (var deps in depsFiles)
        {
            // Basalt.Drawing is itself an assembly called System.Drawing.Common
            // (the file name is expected); what must not appear is the NuGet
            // package of that name, the Windows-only one.
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(deps));
            var libraries = document.RootElement.GetProperty("libraries").EnumerateObject().Select(l => l.Name);
            Assert.DoesNotContain(libraries, name => name.StartsWith("System.Drawing.Common/", StringComparison.OrdinalIgnoreCase));
            var targets = document.RootElement.GetProperty("targets").EnumerateObject()
                .SelectMany(t => t.Value.EnumerateObject()).Select(l => l.Name);
            Assert.DoesNotContain(targets, name => name.StartsWith("System.Drawing.Common/", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task RunReceivesTheSamePropertiesAsTheBuildSoItLooksInBinBasalt()
    {
        RequireUnix();
        using var copy = WindowsDesktopSamples.CopyFixture("TaskDialogDemo");
        var projectPath = Path.Combine(copy.Root, WindowsDesktopSamples.Projects["TaskDialogDemo"]);

        // Not built, so "dotnet run --no-build" fails at once instead of
        // opening a window; what is checked is the command line it was given.
        using var run = new ProcessRunService();
        var exited = new TaskCompletionSource<int>();
        run.Exited += (_, code) => exited.TrySetResult(code);
        await run.StartAsync(projectPath);
        Assert.True(await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(60))) == exited.Task);

        Assert.Contains("--no-build", run.LastArguments);
        var expected = WindowsDesktopProjectCompatibility.Resolve(projectPath).Arguments;
        Assert.NotEmpty(expected);
        foreach (var argument in expected)
            Assert.Contains(argument, run.LastArguments);
        Assert.Contains(run.LastArguments, a => a.StartsWith("-p:DirectoryBuildPropsPath=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RoslynSeesNet10AndBasaltFormsForAWindowsDesktopProject()
    {
        RequireUnix();
        var build = _samples.Built["formatting-utility"];
        using var language = new RoslynLanguageService();
        await language.OpenSolutionAsync(build.ProjectPath);

        var solution = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Solution>(language.CurrentSolution);
        var project = Assert.Single(solution.Projects, p => p.FilePath == build.ProjectPath);
        var compilation = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Compilation>(
            await project.GetCompilationAsync());
        var errors = compilation.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        var form = compilation.GetTypeByMetadataName("System.Windows.Forms.Form");
        Assert.NotNull(form);
        Assert.Equal(10, form.ContainingAssembly.Identity.Version.Major);
        Assert.Contains(project.ProjectReferences, reference =>
            Path.GetFileName(solution.GetProject(reference.ProjectId)?.FilePath) == "Basalt.Forms.csproj");
    }

    [AvaloniaFact(Timeout = 180_000)]
    public async Task RestoringAPackagedVisualStudioSolutionRefreshesTheNet11EditorReferences()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("BASALT_VERIFY_NATIVE_ASSETS") != "1",
            "The bundled Windows Desktop packages are required.");
        var winForms = RequireFixtureWinFormsReference();
        const string sample = "formatting-utility";
        using var copy = WindowsDesktopSamples.CopyFixture(sample);
        await SdkBuildFixture.PinAsync(copy.Root);

        var project = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[sample]);
        var solution = Path.ChangeExtension(project, ".sln");
        var directory = Path.GetDirectoryName(project)!;
        var designer = Path.Combine(directory, "Form1.Designer.vb");
        var projectText = (await File.ReadAllTextAsync(project))
            .Replace("net6.0-windows", "net11.0-windows", StringComparison.Ordinal);
        await File.WriteAllTextAsync(project, projectText);
        var preservedFiles = new[] { solution, project, designer, Path.Combine(directory, "Form1.vb"),
            Path.Combine(directory, "Resources.resx") }.ToDictionary(path => path, File.ReadAllBytes);

        using var host = new TestWindow();
        var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await model.OpenSolutionAsync(solution);
        await model.OpenFileAsync(designer);
        Assert.Contains(model.Diagnostics, diagnostic => diagnostic.Id == RoslynLanguageService.MissingReferencesDiagnosticId);

        var language = Assert.IsType<RoslynLanguageService>(typeof(MainWindowViewModel)
            .GetField("_languageService", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model));
        var coldProject = Assert.Single(language.CurrentSolution!.Projects);
        var coldCompilation = await coldProject.GetCompilationAsync();
        Assert.Null(coldCompilation!.GetTypeByMetadataName("System.Windows.Forms.Form"));

        await model.RestorePackagesAsync();
        Assert.Equal(Localizer.Get(StringKeys.StatusPackagesRestored), model.StatusMessage);
        Assert.DoesNotContain(model.Diagnostics, diagnostic => diagnostic.Id == RoslynLanguageService.MissingReferencesDiagnosticId);

        var restoredProject = Assert.Single(language.CurrentSolution!.Projects);
        var restoredCompilation = await restoredProject.GetCompilationAsync();
        var form = restoredCompilation!.GetTypeByMetadataName("System.Windows.Forms.Form");
        Assert.NotNull(form);
        Assert.Equal(11, form.ContainingAssembly.Identity.Version.Major);
        Assert.DoesNotContain(restoredCompilation.GetDiagnostics(), diagnostic =>
            diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);

        Assert.True(await model.BuildProjectForTestsAsync(), string.Join(Environment.NewLine, model.BuildOutput));
        var assembly = Path.Combine(directory, "bin", "basalt", "Debug", "net11.0", "Formatter.dll");
        AssertPackagedWinFormsOutput(winForms.Packages!, assembly, "net11.0");
        Assert.All(preservedFiles, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
    }

    [Theory]
    [InlineData("Conway's-Game-of-Life")]
    [InlineData("Sudoku")]
    public async Task WithoutTheDrawingPackageRemovalSystemDrawingIsAmbiguous(string name)
    {
        RequireUnix();
        // Microsoft.Windows.Compatibility brings the Windows-only
        // System.Drawing.Common next to Basalt.Drawing, and every System.Drawing
        // type is then defined twice. The targets file removes it; this build
        // uses a copy of that file with the removal target deleted.
        using var copy = WindowsDesktopSamples.CopyFixture(name);
        var projectPath = Path.Combine(copy.Root, WindowsDesktopSamples.Projects[name]);
        var withoutRemoval = Path.Combine(copy.Root, "without-removal");
        Directory.CreateDirectory(withoutRemoval);
        foreach (var file in Directory.GetFiles(WindowsDesktopProjectCompatibility.FilesDirectory))
            File.Copy(file, Path.Combine(withoutRemoval, Path.GetFileName(file)));

        var targetsPath = Path.Combine(withoutRemoval, "Basalt.WindowsDesktop.targets");
        var targets = await File.ReadAllTextAsync(targetsPath);
        var start = targets.IndexOf("<Target Name=\"_BasaltRemoveWindowsDrawing\"", StringComparison.Ordinal);
        var end = targets.IndexOf("</Target>", start, StringComparison.Ordinal) + "</Target>".Length;
        Assert.True(start > 0, "The removal target moved; update this test.");
        await File.WriteAllTextAsync(targetsPath, targets.Remove(start, end - start));

        var properties = WindowsDesktopProjectCompatibility.GetGlobalProperties(projectPath);
        var arguments = new List<string> { "build", projectPath, "--nologo", "-nr:false" };
        foreach (var (key, value) in properties)
        {
            var replaced = key switch
            {
                "DirectoryBuildPropsPath" => Path.Combine(withoutRemoval, "Basalt.WindowsDesktop.props"),
                "BeforeMicrosoftNETSdkTargets" => Path.Combine(withoutRemoval, "Basalt.WindowsDesktop.Retarget.targets"),
                "CustomAfterMicrosoftCommonTargets" => targetsPath,
                _ => value
            };
            arguments.Add($"-p:{key}={WindowsDesktopProjectCompatibility.Escape(replaced)}");
        }

        var (exitCode, output) = await RunDotnetAsync(copy.Root, arguments);
        Assert.NotEqual(0, exitCode);
        // BC30560: "x is ambiguous in the namespace System.Drawing" (the text is localised).
        Assert.Contains("BC30560", output, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string directory, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // The build must use the MSBuild of the SDK "dotnet" resolves here,
        // not the one this test process registered for itself.
        MsBuildChildEnvironment.Restore(startInfo.Environment);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        var result = await ChildProcessRunner.RunAsync(startInfo, TimeSpan.FromMinutes(2),
            TestContext.Current.CancellationToken);
        var output = result.Output + result.Error;
        if (result.TimedOut || result.Truncated || result.OutputIncomplete)
            return (-1, $"The dotnet process did not finish with complete output.\n{output}");

        return (result.ExitCode ?? -1, output);
    }
}

/// <summary>Builds each sample once, from a private copy.</summary>
public sealed class WindowsDesktopSamples : IAsyncLifetime
{
    /// <summary>Sample name to the project file, relative to the sample folder.</summary>
    public static IReadOnlyDictionary<string, string> Projects { get; } = new Dictionary<string, string>
    {
        ["formatting-utility"] = "vb/FormatUtility.vbproj",
        ["Conway's-Game-of-Life"] = "VB/Conway's-Game-of-Life/Conway's-Game-of-Life.vbproj",
        ["Sudoku"] = "VB/sudoku/sudoku.vbproj",
        ["TaskDialogDemo"] = "vb/TaskDialogDemo.vbproj",
    };

    public sealed record SourceArtifact(string Path, DateTime LastWriteUtc, string? Digest);

    public sealed record BuiltSample(
        string ProjectPath, byte[] ProjectBytesBefore, BuildResult Result, string Output,
        SourceArtifact[] SourceArtifactsBefore, SourceArtifact[] SourceArtifactsAfter);

    public Dictionary<string, BuiltSample> Built { get; } = [];

    private readonly List<TempCopy> _copies = [];

    public static string FixturesRoot { get; } = FindFixturesRoot();

    private static string FindFixturesRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory, "tests", "Basalt.Tests", "Fixtures", "VisualStudio");
            if (Directory.Exists(candidate)) return candidate;
            directory = Path.GetDirectoryName(directory);
        }
        throw new DirectoryNotFoundException("tests/Basalt.Tests/Fixtures/VisualStudio was not found above the test output.");
    }

    /// <summary>Every designer file of the samples that declares a form, relative to the fixtures folder.</summary>
    public static IEnumerable<string> FindDesignerFiles() =>
        Directory.EnumerateFiles(FixturesRoot, "*.Designer.vb", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("InitializeComponent", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(FixturesRoot, f))
            .Order(StringComparer.Ordinal);

    /// <summary>
    /// The Basalt.Forms source folder, or a clean skip when this machine has no
    /// sources (an installed build of the IDE): the retargeting needs them.
    /// </summary>
    public static string RequireSources()
    {
        var root = FindSources();
        Assert.SkipWhen(
            root is null,
            $"The Basalt.Forms sources were not found (set {BasaltSourceRoot.EnvironmentVariable}).");
        return root!;
    }

    /// <summary>The Basalt source folder when it holds Basalt.Forms, otherwise null.</summary>
    public static string? FindSources()
    {
        var root = BasaltSourceRoot.TryFind();
        return root is not null && File.Exists(Path.Combine(root, "Basalt.Forms", "Basalt.Forms.csproj")) ? root : null;
    }

    public sealed class TempCopy : IDisposable
    {
        public TempCopy(string root) => Root = root;
        public string Root { get; }
        public void Dispose() => DeleteQuietly(Root);
    }

    /// <summary>Removes a temporary folder; a leftover must not fail the test that used it.</summary>
    public static void DeleteQuietly(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a build server may still hold a file; the OS cleans the temp folder.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort, as above.
        }
    }

    /// <summary>Copies a sample, byte for byte, into a fresh temporary folder.</summary>
    public static TempCopy CopyFixture(string name)
    {
        var root = Directory.CreateTempSubdirectory("basalt-vs-" + name.Replace('\'', '_') + "-").FullName;
        var source = Path.Combine(FixturesRoot, name);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        // Sudoku's project names Sudoku_icon.ico and the file is sudoku_icon.ico:
        // fine on Windows and macOS, a missing file on a case-sensitive
        // filesystem. The project must stay untouched, so the file is added.
        var misspelled = Path.Combine(root, "VB", "sudoku", "Sudoku_icon.ico");
        var actual = Path.Combine(root, "VB", "sudoku", "sudoku_icon.ico");
        if (File.Exists(actual) && !File.Exists(misspelled)) File.Copy(actual, misspelled);
        return new TempCopy(root);
    }

    public async ValueTask InitializeAsync()
    {
        // Nothing to build on Windows (real WinForms) or without the Basalt
        // sources (an installed IDE): the tests that read a build skip.
        if (OperatingSystem.IsWindows() || FindSources() is not { } sourceRoot) return;

        foreach (var (name, relative) in Projects)
        {
            var copy = CopyFixture(name);
            _copies.Add(copy);
            var projectPath = Path.Combine(copy.Root, relative);
            var before = await File.ReadAllBytesAsync(projectPath);

            var builder = new MsBuildBuildService();
            var output = new StringBuilder();
            builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };
            var sourceArtifactsBefore = CaptureSourceArtifacts(sourceRoot);
            var result = await builder.BuildAsync(projectPath);
            var sourceArtifactsAfter = CaptureSourceArtifacts(sourceRoot);
            Built[name] = new BuiltSample(projectPath, before, result, output.ToString(),
                sourceArtifactsBefore, sourceArtifactsAfter);
        }
    }

    private static SourceArtifact[] CaptureSourceArtifacts(string sourceRoot)
    {
        var records = new List<SourceArtifact>();

        foreach (var sourceProject in Directory.EnumerateDirectories(sourceRoot))
        foreach (var outputFolder in new[] { "obj", "bin" })
        {
            var portableOutput = Path.Combine(sourceProject, outputFolder, "basalt");
            if (!Directory.Exists(portableOutput)) continue;

            records.Add(new SourceArtifact(portableOutput, Directory.GetLastWriteTimeUtc(portableOutput), null));
            foreach (var path in Directory.EnumerateDirectories(portableOutput, "*", SearchOption.AllDirectories))
                records.Add(new SourceArtifact(path, Directory.GetLastWriteTimeUtc(path), null));

            foreach (var path in Directory.EnumerateFiles(portableOutput, "*", SearchOption.AllDirectories))
            {
                using var contents = File.OpenRead(path);
                var digest = Convert.ToHexString(SHA256.HashData(contents));
                records.Add(new SourceArtifact(path, File.GetLastWriteTimeUtc(path), digest));
            }
        }

        return records.OrderBy(record => record.Path, StringComparer.Ordinal).ToArray();
    }

    public ValueTask DisposeAsync()
    {
        foreach (var copy in _copies) copy.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Deciding which solutions need the retargeting, and a solution that mixes a
/// Windows desktop application with a <c>-windows</c> class library.
/// </summary>
[Collection(WindowsDesktopCollection.Name)]
public sealed class WindowsDesktopProjectDetectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-wd-detect-").FullName;

    public void Dispose() => WindowsDesktopSamples.DeleteQuietly(_root);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string Project(string properties, string items = "", string sdk = "Microsoft.NET.Sdk") => $"""
        <Project Sdk="{sdk}">
          <PropertyGroup>
            <OutputType>Library</OutputType>
            {properties}
          </PropertyGroup>
          {items}
        </Project>
        """;

    [Theory]
    [InlineData("<TargetFramework>net8.0</TargetFramework>", "Microsoft.NET.Sdk", false)]
    [InlineData("<TargetFramework>net8.0-windows</TargetFramework>", "Microsoft.NET.Sdk", true)]
    [InlineData("<TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>", "Microsoft.NET.Sdk", true)]
    [InlineData("<TargetFrameworks>net48;net8.0-Windows</TargetFrameworks>", "Microsoft.NET.Sdk", true)]
    [InlineData("<TargetFramework>net8.0</TargetFramework><UseWindowsForms>true</UseWindowsForms>", "Microsoft.NET.Sdk", true)]
    [InlineData("<TargetFramework>net8.0</TargetFramework>", "Microsoft.NET.Sdk.WindowsDesktop", true)]
    public void ProjectIsRecognisedByUseWindowsFormsWindowsFrameworkOrSdk(string properties, string sdk, bool expected)
    {
        var path = Write("App/App.vbproj", Project(properties, sdk: sdk));
        Assert.Equal(expected, WindowsDesktopProjectCompatibility.NeedsRetargeting(path));
    }

    [Fact]
    public void SolutionsAreCheckedProjectByProjectInBothFormats()
    {
        Write("Console/Console.vbproj", Project("<TargetFramework>net10.0</TargetFramework>"));
        Write("Lib/Lib.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework>"));
        const string vb = "{F184B08F-C81C-45F6-A57F-5ABD9991F28F}";
        var console = $"Project(\"{vb}\") = \"Console\", \"Console\\Console.vbproj\", \"{{11111111-1111-1111-1111-111111111111}}\"\r\nEndProject\r\n";
        var lib = $"Project(\"{vb}\") = \"Lib\", \"Lib\\Lib.vbproj\", \"{{22222222-2222-2222-2222-222222222222}}\"\r\nEndProject\r\n";

        Assert.False(WindowsDesktopProjectCompatibility.NeedsRetargeting(Write("a.sln", console)));
        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(Write("b.sln", console + lib)));
        Assert.False(WindowsDesktopProjectCompatibility.NeedsRetargeting(
            Write("a.slnx", "<Solution><Project Path=\"Console/Console.vbproj\" /></Solution>")));
        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(
            Write("b.slnx", "<Solution><Project Path=\"Console/Console.vbproj\" /><Project Path=\"Lib/Lib.vbproj\" /></Solution>")));
    }

    [Fact]
    public void ProjectReferenceToAWindowsLibraryCountsEvenWhenTheLibraryIsNotInTheSolution()
    {
        Write("Lib/Lib.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework>"));
        var app = Write("App/App.vbproj", Project(
            "<TargetFramework>net10.0</TargetFramework>",
            """<ItemGroup><ProjectReference Include="..\Lib\Lib.vbproj" /></ItemGroup>"""));
        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(app));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedProjectReferenceRetargetsAWindowsLibraryOutsideTheSolution(bool useDirectoryTargets)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds with the native WinForms targets.");
        WindowsDesktopSamples.RequireSources();
        var library = WriteFormsLibrary();
        const string import = """<Import Project="Build/References.props" />""";
        var app = Write("App/App.vbproj", Project("<TargetFramework>net10.0</TargetFramework>",
            useDirectoryTargets ? "" : import));
        if (useDirectoryTargets)
            Write("App/Directory.Build.targets", $"<Project>{import}</Project>");
        Write("App/Build/References.props", """
            <Project><ItemGroup><ProjectReference Include="..\Lib\Lib.vbproj" /></ItemGroup></Project>
            """);
        var solution = Write("Imported.slnx", """<Solution><Project Path="App/App.vbproj" /></Solution>""");
        var originalApp = await File.ReadAllBytesAsync(app);
        var originalLibrary = await File.ReadAllBytesAsync(library);
        var builder = new MsBuildBuildService();
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };

        var result = await builder.BuildAsync(solution);

        Assert.True(result.Succeeded, output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "Lib", "bin", "basalt", "Debug", "net10.0", "Lib.dll")));
        Assert.Equal(originalApp, await File.ReadAllBytesAsync(app));
        Assert.Equal(originalLibrary, await File.ReadAllBytesAsync(library));
    }

    [Fact]
    public void WindowsReceivesNoPropertiesAndNeitherDoProjectsInsideTheBasaltSources()
    {
        var app = Write("App/App.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework>"));
        var sourceRoot = WindowsDesktopSamples.RequireSources();

        Assert.Empty(WindowsDesktopProjectCompatibility.GetGlobalProperties(app, isWindows: true, sourceRoot));
        Assert.Empty(WindowsDesktopProjectCompatibility.GetGlobalProperties(app, isWindows: false, sourceRoot: null));

        var inside = Path.Combine(sourceRoot, "Basalt.Probe", "Probe.vbproj");
        Assert.Empty(WindowsDesktopProjectCompatibility.GetGlobalProperties(inside, isWindows: false, sourceRoot));

        var properties = WindowsDesktopProjectCompatibility.GetGlobalProperties(app, isWindows: false, sourceRoot);
        Assert.Equal(
            ["BasaltSourceRoot", "BeforeMicrosoftNETSdkTargets", "CustomAfterMicrosoftCommonTargets", "DirectoryBuildPropsPath"],
            properties.Keys.Order(StringComparer.Ordinal));
        Assert.All(properties.Where(p => p.Key != "BasaltSourceRoot"), p => Assert.True(File.Exists(p.Value), p.Value));
    }

    [Fact]
    public async Task SolutionOfAnApplicationAndAWindowsLibraryBuildsBothWithoutTouchingTheirFiles()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");

        // A versioned platform on the application, a plain one on the library:
        // both must end up as net10.0 or the reference between them is invalid.
        var lib = Write("Lib/Lib.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework><RootNamespace></RootNamespace>"));
        Write("Lib/Greeter.vb", """
            Public Class Greeter
                Public Shared Function Greeting() As String
                    Return "Hello from " & GetType(System.Windows.Forms.Label).Name
                End Function
            End Class
            """);
        var app = Write("App/App.vbproj", Project(
            "<OutputType>Exe</OutputType><TargetFramework>net8.0-windows10.0.19041.0</TargetFramework><UseWindowsForms>true</UseWindowsForms>",
            """<ItemGroup><ProjectReference Include="..\Lib\Lib.vbproj" /></ItemGroup>"""));
        Write("App/Program.vb", """
            Module Program
                Sub Main()
                    System.Console.WriteLine(Greeter.Greeting())
                End Sub
            End Module
            """);
        var solution = Write("Mixed.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "App", "App\App.vbproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "Lib", "Lib\Lib.vbproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {11111111-1111-1111-1111-111111111111}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {11111111-1111-1111-1111-111111111111}.Debug|Any CPU.Build.0 = Debug|Any CPU
                    {22222222-2222-2222-2222-222222222222}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {22222222-2222-2222-2222-222222222222}.Debug|Any CPU.Build.0 = Debug|Any CPU
                EndGlobalSection
            EndGlobal
            """);
        var before = (File.ReadAllBytes(app), File.ReadAllBytes(lib));

        var builder = new MsBuildBuildService();
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };
        var result = await builder.BuildAsync(solution);

        Assert.True(result.Succeeded, output.ToString());
        Assert.Equal(before.Item1, File.ReadAllBytes(app));
        Assert.Equal(before.Item2, File.ReadAllBytes(lib));
        Assert.True(File.Exists(Path.Combine(_root, "App", "bin", "basalt", "Debug", "net10.0", "App.dll")),
            output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "Lib", "bin", "basalt", "Debug", "net10.0", "Lib.dll")));
        Assert.False(Directory.Exists(Path.Combine(_root, "Lib", "obj", "Debug")));
    }

    // ---- a project edited after the solution was opened -------------------

    /// <summary>A session that decides as production does, against a source root that need only look like one.</summary>
    private WindowsDesktopCompatibilitySession SessionWithFakeSources()
    {
        Write("FakeSources/Basalt.Forms/Basalt.Forms.csproj", "<Project />");
        var root = Path.Combine(_root, "FakeSources");
        return new WindowsDesktopCompatibilitySession(
            path => WindowsDesktopProjectCompatibility.Resolve(path, isWindows: false, root));
    }

    [Fact]
    public async Task ProjectEditedToWindowsAfterOpeningIsRetargetedWithoutReopening()
    {
        var lib = Write("Lib/Lib.vbproj", Project("<TargetFramework>net10.0</TargetFramework>"));
        var session = SessionWithFakeSources();
        session.Open(lib);
        Assert.Empty(await session.GetArgumentsAsync(lib));

        // What the project properties dialog does: rewrites the project file.
        File.WriteAllText(lib, Project("<TargetFramework>net8.0-windows</TargetFramework>"));

        var after = await session.GetArgumentsAsync(lib);
        Assert.Contains(after, a => a.StartsWith("-p:DirectoryBuildPropsPath=", StringComparison.Ordinal));

        // And back: nothing is remembered.
        File.WriteAllText(lib, Project("<TargetFramework>net10.0</TargetFramework>"));
        Assert.Empty(await session.GetArgumentsAsync(lib));
    }

    [Fact]
    public async Task SolutionAnswerFollowsProjectEditsForAnyProjectPathAsked()
    {
        var console = Write("Console/Console.vbproj", Project("<TargetFramework>net10.0</TargetFramework>"));
        var forms = Write("Forms/Forms.vbproj", Project("<TargetFramework>net10.0</TargetFramework>"));
        var solution = Write("Mixed.sln", SolutionOf(("Console", @"Console\Console.vbproj"), ("Forms", @"Forms\Forms.vbproj")));
        var session = SessionWithFakeSources();
        session.Open(solution);
        Assert.Empty(await session.GetArgumentsAsync(console));

        File.WriteAllText(forms, Project("<TargetFramework>net8.0-windows</TargetFramework>"));

        Assert.NotEmpty(await session.GetArgumentsAsync(console));
    }

    [Fact]
    public async Task FailedResolutionIsNotCachedAndIsRetriedByTheNextCall()
    {
        var calls = 0;
        var session = new WindowsDesktopCompatibilitySession(_ =>
            ++calls == 1 ? throw new IOException("disk went away") : WindowsDesktopRetargeting.None);

        var error = await Assert.ThrowsAsync<IOException>(() => session.GetAsync("a.vbproj"));
        Assert.Equal("disk went away", error.Message);

        Assert.Same(WindowsDesktopRetargeting.None, await session.GetAsync("a.vbproj"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BuildAfterEditingTheProjectToWindowsRetargetsIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();
        var lib = Write("Lib/Lib.vbproj", Project("<TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace>"));
        Write("Lib/Thing.vb", "Public Class Thing\nEnd Class\n");
        var session = new WindowsDesktopCompatibilitySession();
        session.Open(lib);
        var builder = new MsBuildBuildService { Compatibility = session };
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };
        Assert.True((await builder.BuildAsync(lib)).Succeeded, output.ToString());

        // Edited to a Windows Forms project while the IDE stays open.
        File.WriteAllText(lib, Project(
            "<TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><RootNamespace></RootNamespace>"));
        Write("Lib/Thing.vb", "Public Class Thing\n    Public Property L As System.Windows.Forms.Label\nEnd Class\n");
        output.Clear();
        var result = await builder.BuildAsync(lib);

        Assert.True(result.Succeeded, output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "Lib", "bin", "basalt", "Debug", "net10.0", "Lib.dll")), output.ToString());
    }

    // ---- one session for the whole window --------------------------------

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void TheWindowGivesTheSameSessionToEveryServiceThatBuildsRunsTestsOrLoads()
    {
        using var host = new TestWindow();
        var viewModel = Assert.IsType<Basalt.Shell.ViewModels.MainWindowViewModel>(host.Window.DataContext);

        // The VM's services (language, build, run) ...
        Assert.All(viewModel.ServiceSessionsForTests, session => Assert.Same(viewModel.Compatibility, session));

        // ... and the one the window itself owns: "dotnet test" builds too.
        var field = typeof(Basalt.Shell.MainWindow).GetField(
            "_testService", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var tests = Assert.IsType<Basalt.Workspace.Testing.DotnetTestService>(field.GetValue(host.Window));
        Assert.Same(viewModel.Compatibility, tests.Compatibility);
    }

    // ---- the session follows the workspace --------------------------------

    [Fact]
    public async Task CancelledOpenLeavesTheSessionOnTheSolutionThatIsStillLoaded()
    {
        var first = Write("First/First.vbproj", Project("<TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace>"));
        Write("First/Module1.vb", "Module Module1\nEnd Module\n");
        var second = Write("Second/Second.vbproj", Project("<TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace>"));
        Write("Second/Module1.vb", "Module Module1\nEnd Module\n");
        var asked = new List<string>();
        var session = new WindowsDesktopCompatibilitySession(path =>
        {
            lock (asked) asked.Add(path);
            return WindowsDesktopRetargeting.None;
        });
        using var language = new RoslynLanguageService { Compatibility = session };
        await language.OpenSolutionAsync(first);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => language.OpenSolutionAsync(second, cancelled.Token));

        asked.Clear();
        await session.GetAsync("whatever.vbproj");
        Assert.Equal([first], asked);
        Assert.Equal("First", Assert.Single(language.CurrentSolution!.Projects).Name);

        await language.OpenSolutionAsync(second);
        asked.Clear();
        await session.GetAsync("whatever.vbproj");
        Assert.Equal([second], asked);
    }

    // ---- escaping -------------------------------------------------------

    [Theory]
    [InlineData("/Users/me/100%41/src", "/Users/me/100%2541/src")]
    [InlineData("/a;b,c", "/a%3Bb%2Cc")]
    [InlineData("/it's here", "/it's here")]
    [InlineData("/x%41;y'z,%", "/x%2541%3By'z%2C%25")]
    public void PropertyValuesAreEscapedForTheCommandLine(string value, string expected) =>
        Assert.Equal(expected, WindowsDesktopProjectCompatibility.Escape(value));

    [Fact]
    public async Task EscapedArgumentReachesMsBuildAsTheOriginalPath()
    {
        // A directory that holds a percent escape lookalike, a semicolon, a
        // comma and an apostrophe: what MSBuild evaluates must be the path
        // itself, not "A", not two properties.
        var tricky = Path.Combine(_root, "odd %41;a,b 'c'");
        var project = Write("Probe/Probe.proj", "<Project><Target Name=\"T\" /></Project>");
        var properties = new Dictionary<string, string> { ["BasaltSourceRoot"] = tricky };

        var arguments = new List<string> { "msbuild", project, "-getProperty:BasaltSourceRoot" };
        arguments.AddRange(WindowsDesktopProjectCompatibility.ToArguments(properties));
        var (exitCode, output) = await RunDotnetAsync(_root, arguments);

        Assert.Equal(0, exitCode);
        Assert.Equal(tricky, output.Trim());
    }

    [Fact]
    public async Task RoslynReceivesTheOriginalValueOfAnEscapedProperty()
    {
        // MSBuildWorkspace reads property values as MSBuild-escaped text, like
        // the command line does: a raw "%41" would arrive as "A".
        var tricky = "odd%41;a,b'c";
        var project = Write("Probe/Probe.vbproj", Project(
            "<TargetFramework>net10.0</TargetFramework><RootNamespace>$(Marker)</RootNamespace>"));
        Write("Probe/Module1.vb", "Module Module1\nEnd Module\n");
        using var language = new RoslynLanguageService();
        language.Compatibility = new WindowsDesktopCompatibilitySession(_ =>
            new WindowsDesktopRetargeting(new Dictionary<string, string> { ["Marker"] = tricky }, false));
        await language.OpenSolutionAsync(project);

        var opened = Assert.Single(Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Solution>(language.CurrentSolution).Projects);
        Assert.Equal(tricky, opened.DefaultNamespace);
    }

    // ---- sources missing, case sensitivity -------------------------------

    [Fact]
    public void WindowsProjectWithoutBasaltSourcesIsReportedNotSilentlyIgnored()
    {
        var needs = Write("A/A.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework>"));
        var plain = Write("B/B.vbproj", Project("<TargetFramework>net10.0</TargetFramework>"));

        var missing = WindowsDesktopProjectCompatibility.Resolve(needs, isWindows: false, sourceRoot: null);
        Assert.True(missing.SourcesMissing);
        Assert.Empty(missing.Properties);
        Assert.False(WindowsDesktopProjectCompatibility.Resolve(plain, isWindows: false, sourceRoot: null).SourcesMissing);
        Assert.False(WindowsDesktopProjectCompatibility.Resolve(needs, isWindows: true, sourceRoot: null).SourcesMissing);

        // A folder that does not hold Basalt.Forms is no better than none.
        Assert.True(WindowsDesktopProjectCompatibility.Resolve(needs, isWindows: false, _root).SourcesMissing);
    }

    [Theory]
    [InlineData("Basalt.WindowsDesktop.props")]
    [InlineData("Basalt.WindowsDesktop.Retarget.targets")]
    [InlineData("Basalt.WindowsDesktop.targets")]
    [InlineData("Basalt.WindowsDesktop.Late.targets")]
    [InlineData("Basalt.WindowsDesktop.References.targets")]
    public void MissingCompatibilityFilesAreReportedOnlyWhenRetargetingIsNeeded(string missingFile)
    {
        var forms = Write("App/App.vbproj", Project("<TargetFramework>net11.0-windows</TargetFramework>"));
        var plain = Write("Plain/Plain.vbproj", Project("<TargetFramework>net11.0</TargetFramework>"));
        var compatibility = Path.Combine(_root, "WindowsDesktop");
        var files = new[] { "Basalt.WindowsDesktop.props", "Basalt.WindowsDesktop.Retarget.targets",
            "Basalt.WindowsDesktop.targets", "Basalt.WindowsDesktop.Late.targets",
            "Basalt.WindowsDesktop.References.targets" };
        foreach (var file in files.Where(file => file != missingFile))
            Write(Path.Combine("WindowsDesktop", file), "<Project />");

        var result = WindowsDesktopProjectCompatibility.Resolve(forms, isWindows: false, sourceRoot: null,
            packages: null, compatibility);
        Assert.Equal(Path.Combine(compatibility, missingFile), result.MissingCompatibilityFile);
        Assert.Empty(result.Arguments);
        Assert.Null(WindowsDesktopProjectCompatibility.Resolve(plain, isWindows: false, sourceRoot: null,
            packages: null, compatibility).MissingCompatibilityFile);
        Assert.Null(WindowsDesktopProjectCompatibility.Resolve(forms, isWindows: true, sourceRoot: null,
            packages: null, compatibility).MissingCompatibilityFile);
    }

    [Fact]
    public void SourceRootComparisonFollowsTheFileSystemCase()
    {
        // The source root is spelled "SRC" and the project lives in "src".
        // On macOS and Windows those are one folder, so the project is inside
        // the Basalt sources and is left alone; on Linux they are two folders.
        Write("SRC/Basalt.Forms/Basalt.Forms.csproj", "<Project />");
        var app = Write("src/App/App.vbproj", Project("<TargetFramework>net8.0-windows</TargetFramework>"));
        var caseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        var properties = WindowsDesktopProjectCompatibility.GetGlobalProperties(
            app, isWindows: false, Path.Combine(_root, "SRC"));

        Assert.Equal(caseInsensitive, properties.Count == 0);
    }

    // ---- one answer for the whole solution ------------------------------

    private static string SolutionOf(params (string Name, string Path)[] projects)
    {
        var text = new StringBuilder("Microsoft Visual Studio Solution File, Format Version 12.00\r\n");
        foreach (var (name, path) in projects)
            text.Append(
                $"Project(\"{{F184B08F-C81C-45F6-A57F-5ABD9991F28F}}\") = \"{name}\", \"{path}\", \"{{{Guid.NewGuid()}}}\"\r\nEndProject\r\n");
        return text.ToString();
    }

    [Fact]
    public async Task ConsoleStartupProjectBuildsRunsAndIsLoadedByRoslynTheSameWayAsItsWinFormsSibling()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();

        // The startup project is a plain console application; the solution
        // also holds a WinForms project that nothing references. The solution
        // is retargeted as a whole, so the console project must build into
        // bin/basalt and run from there, exactly where Roslyn says its output is.
        var console = Write("Console/Console.vbproj", Project(
            "<OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace>"));
        Write("Console/Program.vb", """
            Module Program
                Sub Main()
                    System.Console.WriteLine("hello-from-console")
                End Sub
            End Module
            """);
        Write("Forms/Forms.vbproj", Project(
            "<TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><RootNamespace></RootNamespace>"));
        Write("Forms/Thing.vb", "Public Class Thing\n    Public Property L As System.Windows.Forms.Label\nEnd Class\n");
        var solution = Write("Mixed.sln", SolutionOf(("Console", @"Console\Console.vbproj"), ("Forms", @"Forms\Forms.vbproj")));

        // What the services of one IDE window share.
        var session = new WindowsDesktopCompatibilitySession();
        using var language = new RoslynLanguageService { Compatibility = session };
        await language.OpenSolutionAsync(solution);

        var builder = new MsBuildBuildService { Compatibility = session };
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };
        var result = await builder.BuildAsync(console);
        Assert.True(result.Succeeded, output.ToString());

        var expected = Path.Combine(_root, "Console", "bin", "basalt", "Debug", "net10.0", "Console.dll");
        Assert.Equal(expected, Path.GetFullPath(Assert.IsType<string>(result.OutputAssemblyPath)));
        Assert.False(Directory.Exists(Path.Combine(_root, "Console", "bin", "Debug")));

        // Roslyn loaded the same project with the same properties.
        var roslynProject = Assert.Single(
            Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Solution>(language.CurrentSolution).Projects,
            p => p.Name == "Console");
        Assert.Equal(expected, Path.GetFullPath(Assert.IsType<string>(roslynProject.OutputFilePath)));
        var formsProject = Assert.Single(language.CurrentSolution!.Projects, p => p.Name == "Forms");
        Assert.Contains("net10.0", Path.GetFullPath(Assert.IsType<string>(formsProject.OutputFilePath)));

        // And it runs from there: "dotnet run --no-build" with the same properties.
        using var run = new ProcessRunService { Compatibility = session };
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        run.OutputReceived += (_, line) =>
        {
            lock (lines) lines.Add(line);
            if (line.Contains("hello-from-console", StringComparison.Ordinal)) seen.TrySetResult(line);
        };
        await run.StartAsync(console);
        var finished = await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromSeconds(90)));
        string transcript;
        lock (lines) transcript = string.Join(Environment.NewLine, lines);
        Assert.True(finished == seen.Task, transcript);
        Assert.Equal("hello-from-console", (await seen.Task).Trim());
    }

    private string WriteFormsLibrary()
    {
        var lib = Write("Lib/Lib.vbproj", Project(
            "<TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><RootNamespace></RootNamespace>"));
        Write("Lib/Thing.vb", "Public Class Thing\n    Public Property L As System.Windows.Forms.Label\nEnd Class\n");
        return lib;
    }

    [Fact]
    public async Task TestServiceBuildsWithTheSamePropertiesAsTheIdeBuild()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();
        var lib = WriteFormsLibrary();

        // "dotnet test" restores (and, for a test project, builds): without the
        // properties the SDK refuses the Windows framework (NETSDK1100) off
        // Windows and the restore writes to obj/, not where the build looks.
        var tests = new Basalt.Workspace.Testing.DotnetTestService(new Basalt.Workspace.BuildGate());
        var text = new StringBuilder();
        tests.OutputReceived += (_, chunk) => text.Append(chunk);
        await tests.DiscoverAsync(lib);

        Assert.DoesNotContain("NETSDK1100", text.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "Lib", "obj", "basalt", "project.assets.json")), text.ToString());
        Assert.False(File.Exists(Path.Combine(_root, "Lib", "obj", "project.assets.json")));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task CleanInTheIdeUsesThePropertiesOfTheBuildSoRebuildWorks()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();
        var lib = WriteFormsLibrary();
        var dll = Path.Combine(_root, "Lib", "bin", "basalt", "Debug", "net10.0", "Lib.dll");

        using var viewModel = new Basalt.Shell.ViewModels.MainWindowViewModel();
        await viewModel.OpenSolutionAsync(lib);
        await viewModel.BuildCommand.ExecuteAsync(null);
        Assert.True(File.Exists(dll), viewModel.StatusMessage);

        // "dotnet clean" of a net8.0-windows project fails off Windows (NETSDK1100)
        // unless it gets the properties the build had: that failed every Rebuild.
        await viewModel.CleanAsync();
        Assert.Equal(
            Basalt.Core.Localization.Localizer.Get(Basalt.Core.Localization.StringKeys.StatusCleaned),
            viewModel.StatusMessage);
        Assert.False(File.Exists(dll));
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("Basalt.Drawing")]
    [InlineData("Basalt.WinForms")]
    public async Task MissingPortableWinFormsSupportIsExplainedInTheOutput(string? missingPackage)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        var lib = WriteFormsLibrary();
        var previous = Environment.GetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable);
        var previousPackages = Environment.GetEnvironmentVariable(BasaltWinFormsPackages.SourceVariable);
        Environment.SetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable, _root);
        Environment.SetEnvironmentVariable(BasaltWinFormsPackages.SourceVariable, _root);
        try
        {
            var version = BasaltWinFormsPackages.BuiltVersion;
            if (missingPackage is not null)
            {
                var existingPackage = missingPackage == "Basalt.Drawing" ? "Basalt.WinForms" : "Basalt.Drawing";
                await File.WriteAllBytesAsync(Path.Combine(_root, $"{existingPackage}.{version}.nupkg"), []);
            }

            var expected = missingPackage is null
                ? Localizer.Get(StringKeys.BuildWindowsDesktopSourcesMissing,
                    BasaltSourceRoot.EnvironmentVariable, BasaltWinFormsPackages.SourceVariable)
                : Localizer.Get(StringKeys.BuildWindowsDesktopPackageMissing,
                    Path.Combine(_root, $"{missingPackage}.{version}.nupkg"));
            using var viewModel = new MainWindowViewModel();
            await viewModel.OpenSolutionAsync(lib);
            Assert.Single(viewModel.BuildOutput, line => line == expected);

            Assert.False(await viewModel.BuildProjectForTestsAsync());
            Assert.Single(viewModel.BuildOutput, line => line == expected);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BasaltSourceRoot.EnvironmentVariable, previous);
            Environment.SetEnvironmentVariable(BasaltWinFormsPackages.SourceVariable, previousPackages);
        }
    }

    [Theory]
    [InlineData("PrepareForBuild", "net11.0-windows", false)]
    [InlineData("Restore", "net11.0-windows", false)]
    [InlineData("PrepareForBuild", "net11.0", false)]
    [InlineData("Restore", "net11.0", false)]
    [InlineData("PrepareForBuild", "net11.0", true)]
    [InlineData("Restore", "net11.0", true)]
    public async Task PortableBuildReportsWpfDeclaredInImportedProperties(
        string target, string libraryFramework, bool useDirectoryTargets)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the native WPF targets.");
        var propertiesFile = useDirectoryTargets ? "Directory.Build.targets" : "Desktop.props";
        Write($"Library/{propertiesFile}", "<Project><PropertyGroup><UseWPF>true</UseWPF></PropertyGroup></Project>");
        var library = Write("Library/Library.vbproj", Project(
            $"<TargetFramework>{libraryFramework}</TargetFramework>",
            useDirectoryTargets ? "" : """<Import Project="Desktop.props" />"""));
        var app = Write("App/App.vbproj", Project(
            "<TargetFramework>net11.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms>",
            """<ItemGroup><ProjectReference Include="../Library/Library.vbproj" /></ItemGroup>"""));
        var project = target == "Restore" ? app : library;
        var filesDirectory = WindowsDesktopProjectCompatibility.FilesDirectory;

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", project, "-nologo", "-nr:false", $"-t:{target}", "-p:_BasaltOutsideSourceRoot=true",
            $"-p:BeforeMicrosoftNETSdkTargets={Path.Combine(filesDirectory, "Basalt.WindowsDesktop.Retarget.targets")}",
            $"-p:CustomAfterMicrosoftCommonTargets={Path.Combine(filesDirectory, "Basalt.WindowsDesktop.targets")}"
        ]);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(MsBuildBuildService.ParseDiagnostics(output),
            diagnostic => diagnostic.Id == "BASALT1001" && Path.GetFileName(diagnostic.ProjectPath) == "Library.vbproj");
        Assert.True(WindowsDesktopProjectCompatibility.NeedsRetargeting(library));
    }

    [Theory]
    [InlineData("net11.0", "Restore", true)]
    [InlineData("net11.0", "Restore", false)]
    [InlineData("net11.0-windows", "Restore", true)]
    [InlineData("net11.0-windows", "PrepareForBuild", true)]
    public async Task PortableBuildDiagnosesImportedWpfWithoutWinFormsAssets(
        string framework, string target, bool enableWpf)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses its native WPF targets.");
        await SdkBuildFixture.PinAsync(_root);
        var imports = Write("App/Desktop.props", """
            <Project><PropertyGroup Condition="'$(EnableWpf)' == 'true'"><UseWPF>true</UseWPF></PropertyGroup></Project>
            """);
        var project = Write("App/App.vbproj", Project($"<TargetFramework>{framework}</TargetFramework>",
            """<Import Project="Desktop.props" />"""));
        var originalProject = File.ReadAllBytes(project);
        var originalImports = File.ReadAllBytes(imports);
        var compatibility = WindowsDesktopProjectCompatibility.Resolve(project, isWindows: false, sourceRoot: null);
        Assert.DoesNotContain("DirectoryBuildPropsPath", compatibility.Properties.Keys);

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", project, "-nologo", "-nr:false", $"-t:{target}", $"-p:EnableWpf={enableWpf}",
            .. compatibility.Arguments
        ]);

        Assert.Equal(enableWpf, exitCode != 0);
        var diagnostics = MsBuildBuildService.ParseDiagnostics(output);
        if (enableWpf)
            Assert.Contains(diagnostics,
                diagnostic => diagnostic.Id == "BASALT1001" && Path.GetFileName(diagnostic.ProjectPath) == "App.vbproj");
        else
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "BASALT1001");
        Assert.Equal(originalProject, File.ReadAllBytes(project));
        Assert.Equal(originalImports, File.ReadAllBytes(imports));
    }

    [Theory]
    [InlineData("net10.0-windows", "true", false, true)]
    [InlineData("net10.0-windows", "false", false, false)]
    [InlineData("net10.0-windows", "true", true, false)]
    [InlineData("net11.0-windows", "true", false, true)]
    [InlineData("net11.0-windows", "false", false, false)]
    [InlineData("net11.0-windows", "true", true, false)]
    public async Task PortableBuildReportsOnlyActiveComReferences(
        string targetFramework, string enableCom, bool designTime, bool expectError)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the native desktop targets.");
        var imports = Write("App/Directory.Build.targets", """
            <Project>
              <ItemGroup Condition="'$(EnableCom)' == 'true'">
                <COMReference Include="ExampleActiveX" />
              </ItemGroup>
            </Project>
            """);
        var project = Write("App/App.vbproj", Project(
            $"<TargetFramework>{targetFramework}</TargetFramework><UseWindowsForms>true</UseWindowsForms>"));
        var originalProject = File.ReadAllBytes(project);
        var originalImports = File.ReadAllBytes(imports);
        var filesDirectory = WindowsDesktopProjectCompatibility.FilesDirectory;

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", project, "-nologo", "-nr:false", "-t:PrepareForBuild",
            "-p:_BasaltOutsideSourceRoot=true", $"-p:EnableCom={enableCom}", $"-p:DesignTimeBuild={designTime}",
            $"-p:BeforeMicrosoftNETSdkTargets={Path.Combine(filesDirectory, "Basalt.WindowsDesktop.Retarget.targets")}",
            $"-p:CustomAfterMicrosoftCommonTargets={Path.Combine(filesDirectory, "Basalt.WindowsDesktop.targets")}"
        ]);

        Assert.Equal(expectError, exitCode != 0);
        var diagnostics = MsBuildBuildService.ParseDiagnostics(output);
        if (expectError)
        {
            Assert.Contains(diagnostics, diagnostic =>
                diagnostic.Id == "BASALT1003" && Path.GetFileName(diagnostic.ProjectPath) == "App.vbproj");
        }
        else
        {
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "BASALT1003");
        }

        Assert.Equal(originalProject, File.ReadAllBytes(project));
        Assert.Equal(originalImports, File.ReadAllBytes(imports));
    }

    [Theory]
    [InlineData(true, "Com.Native.targets", "")]
    [InlineData(false, "Com.Native.targets", "")]
    [InlineData(true, "C?m.*.targets", "")]
    [InlineData(false, "C?m.*.targets", "")]
    [InlineData(true, "**/C?m.*.targets", "Platform/Mac/")]
    [InlineData(false, "**/C?m.*.targets", "Platform/Mac/")]
    [InlineData(true, "Plat*/Mac/Com.Native.targets", "Platform/Mac/")]
    public async Task PortableLibraryDiagnosesImportedComWithoutWinFormsAssets(
        bool enableCom, string importPattern, string importSubdirectory)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses its native COM targets.");
        await SdkBuildFixture.PinAsync(_root);
        var imports = Write("Library/Directory.Build.targets", """
            <Project><Import Project="$(MSBuildThisFileDirectory)Build/Native.targets" /></Project>
            """);
        var nativeTargets = Write("Library/Build/Native.targets", $"""
            <Project><Import Project="$(MSBuildProjectDirectory)/Interop/{importPattern}" /></Project>
            """);
        var comTargets = Write($"Library/Interop/{importSubdirectory}Com.Native.targets", """
            <Project>
              <ItemGroup Condition="'$(EnableCom)' == 'true'">
                <COMFileReference Include="Interop.dll" />
              </ItemGroup>
            </Project>
            """);
        var library = Write("Library/Library.vbproj", Project("<TargetFramework>net11.0</TargetFramework>"));
        var project = Write("App/App.vbproj", Project("<TargetFramework>net11.0</TargetFramework>",
            """<ItemGroup><ProjectReference Include="../Library/Library.vbproj" /></ItemGroup>"""));
        var originalLibrary = File.ReadAllBytes(library);
        var originalImports = File.ReadAllBytes(imports);
        var originalNativeTargets = File.ReadAllBytes(nativeTargets);
        var originalComTargets = File.ReadAllBytes(comTargets);
        var compatibility = WindowsDesktopProjectCompatibility.Resolve(project, isWindows: false, sourceRoot: null);
        Assert.False(compatibility.SourcesMissing);
        Assert.False(WindowsDesktopProjectCompatibility.NeedsRetargeting(project));
        Assert.DoesNotContain("DirectoryBuildPropsPath", compatibility.Properties.Keys);

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", library, "-nologo", "-nr:false", "-t:PrepareForBuild",
            $"-p:EnableCom={enableCom}", .. compatibility.Arguments
        ]);

        Assert.Equal(enableCom, exitCode != 0);
        var diagnostics = MsBuildBuildService.ParseDiagnostics(output);
        if (enableCom)
            Assert.Contains(diagnostics, diagnostic =>
                diagnostic.Id == "BASALT1003" && Path.GetFileName(diagnostic.ProjectPath) == "Library.vbproj");
        else
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "BASALT1003");
        Assert.Equal(originalLibrary, File.ReadAllBytes(library));
        Assert.Equal(originalImports, File.ReadAllBytes(imports));
        Assert.Equal(originalNativeTargets, File.ReadAllBytes(nativeTargets));
        Assert.Equal(originalComTargets, File.ReadAllBytes(comTargets));
    }

    [Theory]
    [InlineData("net11.0", "net10.0", false, true)]
    [InlineData("net11.0", "net11.0", false, false)]
    [InlineData("net10.0", "net10.0", false, false)]
    [InlineData("net11.0", "net10.0", true, false)]
    public async Task PortableBuildReportsOlderWinFormsRuntimeAssets(
        string targetFramework, string selectedFramework, bool designTime, bool expectWarning)
    {
        var imports = Path.Combine(WindowsDesktopProjectCompatibility.FilesDirectory, "Basalt.WindowsDesktop.targets");
        var project = new XElement("Project",
            new XElement("PropertyGroup",
                new XElement("TargetFramework", targetFramework),
                new XElement("_BasaltWindowsDesktop", "true"),
                new XElement("BasaltWinFormsVersion", "1.0.0")),
            new XElement("Target", new XAttribute("Name", "ResolvePackageAssets"),
                new XElement("ItemGroup",
                    new XElement("RuntimeCopyLocalItems", new XAttribute("Include", "System.Windows.Forms.dll"),
                        new XElement("NuGetPackageId", "Basalt.WinForms"),
                        new XElement("PathInPackage", $"lib/{selectedFramework}/System.Windows.Forms.dll")))),
            new XElement("Import", new XAttribute("Project", imports)));
        var projectPath = Write("Probe.proj", project.ToString());
        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", projectPath, "-nologo", "-nr:false", "-t:ResolvePackageAssets",
            $"-p:DesignTimeBuild={designTime}"
        ]);

        Assert.True(exitCode == 0, output);
        var warnings = MsBuildBuildService.ParseDiagnostics(output)
            .Where(diagnostic => diagnostic.Id == "BASALT1004").ToList();
        if (expectWarning)
        {
            var warning = Assert.Single(warnings);
            Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
            Assert.Equal("Probe.proj", Path.GetFileName(warning.ProjectPath));
        }
        else
            Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("TargetFramework", "net11.0-windows", "net11.0")]
    [InlineData("TargetFramework", "net11.0-Windows10.0.19041.0", "net11.0")]
    [InlineData("TargetFramework", "net11.0", "net11.0")]
    [InlineData("TargetFramework", "net8.0-windows", "net10.0")]
    [InlineData("TargetFrameworks", "net48; net11.0-Windows10.0.19041.0", "net11.0")]
    [InlineData("TargetFrameworks", "net48;net8.0-windows", "net10.0")]
    public async Task PortableRetargetingPreservesNet11AndKeepsTheNet10Minimum(
        string frameworkProperty, string declaredFrameworks, string expectedFramework)
    {
        var project = Write("App.vbproj", Project(
            $"<{frameworkProperty}>{declaredFrameworks}</{frameworkProperty}><UseWindowsForms>true</UseWindowsForms>"));
        var retargeting = Path.Combine(
            WindowsDesktopProjectCompatibility.FilesDirectory, "Basalt.WindowsDesktop.Retarget.targets");

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", project, "-nologo", "-getProperty:TargetFramework",
            "-p:_BasaltOutsideSourceRoot=true", $"-p:BeforeMicrosoftNETSdkTargets={retargeting}"
        ]);

        Assert.True(exitCode == 0, output);
        Assert.Equal(expectedFramework, output.Trim());
    }

    [Theory]
    [InlineData("net11.0-windows")]
    [InlineData("net11.0")]
    public async Task WinFormsSetInDirectoryTargetsBuildsAsPortableNet11(string framework)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds with the native WinForms targets.");
        WindowsDesktopSamples.RequireSources();
        var (sdkExitCode, installedSdks) = await RunDotnetAsync(_root, ["--list-sdks"]);
        Assert.True(sdkExitCode == 0, installedSdks);
        Assert.SkipWhen(!installedSdks.Split('\n').Any(line => line.StartsWith("11.0.", StringComparison.Ordinal)),
            "The .NET 11 SDK is required.");
        Write("global.json", """{"sdk":{"version":"11.0.100","rollForward":"latestFeature"}}""");
        var project = Write("App/App.vbproj", Project($"<TargetFramework>{framework}</TargetFramework>"));
        Write("App/Directory.Build.targets", "<Project><PropertyGroup><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
        Write("App/SharedForm.vb", "Public Class SharedForm\n    Inherits System.Windows.Forms.Form\nEnd Class\n");
        var originalProject = await File.ReadAllBytesAsync(project);
        var builder = new MsBuildBuildService();
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };

        var result = await builder.BuildAsync(project);

        Assert.True(result.Succeeded, output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "App", "bin", "basalt", "Debug", "net11.0", "App.dll")));
        Assert.Equal(originalProject, await File.ReadAllBytesAsync(project));
    }

    [Fact]
    public async Task PortableRunSelectsTheFrameworkFromAnOutputWithoutATargetFrameworkDirectory()
    {
        var runtimeConfig = Write("custom/App.runtimeconfig.json",
            """{"runtimeOptions":{"tfm":"net11.0"}}""");
        var assembly = Path.Combine(Path.GetDirectoryName(runtimeConfig)!, "App.dll");
        const string portableArgument = "-p:BeforeMicrosoftNETSdkTargets=retarget.targets";

        var arguments = await WindowsDesktopProjectCompatibility.WithBuiltFrameworkAsync(
            [portableArgument], assembly);

        Assert.Equal(new[] { portableArgument, "--framework", "net11.0" }, arguments);
    }

    [Fact]
    public async Task PortableRetargetingPreservesBothModernTargetsForProjectReferences()
    {
        var project = Write("Library.vbproj", Project(
            "<TargetFrameworks>net48; net11.0-Windows10.0.19041.0; net10.0-windows</TargetFrameworks><UseWindowsForms>true</UseWindowsForms>"));
        var retargeting = Path.Combine(
            WindowsDesktopProjectCompatibility.FilesDirectory, "Basalt.WindowsDesktop.Retarget.targets");

        var (exitCode, output) = await RunDotnetAsync(_root,
        [
            "msbuild", project, "-nologo", "-getProperty:TargetFrameworks",
            "-p:_BasaltOutsideSourceRoot=true", $"-p:BeforeMicrosoftNETSdkTargets={retargeting}"
        ]);

        Assert.True(exitCode == 0, output);
        Assert.Equal("net10.0;net11.0", output.Trim());
    }

    [Fact]
    public async Task MultiTargetedWindowsProjectBuildsAsOneNet10Project()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows builds the projects with the real WinForms.");
        WindowsDesktopSamples.RequireSources();

        // net48 would need its reference assemblies; the retargeting replaces
        // the whole TargetFrameworks list, so it must never be asked for them,
        // and the build must not stay a cross-targeting (outer) build.
        var lib = Write("Multi/Multi.vbproj", Project(
            "<TargetFrameworks>net48;net8.0-windows</TargetFrameworks><UseWindowsForms>true</UseWindowsForms><RootNamespace></RootNamespace>"));
        Write("Multi/Thing.vb", "Public Class Thing\n    Public Property L As System.Windows.Forms.Label\nEnd Class\n");

        var builder = new MsBuildBuildService();
        var output = new StringBuilder();
        builder.OutputReceived += (_, line) => { lock (output) output.AppendLine(line); };
        var result = await builder.BuildAsync(lib);

        Assert.True(result.Succeeded, output.ToString());
        Assert.True(File.Exists(Path.Combine(_root, "Multi", "bin", "basalt", "Debug", "net10.0", "Multi.dll")),
            output.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "Multi", "bin", "basalt", "Debug", "net48")));
    }

    [AvaloniaTheory]
    [InlineData("10.0.")]
    [InlineData("11.0.")]
    public async Task BuildAndCleanUseTheSdkPinnedByTheProject(string sdkVersionPrefix)
    {
        var (exitCode, installedSdks) = await RunDotnetAsync(_root, ["--list-sdks"]);
        Assert.True(exitCode == 0, installedSdks);
        var sdk = installedSdks.Split('\n').Select(line => line.Split(' ')[0])
            .FirstOrDefault(version => version.StartsWith(sdkVersionPrefix, StringComparison.Ordinal) && !version.Contains('-'));
        Assert.SkipWhen(sdk is null, $"The {sdkVersionPrefix} SDK is required for this test.");

        Write("global.json", $$"""
            {
                "sdk": { "version": "{{sdk}}", "rollForward": "disable" }
            }
            """);
        var project = Write("App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="RecordBuildSdk" AfterTargets="Build">
                <WriteLinesToFile File="build-sdk.txt" Lines="$(NETCoreSdkVersion)" Overwrite="true" />
              </Target>
              <Target Name="RecordCleanSdk" AfterTargets="Clean">
                <WriteLinesToFile File="clean-sdk.txt" Lines="$(NETCoreSdkVersion)" Overwrite="true" />
              </Target>
            </Project>
            """);
        Write("App/ProjectType.vb", "Public Class ProjectType\nEnd Class");

        using var model = new MainWindowViewModel();
        await model.OpenSolutionAsync(project);
        Assert.True(await model.BuildProjectForTestsAsync(), string.Join(Environment.NewLine, model.BuildOutput));
        Assert.True(await model.CleanAsync(), string.Join(Environment.NewLine, model.BuildOutput));

        var directory = Path.GetDirectoryName(project)!;
        Assert.Equal(sdk, (await File.ReadAllTextAsync(Path.Combine(directory, "build-sdk.txt"))).Trim());
        Assert.Equal(sdk, (await File.ReadAllTextAsync(Path.Combine(directory, "clean-sdk.txt"))).Trim());
        Assert.False(File.Exists(Path.Combine(directory, "bin", "Debug", "net10.0", "App.dll")));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunMenuStartsTheBuiltNet11VariantOfAMultitargetWinFormsProject(bool linkForm)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses the native WinForms targets.");
        WindowsDesktopSamples.RequireSources();
        var (exitCode, installedSdks) = await RunDotnetAsync(_root, ["--list-sdks"]);
        Assert.True(exitCode == 0, installedSdks);
        var sdk = installedSdks.Split('\n').Select(line => line.Split(' ')[0])
            .FirstOrDefault(version => version.StartsWith("11.0.", StringComparison.Ordinal) && !version.Contains('-'));
        Assert.SkipWhen(sdk is null, "The .NET 11 SDK is required for the multitarget launch.");

        Write("global.json", $$"""
            {
                "sdk": { "version": "{{sdk}}" }
            }
            """);
        var link = linkForm ? """<Compile Include="../Shared/SharedForm.vb" Link="Forms/SharedForm.vb" />""" : "";
        var project = Write("App/App.vbproj", Project("""
            <TargetFrameworks>net10.0-windows;net11.0-windows</TargetFrameworks>
            <OutputType>Exe</OutputType>
            <UseWindowsForms>true</UseWindowsForms>
            """, link.Length == 0 ? "" : $"<ItemGroup>{link}</ItemGroup>"));
        var marker = Path.Combine(Path.GetDirectoryName(project)!, "started.txt");
        Write(linkForm ? "Shared/SharedForm.vb" : "App/SharedForm.vb", """
            Public Class SharedForm
                Inherits System.Windows.Forms.Form
            End Class
            """);
        Write("App/Program.vb", """
            Module Program
                Sub Main()
                    IO.File.WriteAllText("started.txt", Environment.Version.Major.ToString() &
                        "/" & GetType(SharedForm).BaseType.Assembly.GetName().Name)
                End Sub
            End Module
            """);
        var originalProject = await File.ReadAllBytesAsync(project);

        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenSolutionAsync(project);
        await host.SettleAsync();
        viewModel.RunInTerminal = null;
        UserJourneyItemsTests.InvokeMenu(host.Window,
            Localizer.Get(StringKeys.MenuRun), Localizer.Get(StringKeys.MenuRunWithoutDebugging));

        for (var attempt = 0; attempt < 600 && (!File.Exists(marker) || viewModel.IsRunning); attempt++)
            await host.SettleAsync(1);

        Assert.True(File.Exists(marker), string.Join(Environment.NewLine, viewModel.BuildOutput));
        Assert.Equal("11/System.Windows.Forms", await File.ReadAllTextAsync(marker));
        Assert.Equal(originalProject, await File.ReadAllBytesAsync(project));
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(string directory, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // The build must use the MSBuild of the SDK "dotnet" resolves here,
        // not the one this test process registered for itself.
        MsBuildChildEnvironment.Restore(startInfo.Environment);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }
}
