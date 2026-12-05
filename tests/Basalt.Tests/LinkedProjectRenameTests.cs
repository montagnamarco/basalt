using Basalt.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Tests;

/// <summary>Renaming a declaration in a linked file must account for every owning project.</summary>
public sealed class LinkedProjectRenameTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-linked-rename-").FullName;

    private const string SharedSource = """
        Public Class SharedTarget
            Public Function Price() As Integer
                Return 5
            End Function
        End Class
        """;

    private const string ConsumerSource = """
        Public Class Consumer
            Public Function Read(target As SharedTarget) As Integer
                Return target.Price()
            End Function
        End Class
        """;

    [Fact]
    public async Task RenamePreviewReachesBothProjectsAndPreservesUnsavedText()
    {
        var solutionPath = WriteSolution();
        var sharedPath = Path.Combine(_root, "Shared.vb");
        var firstPath = Path.Combine(_root, "First", "Consumer.vb");
        var secondPath = Path.Combine(_root, "Second", "Consumer.vb");
        var unsavedShared = "' Unsaved shared edit\n" + SharedSource;
        var unsavedFirst = "' Unsaved consumer edit\n" + ConsumerSource;
        var build = new MsBuildBuildService();
        var restore = await build.RestoreAsync(solutionPath);
        Assert.True(restore.Succeeded, string.Join(Environment.NewLine, restore.Diagnostics));

        using var service = new RoslynLanguageService();
        await service.OpenSolutionAsync(solutionPath);
        await service.UpdateDocumentAsync(sharedPath, unsavedShared);
        await service.UpdateDocumentAsync(firstPath, unsavedFirst);
        var originalSolution = service.CurrentSolution;
        Assert.NotNull(originalSolution);
        var baselineErrors = await ErrorsAsync(originalSolution);
        Assert.True(baselineErrors.Count == 0, string.Join(Environment.NewLine, baselineErrors));

        var position = unsavedShared.IndexOf("Price()", StringComparison.Ordinal) + 2;
        var preview = await service.PreviewRenameAsync(sharedPath, position, "UpdatedPrice");

        Assert.True(preview.CanApply, preview.Problem);
        var sharedChanges = preview.Changes.Where(change => change.FilePath == sharedPath).ToArray();
        Assert.NotEmpty(sharedChanges);
        var sharedChange = sharedChanges[0];
        var firstChange = Assert.Single(preview.Changes, change => change.FilePath == firstPath);
        var secondChange = Assert.Single(preview.Changes, change => change.FilePath == secondPath);
        Assert.Equal(unsavedShared, sharedChange.OriginalText);
        Assert.Equal(unsavedFirst, firstChange.OriginalText);
        Assert.Contains("' Unsaved shared edit", sharedChange.NewText);
        Assert.Contains("' Unsaved consumer edit", firstChange.NewText);
        Assert.Contains("Function UpdatedPrice()", sharedChange.NewText);
        Assert.Contains("target.UpdatedPrice()", firstChange.NewText);
        Assert.Contains("target.UpdatedPrice()", secondChange.NewText);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(firstPath));
        Assert.Equal(ConsumerSource, await File.ReadAllTextAsync(secondPath));

        var prospective = originalSolution;
        foreach (var change in preview.Changes)
        {
            var documentIds = prospective.Projects
                .SelectMany(project => project.Documents)
                .Where(document => document.FilePath == change.FilePath)
                .Select(document => document.Id)
                .ToArray();
            foreach (var documentId in documentIds)
                prospective = prospective.WithDocumentText(documentId, SourceText.From(change.NewText));
        }

        Assert.Empty(await ErrorsAsync(prospective));
        Assert.Single(sharedChanges);
        Assert.Equal(3, preview.Changes.Count);
    }

    private static async Task<IReadOnlyList<string>> ErrorsAsync(Solution solution)
    {
        var errors = new List<string>();
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync();
            Assert.NotNull(compilation);
            errors.AddRange(compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => $"{project.Name}: {diagnostic}"));
        }

        return errors;
    }

    private string WriteSolution()
    {
        File.WriteAllText(Path.Combine(_root, "Shared.vb"), SharedSource);
        WriteProject("First");
        WriteProject("Second");
        var solutionPath = Path.Combine(_root, "Workspace.slnx");
        File.WriteAllText(solutionPath, """
            <Solution>
              <Project Path="First/First.vbproj" />
              <Project Path="Second/Second.vbproj" />
            </Solution>
            """);
        return solutionPath;
    }

    private void WriteProject(string name)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, name + ".vbproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="../Shared.vb" Link="Shared.vb" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projectDirectory, "Consumer.vb"), ConsumerSource);
    }

    public void Dispose() => ScratchFolder.Delete(_root);
}
