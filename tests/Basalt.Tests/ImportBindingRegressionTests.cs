using Basalt.Workspace;
using Basalt.Core.Model;

namespace Basalt.Tests;

public sealed class ImportBindingRegressionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("basalt-import-bindings-").FullName;

    [Theory]
    [InlineData("System.Math", "Abs(-2)")]
    [InlineData("System.Linq", "From value In New Integer() {1} Select value")]
    [InlineData("System.[Text]", "New StringBuilder()")]
    [InlineData("[System].Text", "New StringBuilder()")]
    public async Task RemovingUnusedImportsPreservesSemanticallyUsedTypeAndEscapedImports(string import, string expression)
    {
        var project = Path.Combine(_folder, "Bindings.vbproj");
        var path = Path.Combine(_folder, "Program.vb");
        var source = $"Imports System.IO\nImports {import}\nModule Program\nSub Main()\nDim computedValue = {expression}\nEnd Sub\nEnd Module\n";
        await File.WriteAllTextAsync(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace></PropertyGroup><ItemGroup><Import Remove=\"System.Linq\" /></ItemGroup></Project>");
        await File.WriteAllTextAsync(path, source);
        using var language = new RoslynLanguageService();
        await language.OpenSolutionAsync(project);
        var preview = await language.PreviewTidyImportsAsync(path);
        Assert.True(preview.CanApply, preview.Problem);
        var change = Assert.Single(preview.Changes);
        Assert.Contains("Imports " + import, change.NewText, StringComparison.Ordinal);
        Assert.DoesNotContain("Imports System.IO", change.NewText, StringComparison.Ordinal);
        var diagnostics = await language.GetDiagnosticsAsync(path, change.NewText);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task CleanupPreservesCommentsBetweenImportsAndOnRemovedStatements()
    {
        var project = Path.Combine(_folder, "Comments.vbproj");
        var path = Path.Combine(_folder, "Program.vb");
        const string source = "Imports System.IO ' Keep the migration note.\n"
            + "' Builder support is intentionally explicit.\nImports System.Text\n"
            + "Module Program\nSub Main()\nDim value = New StringBuilder()\nEnd Sub\nEnd Module\n";
        await File.WriteAllTextAsync(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(path, source);
        using var language = new RoslynLanguageService();
        await language.OpenSolutionAsync(project);

        var preview = await language.PreviewTidyImportsAsync(path);
        var change = Assert.Single(preview.Changes);
        Assert.Contains("' Keep the migration note.", change.NewText, StringComparison.Ordinal);
        Assert.Contains("' Builder support is intentionally explicit.", change.NewText, StringComparison.Ordinal);
        Assert.Contains("Imports System.Text", change.NewText, StringComparison.Ordinal);
        Assert.DoesNotContain("Imports System.IO", change.NewText, StringComparison.Ordinal);
        var diagnostics = await language.GetDiagnosticsAsync(path, change.NewText);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task RemovingAConditionalImportKeepsBalancedDirectivesAndCompilableCode()
    {
        var project = Path.Combine(_folder, "Directives.vbproj");
        var path = Path.Combine(_folder, "Program.vb");
        const string source = "#If True Then\nImports System.IO\n#Else\nImports System.Text\n#End If\n"
            + "Imports System.Math\nModule Program\nSub Main()\nDim value = Abs(-1)\nEnd Sub\nEnd Module\n";
        await File.WriteAllTextAsync(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(path, source);
        using var language = new RoslynLanguageService();
        await language.OpenSolutionAsync(project);

        var preview = await language.PreviewTidyImportsAsync(path);
        var change = Assert.Single(preview.Changes);
        Assert.Contains("#If True Then", change.NewText, StringComparison.Ordinal);
        Assert.Contains("#Else", change.NewText, StringComparison.Ordinal);
        Assert.Contains("#End If", change.NewText, StringComparison.Ordinal);
        Assert.DoesNotContain("Imports System.IO", change.NewText, StringComparison.Ordinal);
        var diagnostics = await language.GetDiagnosticsAsync(path, change.NewText);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    public void Dispose() => ScratchFolder.Delete(_folder);
}
