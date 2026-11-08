using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class SemanticProjectContextTests
{
    [AvaloniaFact]
    public async Task RenamedFileUsesItsOwnProjectAfterTheWorkspaceReloads()
    {
        var folder = Directory.CreateTempSubdirectory("basalt-semantic-context-").FullName;
        try
        {
            WriteProject(folder, "First", "Public SharedValue As Integer = 1");
            WriteProject(folder, "Second", "Public Function SharedValue() As Integer\nReturn 2\nEnd Function");
            var solution = Path.Combine(folder, "Workspace.slnx");
            await File.WriteAllTextAsync(solution,
                "<Solution><Project Path=\"First/First.vbproj\" /><Project Path=\"Second/Second.vbproj\" /></Solution>");
            using var shell = new MainWindowViewModel();
            await shell.OpenSolutionAsync(solution);
            const string probe = "Module Probe\nSub Main()\nDim total = SharedValue\nEnd Sub\nEnd Module\n";
            var fallback = await Task.Run(() => shell.GetEditorNameClassificationsAsync(
                Path.Combine(folder, "Untracked.vb"), probe, CancellationToken.None));
            var fallbackKind = Assert.Single(fallback.Where(name => name.Start == probe.IndexOf("SharedValue", StringComparison.Ordinal))).Kind;
            Assert.Contains(fallbackKind, new[] { "field name", "method name" });

            // Choose the other project so a scratch document cannot accidentally give the correct answer.
            var projectName = fallbackKind == "field name" ? "Second" : "First";
            var expectedKind = fallbackKind == "field name" ? "method name" : "field name";
            var oldPath = Path.Combine(folder, projectName, "Consumer.vb");
            var newPath = Path.Combine(folder, projectName, "Renamed.vb");
            await shell.OpenFileAsync(oldPath);
            var document = Assert.Single(shell.OpenDocuments);
            var editor = new CodeEditor(document, shell);
            var window = new Window { Content = editor, Width = 700, Height = 300 };
            window.Show();
            try
            {
                await editor.SemanticRefreshForTests;
                AssertKind(editor, document.Text, expectedKind);
                File.Move(oldPath, newPath);
                document.Retarget(newPath);
                await editor.SemanticRefreshForTests;
                await shell.ReloadLanguageServiceAsync();
                Dispatcher.UIThread.RunJobs();
                await editor.SemanticRefreshForTests;
                AssertKind(editor, document.Text, expectedKind);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            ScratchFolder.Delete(folder);
        }
    }

    private static void AssertKind(CodeEditor editor, string source, string expectedKind)
    {
        var offset = source.IndexOf("SharedValue", StringComparison.Ordinal);
        Assert.Equal(expectedKind, Assert.Single(editor.SemanticNamesForTests.Where(name => name.Start == offset)).Kind);
    }

    private static void WriteProject(string folder, string name, string member)
    {
        var projectFolder = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
        File.WriteAllText(Path.Combine(projectFolder, name + ".vbproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><RootNamespace></RootNamespace></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(projectFolder, "Members.vb"), "Public Module ContextMembers\n" + member + "\nEnd Module\n");
        File.WriteAllText(Path.Combine(projectFolder, "Consumer.vb"),
            "Module " + name + "Consumer\nSub Main()\nDim total = SharedValue\nEnd Sub\nEnd Module\n");
    }
}
