using Avalonia.Headless.XUnit;
using Basalt.Core.Model;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>Unsaved linked-file changes must be visible in each owning project.</summary>
public sealed class LinkedProjectBufferTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-linked-project-").FullName;

    private const string SharedSource = """
        Partial Public Class SharedTarget
            Public Property SavedMember As String
        End Class
        """;

    private const string ConsumerSource = """
        Public Class Consumer
            Public Sub Run(target As SharedTarget)
                Dim value = target.
            End Sub
        End Class
        """;

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothProjectsSeeTheUnsavedLinkedBuffer(bool reload)
    {
        var solutionPath = WriteSolution();
        var sharedPath = Path.Combine(_root, "Shared.vb");
        using var shell = new MainWindowViewModel();
        await shell.OpenSolutionAsync(solutionPath);
        await shell.OpenFileAsync(sharedPath);
        var document = Assert.Single(shell.OpenDocuments, candidate => candidate.FilePath == sharedPath);
        await shell.RefreshDiagnosticsAsync(document);

        var unsavedSource = SharedSource.Replace("SavedMember", "UnsavedMember", StringComparison.Ordinal);
        document.Text = unsavedSource;
        await shell.RefreshDiagnosticsAsync(document);
        if (reload)
            await shell.ReloadLanguageServiceAsync();

        Assert.Equal(unsavedSource, document.Text);
        Assert.True(document.IsModified);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        await AssertBothProjectContextsAsync(shell);
    }

    private async Task AssertBothProjectContextsAsync(MainWindowViewModel shell)
    {
        var caret = ConsumerSource.IndexOf("target.", StringComparison.Ordinal) + "target.".Length;
        var firstPath = Path.Combine(_root, "First", "Consumer.vb");
        var secondPath = Path.Combine(_root, "Second", "Consumer.vb");
        var firstItems = await shell.GetCompletionsAsync(firstPath, caret, ConsumerSource);
        var secondItems = await shell.GetCompletionsAsync(secondPath, caret, ConsumerSource);

        AssertProjectItems(firstItems, "FirstOnly", "SecondOnly");
        AssertProjectItems(secondItems, "SecondOnly", "FirstOnly");
    }

    private static void AssertProjectItems(
        IReadOnlyList<CompletionItem> items, string projectMember, string otherProjectMember)
    {
        Assert.Contains(items, item => item.DisplayText == projectMember);
        Assert.DoesNotContain(items, item => item.DisplayText == otherProjectMember);
        Assert.Contains(items, item => item.DisplayText == "UnsavedMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "SavedMember");
    }

    private string WriteSolution()
    {
        File.WriteAllText(Path.Combine(_root, "Shared.vb"), SharedSource);
        WriteProject("First", "FirstOnly");
        WriteProject("Second", "SecondOnly");
        var solutionPath = Path.Combine(_root, "Workspace.slnx");
        File.WriteAllText(solutionPath, """
            <Solution>
              <Project Path="First/First.vbproj" />
              <Project Path="Second/Second.vbproj" />
            </Solution>
            """);
        return solutionPath;
    }

    private void WriteProject(string projectName, string projectMember)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_root, projectName)).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, projectName + ".vbproj"), """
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
        File.WriteAllText(Path.Combine(projectDirectory, "ProjectMembers.vb"), $$"""
            Partial Public Class SharedTarget
                Public Property {{projectMember}} As String
            End Class
            """);
    }

    public void Dispose() => ScratchFolder.Delete(_root);
}
