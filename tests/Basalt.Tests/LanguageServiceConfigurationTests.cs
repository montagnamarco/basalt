using Avalonia;
using Avalonia.Controls;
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

    [AvaloniaTheory]
    [InlineData("net10.0", false)]
    [InlineData("net10.0;net11.0", false)]
    [InlineData("net10.0;net11.0", true)]
    [InlineData("net11.0", false)]
    [InlineData("net8.0", false)]
    [InlineData("net8.0;net11.0", false)]
    [InlineData("net9.0;net8.0", false)]
    [InlineData("net8.0;net9.0", false)]
    [InlineData("net8.0;net9.0", false, "net8.0")]
    [InlineData("net8.0;net9.0", false, "net8.0", true)]
    [InlineData("net9.0", false, "net8.0", true)]
    public async Task EditorCompletionFollowsTheProjectsMappedConfiguration(
        string releaseFrameworks, bool customOutput, string debugFramework = "net10.0", bool pinnedReference = false)
    {
        var library = WriteProject();
        var libraryText = await File.ReadAllTextAsync(library);
        libraryText = libraryText.Replace("""<Compile Include="Consumer.vb" />""", "", StringComparison.Ordinal);
        if (releaseFrameworks != "net10.0")
        {
            libraryText = libraryText.Replace("<TargetFramework>net10.0</TargetFramework>", $$"""
                <TargetFrameworks Condition="'$(Configuration)' != 'Release'">{{debugFramework}}</TargetFrameworks>
                <TargetFrameworks Condition="'$(Configuration)' == 'Release'">{{releaseFrameworks}}</TargetFrameworks>
                """, StringComparison.Ordinal);
            if (releaseFrameworks.Contains(';'))
            {
                var compatibleFramework = releaseFrameworks.Contains("net9.0", StringComparison.Ordinal)
                    ? "net9.0"
                    : releaseFrameworks.Split(';')[0];
                libraryText = libraryText.Replace("""
                Include="Release.vb" Condition="'$(Configuration)' == 'Release'"
                """, $$"""
                Include="Release.vb" Condition="'$(Configuration)' == 'Release' And '$(TargetFramework)' == '{{compatibleFramework}}'"
                """, StringComparison.Ordinal);
            }
        }
        if (customOutput)
            libraryText = libraryText.Replace("</PropertyGroup>", """
                <OutputPath Condition="'$(Configuration)' != 'Release'">bin/probe-output/</OutputPath>
                <AppendTargetFrameworkToOutputPath Condition="'$(Configuration)' != 'Release'">false</AppendTargetFrameworkToOutputPath>
                </PropertyGroup>
                """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(library, libraryText);
        var appDirectory = Directory.CreateDirectory(Path.Combine(_root, "App")).FullName;
        var sourcePath = Path.Combine(appDirectory, "Consumer.vb");
        await File.WriteAllTextAsync(sourcePath, ConsumerSource);
        var targetOverride = pinnedReference ? """ SetTargetFramework="TargetFramework=net8.0" """ : "";
        await File.WriteAllTextAsync(Path.Combine(appDirectory, "App.vbproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Probe.vbproj"{{targetOverride}} /></ItemGroup>
            </Project>
            """);
        var solution = Path.Combine(_root, "Mapped.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Project Path="Probe.vbproj">
                <BuildType Solution="Debug|Any CPU" Project="Release" />
              </Project>
              <Project Path="App/App.vbproj" />
            </Solution>
            """);
        using var shell = new MainWindowViewModel();
        await shell.OpenSolutionAsync(solution);

        var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);
        Assert.Equal("Debug", shell.Configuration);
        if (releaseFrameworks == "net11.0" || pinnedReference)
            Assert.DoesNotContain(items, item => item.DisplayText == "ReleaseMember");
        else
            Assert.Contains(items, item => item.DisplayText == "ReleaseMember");
        if (pinnedReference && releaseFrameworks.Contains("net8.0", StringComparison.Ordinal))
            Assert.Contains(items, item => item.DisplayText == "SavedMember");
        Assert.DoesNotContain(items, item => item.DisplayText == "DebugMember");
    }

    [AvaloniaFact]
    public async Task EditorCompletionFollowsTheSelectedSolutionPlatform()
    {
        var project = WriteProject();
        var projectText = await File.ReadAllTextAsync(project);
        await File.WriteAllTextAsync(project, projectText.Replace(
            "'$(Configuration)' == 'Release'", "'$(Platform)' == 'x64'", StringComparison.Ordinal));
        var solution = Path.Combine(_root, "Platforms.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Configurations><Platform Name="Any CPU" /><Platform Name="x64" /></Configurations>
              <Project Path="Probe.vbproj"><Platform Solution="*|x64" Project="x64" /></Project>
            </Solution>
            """);
        using var shell = new MainWindowViewModel();
        await shell.OpenSolutionAsync(solution);
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        var initial = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);
        Assert.DoesNotContain(initial, item => item.DisplayText == "ReleaseMember");

        await shell.SelectBuildPlatformAsync("x64");
        var switched = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);
        Assert.Contains(switched, item => item.DisplayText == "ReleaseMember");

        await shell.SelectBuildPlatformAsync("Any CPU");
        var restored = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);
        Assert.DoesNotContain(restored, item => item.DisplayText == "ReleaseMember");
    }

    [AvaloniaFact]
    public async Task SwitchingSlnxFilesSelectsAConfigurationDeclaredByTheCurrentSolution()
    {
        WriteProject();
        var custom = Path.Combine(_root, "Custom.slnx");
        var standard = Path.Combine(_root, "Standard.slnx");
        await File.WriteAllTextAsync(custom, """
            <Solution>
              <Configurations>
                <BuildType Name="Verification" />
                <BuildType Name="Release" />
              </Configurations>
              <Project Path="Probe.vbproj" />
            </Solution>
            """);
        await File.WriteAllTextAsync(standard, """<Solution><Project Path="Probe.vbproj" /></Solution>""");
        using var shell = new MainWindowViewModel();

        await shell.OpenSolutionAsync(custom);
        Assert.Equal("Verification", shell.Configuration);
        Assert.Equal(new[] { "Verification", "Release" }, shell.BuildConfigurations);

        await shell.OpenSolutionAsync(standard);
        Assert.Equal("Debug", shell.Configuration);
        Assert.Equal(new[] { "Debug", "Release" }, shell.BuildConfigurations);
        var sourcePath = Path.Combine(_root, "Consumer.vb");
        var items = await shell.GetCompletionsAsync(sourcePath, Caret(), ConsumerSource);
        Assert.Contains(items, item => item.DisplayText == "DebugMember");

        await shell.OpenSolutionAsync(custom);
        await shell.ChangeConfigurationAsync("Release");
        await shell.OpenSolutionAsync(standard);
        Assert.Equal("Debug", shell.Configuration);

        await shell.OpenSolutionAsync(custom);
        Assert.Equal("Release", shell.Configuration);
        shell.RememberSession();

        using var restartedShell = new MainWindowViewModel();
        await restartedShell.OpenSolutionAsync(custom);
        Assert.Equal("Release", restartedShell.Configuration);

        var source = await File.ReadAllTextAsync(custom);
        await File.WriteAllTextAsync(custom, source.Replace("""<BuildType Name="Release" />""", "", StringComparison.Ordinal));
        await restartedShell.OpenSolutionAsync(custom);
        Assert.Equal("Verification", restartedShell.Configuration);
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
    public async Task ReopeningTheSameSolutionRefreshesTheConfigurationChooser()
    {
        var previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");
        var previousTheme = Application.Current?.RequestedThemeVariant;
        try
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(_root, "settings.json"));
            WriteProject();
            var solution = Path.Combine(_root, "Probe.slnx");
            await File.WriteAllTextAsync(solution, """<Solution><Project Path="Probe.vbproj" /></Solution>""");

            using var host = new TestWindow();
            var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await shell.OpenSolutionAsync(solution);
            Assert.Equal(new[] { "Debug", "Release" }, ConfigurationChooser().ItemsSource!.Cast<string>());

            await File.WriteAllTextAsync(solution, """
                <Solution>
                  <Configurations><BuildType Name="Verification" /><BuildType Name="Release" /></Configurations>
                  <Project Path="Probe.vbproj" />
                </Solution>
                """);
            await shell.OpenSolutionAsync(solution);

            var chooser = ConfigurationChooser();
            Assert.Equal(new[] { "Verification", "Release" }, chooser.ItemsSource!.Cast<string>());
            Assert.Equal("Verification", chooser.SelectedItem);

            ComboBox ConfigurationChooser() => Assert.Single(
                Assert.Single(host.Window.GetVisualDescendants().OfType<IdeToolbar>()).GetVisualDescendants().OfType<ComboBox>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASALT_SETTINGS", previousSettings);
            if (Application.Current is { } app)
                app.RequestedThemeVariant = previousTheme;
        }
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
        await RestoreReferencesAsync(projectPath);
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
        await RestoreReferencesAsync(projectPath);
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

    private static async Task RestoreReferencesAsync(string projectPath)
    {
        var restore = await new Basalt.Workspace.MsBuildBuildService().RestoreAsync(projectPath);
        Assert.True(restore.Succeeded, string.Join(Environment.NewLine, restore.Diagnostics));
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
