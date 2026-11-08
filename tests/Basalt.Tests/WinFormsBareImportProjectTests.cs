using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// Bare WinForms type imports in projects loaded through the normal desktop compatibility path.
/// </summary>
[Collection(WindowsDesktopCollection.Name)]
public sealed class WinFormsBareImportProjectTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-winforms-bare-import-" + Guid.NewGuid().ToString("N"));

    public WinFormsBareImportProjectTests() => Directory.CreateDirectory(_root);

    public void Dispose() => WindowsDesktopSamples.DeleteQuietly(_root);

    [Theory]
    [InlineData("MessageBox", "MessageBox")]
    [InlineData("Public Class Probe\nMessageBox\nEnd Class", "MessageBox")]
    [InlineData("Public Class Probe\nPublic Sub Run()\nMessageBox.\nEnd Sub\nEnd Class", "MessageBox.")]
    [InlineData("Public Class Probe\nPublic Sub Run()\nMessageBox.Show(\"Hello\")\nEnd Sub\nEnd Class", "MessageBox.Show(\"Hello\")")]
    [InlineData("Public Class Probe\nPublic Sub Run()\nConsole.WriteLine(MessageBox)\nEnd Sub\nEnd Class", "MessageBox")]
    public async Task OffersAnActionableFormsImportForABareMessageBox(string code, string expression)
    {
        if (!OperatingSystem.IsWindows())
            WindowsDesktopSamples.RequireSources();

        var projectPath = Path.Combine(_root, "Probe.vbproj");
        await File.WriteAllTextAsync(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0-windows</TargetFramework>
                <UseWindowsForms>true</UseWindowsForms>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
              <ItemGroup><Import Remove="System.Windows.Forms" /></ItemGroup>
            </Project>
            """);

        var sourcePath = Path.Combine(_root, "Probe.vb");
        await File.WriteAllTextAsync(sourcePath, code);

        using var language = new RoslynLanguageService();
        await language.OpenSolutionAsync(projectPath);

        var solution = Assert.IsAssignableFrom<Microsoft.CodeAnalysis.Solution>(language.CurrentSolution);
        var project = Assert.Single(solution.Projects, candidate => candidate.FilePath == projectPath);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains(project.ProjectReferences, reference =>
                solution.GetProject(reference.ProjectId)?.Name == "Basalt.Forms");
        }

        var actions = await language.GetQuickActionsAsync(
            sourcePath,
            code,
            code.IndexOf(expression, StringComparison.Ordinal) + expression.Length);
        var compilation = await project.GetCompilationAsync();
        var type = compilation?.GetTypeByMetadataName("System.Windows.Forms.MessageBox");
        var imports = (project.CompilationOptions as Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions)?
            .GlobalImports.Select(import => import.Name) ?? [];
        Assert.NotNull(type);
        Assert.DoesNotContain(imports, name => string.Equals(name, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase));
        var action = Assert.Single(actions, candidate =>
            candidate.Title.Contains("System.Windows.Forms", StringComparison.Ordinal));
        var preview = await language.PreviewQuickActionAsync(sourcePath, action);

        Assert.True(preview.CanApply, preview.Problem);
        var change = Assert.Single(preview.Changes);
        Assert.Equal(sourcePath, change.FilePath);
        Assert.Equal(code, change.OriginalText);
        Assert.Contains("Imports System.Windows.Forms", change.NewText, StringComparison.Ordinal);
        Assert.Equal(code, await File.ReadAllTextAsync(sourcePath));
    }
}
