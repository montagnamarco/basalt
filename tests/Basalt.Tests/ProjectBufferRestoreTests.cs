using Avalonia.Headless.XUnit;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>Configuration reloads must not restore buffers belonging to closed tabs.</summary>
[Collection(SettingsFileCollection.Name)]
public sealed class ProjectBufferRestoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-buffer-restore-").FullName;

    private const string ConsumerSource = """
        Public Class Consumer
            Public Sub Run(target As FeatureTarget)
                Dim value = target.
            End Sub
        End Class
        """;

    private const string SharedSource = """
        Public Class FeatureTarget
            Public Property SavedMember As String
        End Class
        """;

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingOrReopeningATabDuringReloadDoesNotRestoreItsDiscardedBuffer(bool reopen)
    {
        var project = WriteProject();
        var firstPath = Path.Combine(_root, "A.vb");
        var sharedPath = Path.Combine(_root, "Shared.vb");
        var consumerPath = Path.Combine(_root, "Consumer.vb");
        using var shell = new MainWindowViewModel { Configuration = "Debug" };
        await shell.OpenSolutionAsync(project);
        await shell.OpenFileAsync(firstPath);
        await shell.OpenFileAsync(sharedPath);
        var first = Assert.Single(shell.OpenDocuments, document => document.FilePath == firstPath);
        var shared = Assert.Single(shell.OpenDocuments, document => document.FilePath == sharedPath);
        shared.Text = SharedSource.Replace("SavedMember", "DiscardedMember", StringComparison.Ordinal);
        await shell.RefreshDiagnosticsAsync(shared);
        var before = await shell.GetCompletionsAsync(consumerPath, Caret(), ConsumerSource);
        Assert.Contains(before, item => item.DisplayText == "DiscardedMember");

        var restoreStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.BeforeRestoringEditorBufferForTests = async document =>
        {
            if (!ReferenceEquals(document, first)) return;
            restoreStarted.TrySetResult();
            await releaseRestore.Task;
        };

        var configurationChange = shell.ChangeConfigurationAsync("Release");
        try
        {
            await restoreStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            shell.CloseDocument(shared);
            await shell.ForgetDiscardedEditAsync(sharedPath).WaitAsync(TimeSpan.FromSeconds(30));

            if (reopen)
            {
                await shell.OpenFileAsync(sharedPath);
                var replacement = Assert.Single(shell.OpenDocuments, document => document.FilePath == sharedPath);
                Assert.NotSame(shared, replacement);
                replacement.Text = SharedSource.Replace("SavedMember", "ReplacementMember", StringComparison.Ordinal);
                await shell.RefreshDiagnosticsAsync(replacement).WaitAsync(TimeSpan.FromSeconds(30));
            }

            releaseRestore.TrySetResult();
            await configurationChange.WaitAsync(TimeSpan.FromSeconds(30));
            var completions = await shell.GetCompletionsAsync(consumerPath, Caret(), ConsumerSource)
                .WaitAsync(TimeSpan.FromSeconds(30));
            var expectedMember = reopen ? "ReplacementMember" : "SavedMember";

            Assert.Contains(completions, item => item.DisplayText == expectedMember);
            Assert.DoesNotContain(completions, item => item.DisplayText == "DiscardedMember");
            Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        }
        finally
        {
            releaseRestore.TrySetResult();
            shell.BeforeRestoringEditorBufferForTests = null;
            await configurationChange.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private string WriteProject()
    {
        var projectPath = Path.Combine(_root, "Probe.vbproj");
        File.WriteAllText(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "A.vb"), "Public Class First\nEnd Class\n");
        File.WriteAllText(Path.Combine(_root, "Shared.vb"), SharedSource);
        File.WriteAllText(Path.Combine(_root, "Consumer.vb"), ConsumerSource);
        return projectPath;
    }

    private static int Caret() => ConsumerSource.IndexOf("target.", StringComparison.Ordinal) + "target.".Length;

    public void Dispose() => ScratchFolder.Delete(_root);
}
