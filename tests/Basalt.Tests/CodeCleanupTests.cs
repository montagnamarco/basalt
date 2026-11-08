using Basalt.Core.Model;
using Basalt.Core.Settings;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class CodeCleanupTests : IDisposable
{
    private const string Source =
        "Imports System.Text\n"
        + "Imports System.IO\n"
        + "Public Class Probe\n"
        + "Private filePath As String\n"
        + "Public Function Name() As String\n"
        + "Return Path.GetFileName(filePath)   \n"
        + "End Function\n"
        + "End Class";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-cleanup-").FullName;
    private readonly RoslynLanguageService _languageService = new();
    private readonly RoslynFormattingService _formattingService = new();

    public void Dispose()
    {
        _languageService.Dispose();
        _formattingService.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<string> OpenAsync(string source, string? editorConfig = null)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "Probe.vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);

        if (editorConfig is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(_root, ".editorconfig"), editorConfig);
        }

        var path = Path.Combine(_root, "Program.vb");
        await File.WriteAllTextAsync(path, source);
        await _languageService.OpenSolutionAsync(Path.Combine(_root, "Probe.vbproj"));

        return path;
    }

    [Fact]
    public async Task CleanupRemovesUnusedImportsFormatsAndAppliesSaveRules()
    {
        var path = await OpenAsync(
            Source,
            "root = true\n[*.vb]\ntrim_trailing_whitespace = true\ninsert_final_newline = true\n");

        var preview = await _languageService.PreviewCodeCleanupAsync(
            path, Source, _formattingService.ForFile(path), new IdeSettings());

        Assert.True(preview.CanApply, preview.Problem);

        var cleaned = Assert.Single(preview.Changes).NewText;
        Assert.StartsWith("Imports System.IO\n", cleaned);
        Assert.DoesNotContain("Imports System.Text", cleaned, StringComparison.Ordinal);
        Assert.Contains("    Private filePath As String", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("   \n", cleaned, StringComparison.Ordinal);
        Assert.EndsWith("End Class\n", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupUsesTheCapturedEditorSnapshotForSemanticImportAnalysis()
    {
        var path = await OpenAsync(Source);
        var changed = Source.Replace(
            "Return Path.GetFileName(filePath)",
            "Return Path.Combine(filePath, Path.GetFileName(filePath))",
            StringComparison.Ordinal);

        var preview = await _languageService.PreviewCodeCleanupAsync(
            path, changed, _formattingService.ForFile(path), new IdeSettings());

        Assert.True(preview.CanApply, preview.Problem);
        Assert.StartsWith("Imports System.IO\n", preview.Changes[0].NewText);
        Assert.DoesNotContain("Imports System.Text", preview.Changes[0].NewText, StringComparison.Ordinal);
        Assert.Contains("Path.Combine", preview.Changes[0].NewText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupRefusesFilesThatAreNotNativeVisualBasic()
    {
        var path = await OpenAsync(Source);

        var preview = await _languageService.PreviewCodeCleanupAsync(
            Path.ChangeExtension(path, ".cs"),
            Source,
            _formattingService.ForFile(path),
            new IdeSettings());

        Assert.False(preview.CanApply);
        Assert.Empty(preview.Changes);
    }
}
