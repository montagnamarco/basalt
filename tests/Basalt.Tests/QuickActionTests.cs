using Basalt.Core.Model;
using Basalt.Workspace;

namespace Basalt.Tests;

/// <summary>
/// The fixes offered for problems in the code.
///
/// Run against real compilations: the point of using Roslyn's own providers is
/// that they behave as they do in Visual Studio, and only a real workspace
/// shows whether they were found and applied at all.
/// </summary>
public sealed class QuickActionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "basalt-quickfix", Guid.NewGuid().ToString("N"));

    private string CreateProject(SourceLanguage language, string sourceCode)
    {
        Directory.CreateDirectory(_root);

        var isVb = language == SourceLanguage.VisualBasic;
        var projectPath = Path.Combine(_root, isVb ? "Probe.vbproj" : "Probe.csproj");
        var sourcePath = Path.Combine(_root, isVb ? "Program.vb" : "Program.cs");

        File.WriteAllText(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        File.WriteAllText(sourcePath, sourceCode);

        return sourcePath;
    }

    private async Task<RoslynLanguageService> OpenAsync(SourceLanguage language)
    {
        var service = new RoslynLanguageService();

        await service.OpenSolutionAsync(Path.Combine(
            _root, language == SourceLanguage.VisualBasic ? "Probe.vbproj" : "Probe.csproj"));

        return service;
    }

    [Theory]
    [InlineData("MessageBox")]
    [InlineData("MessageBox   ")]
    [InlineData("MessageBox.Show(\"Hello\")   ")]
    [InlineData("MessageBox.Show(\"Hello\")")]
    [InlineData("MessageBox.")]
    [InlineData("messagebox.")]
    [InlineData("MessageBox.Show")]
    public async Task OffersFormsImportAfterAnIncompleteMessageBoxMemberAccess(string expression)
    {
        var code = $"Public Class Probe\nPublic Sub M()\n{expression}\nEnd Sub\nEnd Class";
        var path = CreateProject(SourceLanguage.VisualBasic, code);
        var project = Path.Combine(_root, "Probe.vbproj");
        var xml = System.Xml.Linq.XDocument.Load(project);
        xml.Root!.Add(new System.Xml.Linq.XElement("ItemGroup",
            new System.Xml.Linq.XElement("Reference", new System.Xml.Linq.XAttribute("Include", "System.Windows.Forms"),
                new System.Xml.Linq.XElement("HintPath", typeof(System.Windows.Forms.MessageBox).Assembly.Location))));
        xml.Save(project);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);
        var actions = await service.GetQuickActionsAsync(path, code.IndexOf(expression, StringComparison.Ordinal) + expression.Length);
        var previews = await Task.WhenAll(actions.Select(action => service.PreviewQuickActionAsync(path, action)));
        Assert.Contains(previews, preview => preview.CanApply && preview.Changes.Any(change =>
            change.NewText.Contains("Imports System.Windows.Forms", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("MessageBox")]
    [InlineData("Public Class Probe\nMessageBox\nEnd Class")]
    [InlineData("Module Probe\nMessageBox\nEnd Module")]
    public async Task BareMessageBoxOffersAnImportWhileTheDeclarationIsStillIncomplete(string code)
    {
        var path = CreateProject(SourceLanguage.VisualBasic, code);
        var project = Path.Combine(_root, "Probe.vbproj");
        var xml = System.Xml.Linq.XDocument.Load(project);
        xml.Root!.Add(new System.Xml.Linq.XElement("ItemGroup",
            new System.Xml.Linq.XElement("Reference", new System.Xml.Linq.XAttribute("Include", "System.Windows.Forms"),
                new System.Xml.Linq.XElement("HintPath", typeof(System.Windows.Forms.MessageBox).Assembly.Location))));
        xml.Save(project);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var actions = await service.GetQuickActionsAsync(path, code, code.IndexOf("MessageBox", StringComparison.Ordinal) + 10);
        Assert.Contains(actions, action => action.Title.Contains("System.Windows.Forms", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MessageBox")]
    [InlineData("Public Class Probe\nPublic Sub Test()\nMessageBox\nEnd Sub\nEnd Class")]
    [InlineData("' Keep this header.\r\nOption Strict On\r\nPublic Class Probe\r\nMessageBox\r\nEnd Class\r\n")]
    public async Task StandaloneVisualBasicFileOffersAnActionableImport(string code)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "Loose.vb");
        await File.WriteAllTextAsync(path, code);
        using var service = new RoslynLanguageService();

        var actions = await service.GetQuickActionsAsync(path, code,
            code.IndexOf("MessageBox", StringComparison.Ordinal) + "MessageBox".Length);
        var action = Assert.Single(actions, candidate => candidate.Title == "Imports System.Windows.Forms");
        var preview = await service.PreviewQuickActionAsync(path, action);
        Assert.True(preview.CanApply, preview.Problem);
        var change = Assert.Single(preview.Changes);
        Assert.Equal(path, change.FilePath);
        Assert.Equal(code, change.OriginalText);
        Assert.Contains("Imports System.Windows.Forms", change.NewText, StringComparison.Ordinal);
        Assert.Equal(change.NewText, await service.ApplyQuickActionAsync(path, action));
        Assert.Equal(code, await File.ReadAllTextAsync(path));
        if (code.StartsWith("' Keep this header.", StringComparison.Ordinal))
        {
            Assert.StartsWith("' Keep this header.\r\nOption Strict On\r\n", change.NewText);
            Assert.DoesNotContain("\n", change.NewText.Replace("\r\n", "", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Public Class Probe\nPublic Sub Test()\nDim text = \"MessageBox\"\nEnd Sub\nEnd Class")]
    [InlineData("Public Class Probe\n' MessageBox\nEnd Class")]
    [InlineData("Public Class Probe\nPublic Sub Test()\nDim MessageBox As Integer\nMessageBox = 1\nEnd Sub\nEnd Class")]
    [InlineData("#If MessageBox Then\n#End If\nPublic Class Probe\nEnd Class")]
    public async Task DoesNotOfferATypeImportForLiteralCommentLocalOrConditionalNames(string code)
    {
        var path = CreateProject(SourceLanguage.VisualBasic, code);
        var project = Path.Combine(_root, "Probe.vbproj");
        var xml = System.Xml.Linq.XDocument.Load(project);
        xml.Root!.Add(new System.Xml.Linq.XElement("ItemGroup",
            new System.Xml.Linq.XElement("Reference", new System.Xml.Linq.XAttribute("Include", "System.Windows.Forms"),
                new System.Xml.Linq.XElement("HintPath", typeof(System.Windows.Forms.MessageBox).Assembly.Location))));
        xml.Save(project);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var actions = await service.GetQuickActionsAsync(path, code,
            code.LastIndexOf("MessageBox", StringComparison.Ordinal) + "MessageBox".Length);
        Assert.DoesNotContain(actions, action => action.Title.Contains("System.Windows.Forms", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportActionFixesAnUnsavedTypeWithoutChangingTheWorkspace()
    {
        const string original = "Public Class Probe\nEnd Class";
        const string edited = "Option Strict On\nPublic Class Probe\nPublic Sub M()\nDim value As New StringBuilder()\nEnd Sub\nEnd Class";
        var path = CreateProject(SourceLanguage.VisualBasic, original);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);
        var actions = await service.GetQuickActionsAsync(path, edited,
            edited.IndexOf("StringBuilder", StringComparison.Ordinal) + 2);
        var previews = await Task.WhenAll(actions.Select(action => service.PreviewQuickActionAsync(path, action)));
        var import = Assert.Single(previews, preview => preview.CanApply &&
            preview.Changes.Any(change => change.NewText.Contains("Imports System.Text", StringComparison.Ordinal)));
        Assert.Contains("Option Strict On", import.Changes[0].NewText);
        Assert.Contains("New StringBuilder()", import.Changes[0].NewText);
        Assert.Equal(edited, import.Changes[0].OriginalText);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TidyImportsIsOfferedWithoutADiagnosticAtTheCaret()
    {
        const string code = "Imports System.Text\nImports System.IO\nPublic Class Probe\nPrivate value As StringBuilder\nEnd Class";
        var path = CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);
        var actions = await service.GetQuickActionsAsync(path, code.IndexOf("Probe", StringComparison.Ordinal));
        var action = Assert.Single(actions, candidate => candidate.Title ==
            Basalt.Core.Localization.Localizer.Get("Editor_SmartTagTidyImports"));
        var preview = await service.PreviewQuickActionAsync(path, action);
        Assert.True(preview.CanApply);
        Assert.Contains("Imports System.Text", preview.Changes[0].NewText);
        Assert.DoesNotContain("Imports System.IO", preview.Changes[0].NewText);
        Assert.Equal(code, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task FindsRoslynsOwnFixProviders()
    {
        // If the Features assemblies do not load, every later test would fail
        // for that one reason; this says so directly.
        // Visual Basic imports System.Collections.Generic project-wide, so a
        // List needs no fix; System.Text is not imported by default.
        const string code = """
            Public Class Probe
                Public Sub M()
                    Dim builder As New StringBuilder()
                End Sub
            End Class
            """;

        CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var path = Path.Combine(_root, "Program.vb");

        var actions = await service.GetQuickActionsAsync(
            path, code.IndexOf("StringBuilder(", StringComparison.Ordinal) + 2);

        // The type is unknown without its namespace, so something should be
        // offered — importing it, at least.
        Assert.NotEmpty(actions);
    }

    [Fact]
    public async Task OffersToImportAMissingNamespaceInVisualBasic()
    {
        // Visual Basic imports System.Collections.Generic project-wide, so a
        // List needs no fix; System.Text is not imported by default.
        const string code = """
            Public Class Probe
                Public Sub M()
                    Dim builder As New StringBuilder()
                End Sub
            End Class
            """;

        CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var actions = await service.GetQuickActionsAsync(
            Path.Combine(_root, "Program.vb"),
            code.IndexOf("StringBuilder(", StringComparison.Ordinal) + 2);

        Assert.Contains(actions, a =>
            a.Title.Contains("System.Text", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppliesTheImportItOffered()
    {
        // Visual Basic imports System.Collections.Generic project-wide, so a
        // List needs no fix; System.Text is not imported by default.
        const string code = """
            Public Class Probe
                Public Sub M()
                    Dim builder As New StringBuilder()
                End Sub
            End Class
            """;

        CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var path = Path.Combine(_root, "Program.vb");

        var actions = await service.GetQuickActionsAsync(
            path, code.IndexOf("StringBuilder(", StringComparison.Ordinal) + 2);

        var import = actions.First(a =>
            a.Title.Contains("System.Text", StringComparison.Ordinal));

        var updated = await service.ApplyQuickActionAsync(path, import);

        Assert.NotNull(updated);
        Assert.Contains("Imports System.Text", updated!);
    }

    [Fact]
    public async Task OffersNothingWhereThereIsNoProblem()
    {
        const string code = """
            Public Class Probe
                Public Sub M()
                    Dim x As Integer = 1
                End Sub
            End Class
            """;

        CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var actions = await service.GetQuickActionsAsync(
            Path.Combine(_root, "Program.vb"),
            code.IndexOf("Dim x", StringComparison.Ordinal) + 4);

        Assert.Empty(actions);
    }

    [Fact]
    public async Task OffersEachFixOnlyOnce()
    {
        // Visual Basic imports System.Collections.Generic project-wide, so a
        // List needs no fix; System.Text is not imported by default.
        const string code = """
            Public Class Probe
                Public Sub M()
                    Dim builder As New StringBuilder()
                End Sub
            End Class
            """;

        CreateProject(SourceLanguage.VisualBasic, code);
        using var service = await OpenAsync(SourceLanguage.VisualBasic);

        var actions = await service.GetQuickActionsAsync(
            Path.Combine(_root, "Program.vb"),
            code.IndexOf("StringBuilder(", StringComparison.Ordinal) + 2);

        var titles = actions.Select(a => a.Title).ToList();

        Assert.Equal(titles.Count, titles.Distinct().Count());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
