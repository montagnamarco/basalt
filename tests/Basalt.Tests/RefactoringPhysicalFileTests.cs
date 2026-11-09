using Basalt.Workspace.Refactoring;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Tests;

public sealed class RefactoringPhysicalFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-refactor-files-").FullName;

    [Fact]
    public void IdenticalChangesToOnePhysicalFileHaveOnePreviewEntry()
    {
        var path = WriteFile();
        var alias = Path.Combine(_root, "nested", "..", "Shared.vb");
        var preview = PhysicalFileChanges.CreatePreview("Rename",
        [
            new FileChangePreview(path, "before", "after"),
            new FileChangePreview(alias, "before", "after")
        ]);

        Assert.True(preview.CanApply, preview.Problem);
        Assert.Equal(path, Assert.Single(preview.Changes).FilePath);
        Assert.Equal("before", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("different original", "after")]
    [InlineData("before", "different proposal")]
    public void ConflictingLinkedChangesCannotBeApplied(string secondOriginal, string secondProposal)
    {
        var path = WriteFile();
        var preview = PhysicalFileChanges.CreatePreview("Rename",
        [
            new FileChangePreview(path, "before", "after"),
            new FileChangePreview(path, secondOriginal, secondProposal)
        ]);

        Assert.False(preview.CanApply);
        Assert.Empty(preview.Changes);
        Assert.Contains("Shared.vb", preview.Problem);
        Assert.Equal("before", File.ReadAllText(path));
    }

    private string WriteFile()
    {
        var path = Path.Combine(_root, "Shared.vb");
        File.WriteAllText(path, "before");
        return path;
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("divergent")]
    [InlineData("excluded")]
    public async Task EveryLinkedContextMustAgreeBeforeAPhysicalFileEdit(string otherContext)
    {
        var path = WriteFile();
        using var workspace = new AdhocWorkspace();
        var first = workspace.AddProject("First", LanguageNames.VisualBasic);
        var second = workspace.AddProject("Second", LanguageNames.VisualBasic);
        var firstId = DocumentId.CreateNewId(first.Id);
        var secondId = DocumentId.CreateNewId(second.Id);
        var original = workspace.CurrentSolution
            .AddDocument(firstId, "Shared.vb", SourceText.From("before"), filePath: path)
            .AddDocument(secondId, "Shared.vb",
                SourceText.From(otherContext == "divergent" ? "other original" : "before"), filePath: path);
        var updated = original.WithDocumentText(firstId, SourceText.From("after"));
        if (otherContext == "excluded") updated = updated.RemoveProject(second.Id);

        var changes = await PhysicalFileChanges.DescribeAsync(original, updated);
        var preview = PhysicalFileChanges.CreatePreview("Rename", changes);

        Assert.False(preview.CanApply);
        Assert.Empty(preview.Changes);
        Assert.Contains("Shared.vb", preview.Problem);
        Assert.Equal("before", File.ReadAllText(path));
    }

    [Fact]
    public void DistinctFilesOnCaseSensitiveVolumesKeepBothEdits()
    {
        var upper = Path.Combine(_root, "Case.vb");
        var lower = Path.Combine(_root, "case.vb");
        File.WriteAllText(upper, "upper");
        File.WriteAllText(lower, "lower");
        Assert.SkipUnless(File.ReadAllText(upper) == "upper", "This volume does not distinguish filename case.");

        var preview = PhysicalFileChanges.CreatePreview("Rename",
        [
            new FileChangePreview(upper, "before", "after"),
            new FileChangePreview(lower, "before", "after")
        ]);

        Assert.True(preview.CanApply, preview.Problem);
        Assert.Equal(2, preview.Changes.Count);
    }

    public void Dispose() => ScratchFolder.Delete(_root);
}
