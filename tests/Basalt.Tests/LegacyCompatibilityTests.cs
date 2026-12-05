using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class LegacyCompatibilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-legacy-desktop-").FullName;

    private const string LegacyProject = """
        <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup>
          <ItemGroup><Reference Include="System.Windows.Forms, Version=4.0.0.0, Culture=neutral" /></ItemGroup>
        </Project>
        """;

    [Fact]
    public void LegacyProjectIsReportedOffWindowsButNotOnWindows()
    {
        var project = Write("App/App.vbproj", LegacyProject);

        var nonWindows = WindowsDesktopProjectCompatibility.Resolve(project, isWindows: false, sourceRoot: null);
        var windows = WindowsDesktopProjectCompatibility.Resolve(project, isWindows: true, sourceRoot: null);

        Assert.Equal([project], nonWindows.LegacyWindowsFormsProjects);
        Assert.Empty(windows.LegacyWindowsFormsProjects);
        Assert.Empty(nonWindows.Properties);
        Assert.False(nonWindows.SourcesMissing);
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup><ItemGroup><Reference Include=\"System.Windows.Forms\" /></ItemGroup></Project>")]
    [InlineData("<Project><PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup><ItemGroup><Reference Include=\"System.Drawing\" /></ItemGroup></Project>")]
    public void SdkProjectsAndLegacyNonFormsProjectsAreNotReported(string content)
    {
        var project = Write("App/App.vbproj", content);

        var decision = WindowsDesktopProjectCompatibility.Resolve(project, isWindows: false, sourceRoot: null);

        Assert.Empty(decision.LegacyWindowsFormsProjects);
    }

    [Fact]
    public void SolutionAndLiteralReferencesFindLegacyProjectsOnceEvenWithCycles()
    {
        var legacy = Write("Legacy/Legacy.vbproj", LegacyProject.Replace(
            "</Project>", "<ItemGroup><ProjectReference Include=\"..\\App\\App.vbproj\" /></ItemGroup></Project>"));
        var app = Write("App/App.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><ProjectReference Include="..\Legacy\Legacy.vbproj" /></ItemGroup>
            </Project>
            """);
        var solution = Write("App.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "App", "App\App.vbproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{F184B08F-C81C-45F6-A57F-5ABD9991F28F}") = "Legacy", "Legacy\Legacy.vbproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """);

        var projectDecision = WindowsDesktopProjectCompatibility.Resolve(app, isWindows: false, sourceRoot: null);
        var solutionDecision = WindowsDesktopProjectCompatibility.Resolve(solution, isWindows: false, sourceRoot: null);

        Assert.Equal([legacy], projectDecision.LegacyWindowsFormsProjects);
        Assert.Equal([legacy], solutionDecision.LegacyWindowsFormsProjects);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task OpeningASolutionExplainsUnconditionalComDeclarations()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows evaluates COM references with native tooling.");
        var comProject = Write("Interop/Interop.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><COMFileReference Include="Vendor.tlb" /></ItemGroup>
            </Project>
            """);
        Write("Conditional/Conditional.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup Condition="'$(EnableCom)' == 'true'"><COMReference Include="Vendor" /></ItemGroup>
            </Project>
            """);
        var solution = Write("Desktop.slnx", """
            <Solution>
              <Project Path="Interop/Interop.vbproj" />
              <Project Path="Conditional/Conditional.vbproj" />
            </Solution>
            """);
        var original = await File.ReadAllBytesAsync(comProject);
        using var viewModel = new MainWindowViewModel();

        await viewModel.OpenSolutionAsync(solution);

        var message = Assert.Single(viewModel.BuildOutput.Where(line =>
            line.Contains("declares Windows COM references", StringComparison.Ordinal)));
        Assert.Contains("Interop.vbproj", message);
        Assert.Equal(original, await File.ReadAllBytesAsync(comProject));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task OpeningAMixedSolutionExplainsOnlyItsUnconditionalWpfProject()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows evaluates WPF projects with the native desktop SDK.");
        var wpfProject = Write("Wpf/Wpf.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup>
            </Project>
            """);
        Write("Conditional/Conditional.vbproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(EnableWpf)' == 'true'"><UseWPF>true</UseWPF></PropertyGroup>
            </Project>
            """);
        var solution = Write("Desktop.slnx", """
            <Solution>
              <Project Path="Wpf/Wpf.vbproj" />
              <Project Path="Conditional/Conditional.vbproj" />
            </Solution>
            """);
        var original = await File.ReadAllBytesAsync(wpfProject);
        using var viewModel = new MainWindowViewModel();

        await viewModel.OpenSolutionAsync(solution);

        var message = Assert.Single(viewModel.BuildOutput.Where(line =>
            line.Contains("declares WPF support", StringComparison.Ordinal)));
        Assert.Contains("Wpf.vbproj", message);
        Assert.Equal(original, await File.ReadAllBytesAsync(wpfProject));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task OpeningLegacyProjectReportsMigrationBeforeWorkspaceLoad()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows can open legacy Windows Forms projects without this warning.");
        var project = Write("App/App.vbproj", LegacyProject);
        using var viewModel = new MainWindowViewModel();

        await viewModel.OpenSolutionAsync(project);

        Assert.Contains(Localizer.Get(StringKeys.BuildLegacyWindowsFormsProject, project), viewModel.BuildOutput);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task BuildingLegacyProjectKeepsMigrationWarningAndDoesNotChangeProject()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows can build legacy Windows Forms projects without this warning.");
        var project = Write("App/App.vbproj", LegacyProject);
        var original = await File.ReadAllBytesAsync(project);
        using var viewModel = new MainWindowViewModel();
        await viewModel.OpenSolutionAsync(project);

        await viewModel.BuildCommand.ExecuteAsync(null);

        Assert.Contains(Localizer.Get(StringKeys.BuildLegacyWindowsFormsProject, project), viewModel.BuildOutput);
        Assert.Equal(original, await File.ReadAllBytesAsync(project));
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => WindowsDesktopSamples.DeleteQuietly(_root);
}
