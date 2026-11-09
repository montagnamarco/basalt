using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Basalt.Core.Settings;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>Editor context follows the configuration selected for building the project.</summary>
[Collection(SettingsFileCollection.Name)]
public sealed class LanguageServiceConfigurationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-configuration-").FullName;

    private const string ConsumerSource = """
        Public Class Consumer
            Public Sub Run(target As FeatureTarget)
                Dim value = target.
            End Sub
        End Class
        """;

    private const string SharedSource = """
        Partial Public Class FeatureTarget
            Public Property SavedMember As String
        End Class
        """;

    [AvaloniaTheory]
    [InlineData("Debug", "DebugMember", "ReleaseMember")]
    [InlineData("Release", "ReleaseMember", "DebugMember")]
    public async Task OpeningAProjectUsesTheSelectedBuildConfiguration(
        string configuration, string expectedMember, string excludedMember)
    {
        var projectPath = WriteProject();
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        using var shell = new MainWindowViewModel { Configuration = configuration };

        await shell.OpenSolutionAsync(projectPath);
        var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);

        Assert.Contains(items, item => item.DisplayText == expectedMember);
        Assert.DoesNotContain(items, item => item.DisplayText == excludedMember);
        Assert.Contains(items, item => item.DisplayText == "SavedMember");
    }

    [AvaloniaFact]
    public async Task ChangingConfigurationReloadsTheProjectAndPreservesUnsavedBuffers()
    {
        var projectPath = WriteProject();
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        var sharedPath = Path.Combine(_root, "Shared.vb");
        using var shell = new MainWindowViewModel { Configuration = "Debug" };
        await shell.OpenSolutionAsync(projectPath);
        await shell.OpenFileAsync(sharedPath);
        var sharedDocument = Assert.Single(shell.OpenDocuments, document => document.FilePath == sharedPath);
        var unsavedSource = SharedSource.Replace("SavedMember", "UnsavedMember", StringComparison.Ordinal);
        sharedDocument.Text = unsavedSource;
        Assert.True(sharedDocument.IsModified);

        await shell.ChangeConfigurationAsync("Release");
        var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);

        Assert.Equal(unsavedSource, sharedDocument.Text);
        Assert.True(sharedDocument.IsModified);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        Assert.Contains(items, item => item.DisplayText == "UnsavedMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "SavedMember");
        Assert.Contains(items, item => item.DisplayText == "ReleaseMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "DebugMember");
    }

    [AvaloniaFact]
    public async Task RapidConfigurationChangesKeepTheLatestSelectionAndUnsavedBuffers()
    {
        var projectPath = WriteProject();
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        var sharedPath = Path.Combine(_root, "Shared.vb");
        using var shell = new MainWindowViewModel { Configuration = "Debug" };
        await shell.OpenSolutionAsync(projectPath);
        await shell.OpenFileAsync(sharedPath);
        var sharedDocument = Assert.Single(shell.OpenDocuments, document => document.FilePath == sharedPath);
        var unsavedSource = SharedSource.Replace("SavedMember", "UnsavedMember", StringComparison.Ordinal);
        sharedDocument.Text = unsavedSource;

        var releaseChange = shell.ChangeConfigurationAsync("Release");
        var debugChange = shell.ChangeConfigurationAsync("Debug");
        await Task.WhenAll(releaseChange, debugChange);
        var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);

        Assert.Equal("Debug", shell.Configuration);
        Assert.Equal(unsavedSource, sharedDocument.Text);
        Assert.True(sharedDocument.IsModified);
        Assert.Equal(SharedSource, await File.ReadAllTextAsync(sharedPath));
        Assert.Contains(items, item => item.DisplayText == "UnsavedMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "SavedMember");
        Assert.Contains(items, item => item.DisplayText == "DebugMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "ReleaseMember");
    }

    [AvaloniaFact]
    public async Task HiddenToolbarChoosersStillRestoreTheSavedReleaseConfiguration()
    {
        var previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");
        var previousTheme = Application.Current?.RequestedThemeVariant;
        var settingsPath = Path.Combine(_root, "settings.json");
        try
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", settingsPath);
            var store = new SettingsStore(settingsPath);
            var settings = store.Load();
            settings.Build.Configuration = "Release";
            settings.Toolbar.ShowChoosers = false;
            Assert.True(store.Save(settings));
            var projectPath = WriteProject();
            var sourcePath = Path.Combine(_root, "Consumer.vb");

            using var host = new TestWindow();
            var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            var toolbar = Assert.Single(host.Window.GetVisualDescendants().OfType<IdeToolbar>());
            Assert.Equal(0, toolbar.ChooserCount);
            Assert.Equal("Release", shell.Configuration);

            await shell.OpenSolutionAsync(projectPath);
            var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);

            Assert.Contains(items, item => item.DisplayText == "ReleaseMember");
            Assert.DoesNotContain(items, item => item.DisplayText == "DebugMember");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", previousSettings);
            if (Application.Current is { } app)
                app.RequestedThemeVariant = previousTheme;
        }
    }

    [AvaloniaFact]
    public async Task ChangingConfigurationRefreshesOpenDocumentDiagnostics()
    {
        var projectPath = WriteProject();
        var sourcePath = WriteReleaseConsumer();
        using var shell = new MainWindowViewModel { Configuration = "Debug" };
        await shell.OpenSolutionAsync(projectPath);
        var document = new EditorDocumentViewModel(sourcePath, await File.ReadAllTextAsync(sourcePath));
        shell.OpenDocuments.Add(document);
        await shell.RefreshDiagnosticsAsync(document);
        Assert.Contains(shell.Diagnostics, diagnostic => diagnostic.Id == "BC30456");

        await shell.ChangeConfigurationAsync("Release");

        Assert.DoesNotContain(shell.Diagnostics, diagnostic => diagnostic.Id == "BC30456");
    }

    [AvaloniaFact]
    public async Task AnOldConfigurationDiagnosticsPassCannotOverwriteTheNewOne()
    {
        var projectPath = WriteProject();
        var sourcePath = WriteReleaseConsumer();
        using var shell = new MainWindowViewModel { Configuration = "Debug" };
        await shell.OpenSolutionAsync(projectPath);
        var document = new EditorDocumentViewModel(sourcePath, await File.ReadAllTextAsync(sourcePath));
        shell.OpenDocuments.Add(document);
        await shell.RefreshDiagnosticsAsync(document);
        Assert.Contains(shell.Diagnostics, diagnostic => diagnostic.Id == "BC30456");

        var firstComputed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var computedCount = 0;
        shell.DiagnosticsComputedForTests = async _ =>
        {
            if (Interlocked.Increment(ref computedCount) != 1)
                return;

            firstComputed.TrySetResult();
            await releaseFirst.Task;
        };

        var staleCheck = shell.RefreshDiagnosticsAsync(document);
        try
        {
            await firstComputed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await shell.ChangeConfigurationAsync("Release");
            await shell.RefreshDiagnosticsAsync(document);
            Assert.DoesNotContain(shell.Diagnostics, diagnostic => diagnostic.Id == "BC30456");

            releaseFirst.TrySetResult();
            await staleCheck.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.DoesNotContain(shell.Diagnostics, diagnostic => diagnostic.Id == "BC30456");
        }
        finally
        {
            releaseFirst.TrySetResult();
            shell.DiagnosticsComputedForTests = null;
            await staleCheck.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private string WriteReleaseConsumer()
    {
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        File.WriteAllText(sourcePath, """
            Public Class Consumer
                Public Sub Run(target As FeatureTarget)
                    Dim value = target.ReleaseMember
                End Sub
            End Class
            """);
        return sourcePath;
    }

    private string WriteProject()
    {
        var projectPath = Path.Combine(_root, "Probe.vbproj");
        File.WriteAllText(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RootNamespace></RootNamespace>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Consumer.vb" />
                <Compile Include="Shared.vb" />
                <Compile Include="Debug.vb" Condition="'$(Configuration)' == 'Debug'" />
                <Compile Include="Release.vb" Condition="'$(Configuration)' == 'Release'" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "Consumer.vb"), ConsumerSource);
        File.WriteAllText(Path.Combine(_root, "Shared.vb"), SharedSource);
        File.WriteAllText(Path.Combine(_root, "Debug.vb"), """
            Partial Public Class FeatureTarget
                Public Property DebugMember As String
            End Class
            """);
        File.WriteAllText(Path.Combine(_root, "Release.vb"), """
            Partial Public Class FeatureTarget
                Public Property ReleaseMember As String
            End Class
            """);
        return projectPath;
    }

    private static int Caret() => ConsumerSource.IndexOf("target.", StringComparison.Ordinal) + "target.".Length;

    public void Dispose() => ScratchFolder.Delete(_root);
}
