using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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

    [AvaloniaFact]
    public async Task OpeningLinkedCodeFromAnotherProjectChangesCompletionWithoutLosingEdits()
    {
        using var shell = new MainWindowViewModel();
        await shell.OpenSolutionAsync(WriteSolution());
        var firstProject = Path.Combine(_root, "First", "First.vbproj");
        var secondProject = Path.Combine(_root, "Second", "Second.vbproj");
        var sharedPath = Path.Combine(_root, "Shared.vb");
        SolutionTreeNode LinkedNode(string project) => new("Shared.vb", sharedPath, NodeKind.SourceFile)
        {
            IsLinked = true,
            OwningProjectPath = project
        };

        await shell.OpenExplorerCodeAsync(LinkedNode(firstProject));
        Assert.Equal("First", shell.LinkedEditorProjectName);
        var document = Assert.Single(shell.OpenDocuments);
        document.Text = """
            Partial Public Class SharedTarget
                Public Sub Run()
                    Dim value = Me.
                End Sub
            End Class
            """;
        var caret = document.Text.IndexOf("Me.", StringComparison.Ordinal) + "Me.".Length;
        var firstItems = await shell.GetCompletionsAsync(sharedPath, caret, document.Text);
        Assert.Contains(firstItems, item => item.DisplayText == "FirstOnly");

        await shell.OpenExplorerCodeAsync(LinkedNode(secondProject));
        Assert.Equal("Second", shell.LinkedEditorProjectName);
        Assert.Same(document, shell.ActiveDocument);
        Assert.True(document.IsModified);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        var secondItems = await shell.GetCompletionsAsync(sharedPath, caret, document.Text);
        Assert.Contains(secondItems, item => item.DisplayText == "SecondOnly");
        Assert.DoesNotContain(secondItems, item => item.DisplayText == "FirstOnly");

        await shell.ReloadLanguageServiceAsync();
        Assert.Equal("Second", shell.LinkedEditorProjectName);
        var reloadedItems = await shell.GetCompletionsAsync(sharedPath, caret, document.Text);
        Assert.Contains(reloadedItems, item => item.DisplayText == "SecondOnly");
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task CodeUsesTheSelectedMultitargetVariant(bool reopen, bool linked)
    {
        var solutionPath = WriteSolution();
        var projectPath = Path.Combine(_root, "First", "First.vbproj");
        var project = await File.ReadAllTextAsync(projectPath);
        var modernMajor = Environment.Version.Major;
        var legacyMajor = modernMajor - 1;
        await File.WriteAllTextAsync(projectPath, project.Replace(
            "<TargetFramework>net10.0</TargetFramework>",
            $"<TargetFrameworks>net{legacyMajor}.0;net{modernMajor}.0</TargetFrameworks>",
            StringComparison.Ordinal));
        await File.WriteAllTextAsync(Path.Combine(_root, "First", "ProjectMembers.vb"), $$"""
            Partial Public Class SharedTarget
            #If NET{{modernMajor}}_0 Then
                Public Property ModernMember As String
            #Else
                Public Property LegacyMember As String
            #End If
            End Class
            """);
        var sourcePath = linked ? Path.Combine(_root, "Shared.vb") : Path.Combine(_root, "First", "Consumer.vb");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenSolutionAsync(solutionPath);
        await shell.OpenExplorerCodeAsync(new SolutionTreeNode(Path.GetFileName(sourcePath), sourcePath, NodeKind.SourceFile)
        {
            IsLinked = linked,
            OwningProjectPath = linked ? projectPath : null
        });
        var document = Assert.Single(shell.OpenDocuments);
        var variants = shell.LinkedEditorVariants(document);
        Assert.Equal(2, variants.Count);
        var legacy = Assert.Single(variants, name => name.Contains($"net{legacyMajor}.0", StringComparison.Ordinal));
        var modern = Assert.Single(variants, name => name.Contains($"net{modernMajor}.0", StringComparison.Ordinal));
        var text = linked
            ? "Partial Public Class SharedTarget\nSub Inspect()\nDim value = Me.\nEnd Sub\nEnd Class"
            : ConsumerSource;
        var receiver = linked ? "Me." : "target.";
        var caret = text.IndexOf(receiver, StringComparison.Ordinal) + receiver.Length;
        await shell.SelectLinkedEditorVariantAsync(document, legacy);
        var legacyItems = await shell.GetCompletionsAsync(sourcePath, caret, text);
        Assert.Contains(legacyItems, item => item.DisplayText == "LegacyMember");
        Assert.DoesNotContain(legacyItems, item => item.DisplayText == "ModernMember");

        var contextButton = host.Window.FindControl<Button>("LinkedEditorProjectButton");
        Assert.NotNull(contextButton);
        Assert.True(contextButton.IsVisible);
        Assert.True(contextButton.IsEnabled);
        var picker = OpenFrameworkPicker();
        var choices = Assert.Single(picker.GetVisualDescendants().OfType<ListBox>());
        Assert.Equal(variants, choices.Items.Cast<string>());
        choices.SelectedItem = modern;
        var ok = Assert.Single(picker.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
        ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await host.SettleAsync();
        Assert.Equal(modern, shell.LinkedEditorProjectName);
        Assert.Contains(modern, Assert.IsType<TextBlock>(contextButton.Content).Text);

        picker = OpenFrameworkPicker();
        try
        {
            choices = Assert.Single(picker.GetVisualDescendants().OfType<ListBox>());
            Assert.Equal(modern, choices.SelectedItem);
        }
        finally
        {
            picker.Close();
        }
        Assert.Same(document, shell.ActiveDocument);
        shell.RememberSession();

        using var freshShell = new MainWindowViewModel();
        if (reopen)
            await freshShell.OpenSolutionAsync(solutionPath);

        var editor = reopen ? freshShell : shell;
        Assert.Equal(modern, editor.LinkedEditorProjectName);
        var items = await editor.GetCompletionsAsync(sourcePath, caret, text);
        Assert.Contains(items, item => item.DisplayText == "ModernMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "LegacyMember");

        Window OpenFrameworkPicker()
        {
            contextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Assert.Single(host.Window.OwnedWindows);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningSolutionRestoresLinkedCodeContextIfItStillOwnsTheFile(bool removeLink)
    {
        var solutionPath = WriteSolution();
        var sharedPath = Path.Combine(_root, "Shared.vb");
        var secondProject = Path.Combine(_root, "Second", "Second.vbproj");
        using (var shell = new MainWindowViewModel())
        {
            await shell.OpenSolutionAsync(solutionPath);
            await shell.OpenExplorerCodeAsync(new SolutionTreeNode("Shared.vb", sharedPath, NodeKind.SourceFile)
            {
                IsLinked = true,
                OwningProjectPath = secondProject
            });
            shell.RememberSession();
        }

        if (removeLink)
        {
            var project = System.Xml.Linq.XDocument.Load(secondProject);
            project.Descendants("Compile").Single().Remove();
            project.Save(secondProject);
        }

        using var reopened = new MainWindowViewModel();
        await reopened.OpenSolutionAsync(solutionPath);
        Assert.Equal(sharedPath, Assert.Single(reopened.OpenDocuments).FilePath);
        Assert.Equal(removeLink ? "First" : "Second", reopened.LinkedEditorProjectName);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
    }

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
