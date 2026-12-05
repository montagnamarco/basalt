using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Basalt.Designer;
using Basalt.Designer.Model;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

/// <summary>
/// Verifies that the preview uses the real Avalonia engine: it is the premise
/// the whole visual designer rests on.
/// </summary>
public class XamlPreviewRendererTests
{
    [Fact]
    public void ReadsRootRelativeIncludesFromNestedViews()
    {
        var projectDirectory = Directory.CreateTempSubdirectory("basalt-avalonia-root-include-").FullName;
        try
        {
            var resourcesDirectory = Directory.CreateDirectory(Path.Combine(projectDirectory, "Resources"));
            var dictionaryPath = Path.Combine(resourcesDirectory.FullName, "Preview Colors.axaml");
            const string dictionaryMarkup = "<ResourceDictionary xmlns=\"https://github.com/avaloniaui\" />";
            File.WriteAllText(dictionaryPath, dictionaryMarkup);
            const string viewMarkup = """
                <UserControl xmlns="https://github.com/avaloniaui">
                  <UserControl.Resources>
                    <ResourceDictionary>
                      <ResourceDictionary.MergedDictionaries>
                        <ResourceInclude Source="/Resources/Preview%20Colors.axaml" />
                      </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                  </UserControl.Resources>
                </UserControl>
                """;

            var includes = AvaloniaPreviewMarkup.ReadIncludes(projectDirectory,
                Path.Combine(projectDirectory, "Views", "Settings.axaml"), viewMarkup, "DesignerProbe");

            Assert.Equal(dictionaryMarkup, Assert.Single(includes).Value);
            Assert.Contains(dictionaryPath, includes.Keys);
        }
        finally
        {
            Directory.Delete(projectDirectory, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false, false, ".axaml")]
    [InlineData(true, false, false, ".axaml")]
    [InlineData(true, true, false, ".axaml")]
    [InlineData(false, true, false, ".axaml")]
    [InlineData(true, true, true, ".axaml")]
    [InlineData(false, true, true, ".axaml")]
    [InlineData(false, true, true, ".xaml")]
    [InlineData(true, false, false, ".xaml")]
    [InlineData(true, true, true, ".xaml")]
    [InlineData(false, false, false, ".axaml", true)]
    [InlineData(true, true, true, ".axaml", true)]
    public async Task RendersAViewWithAResourceDictionaryBeforeTheFirstBuild(
        bool applicationResource, bool linkedView, bool linkedDictionary, string extension, bool absoluteInclude = false)
    {
        var root = Directory.CreateTempSubdirectory("basalt-avalonia-unbuilt-include-").FullName;
        try
        {
            var projectDirectory = Directory.CreateDirectory(Path.Combine(root, "App")).FullName;
            var resourcesDirectory = Directory.CreateDirectory(linkedDictionary
                ? Path.Combine(root, "Shared")
                : Path.Combine(projectDirectory, "Resources"));
            var dictionaryName = "Theme" + extension;
            var viewName = "Settings" + extension;
            var applicationName = "App" + extension;
            var absoluteSource = $"avares://CustomPreview/Resources/{dictionaryName}";
            var viewSource = absoluteInclude ? absoluteSource : $"../Resources/{dictionaryName}";
            var applicationSource = absoluteInclude ? absoluteSource : $"Resources/{dictionaryName}";
            await File.WriteAllTextAsync(Path.Combine(resourcesDirectory.FullName, dictionaryName), """
                <ResourceDictionary xmlns="https://github.com/avaloniaui"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <SolidColorBrush x:Key="PreviewBrush" Color="#1267A0" />
                </ResourceDictionary>
                """);
            var viewMarkup = $$"""
                <UserControl xmlns="https://github.com/avaloniaui">
                  <UserControl.Resources>
                    <ResourceDictionary>
                      <ResourceDictionary.MergedDictionaries>
                        <ResourceInclude Source="{{viewSource}}" />
                      </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                  </UserControl.Resources>
                  <TextBlock Foreground="{StaticResource PreviewBrush}" />
                </UserControl>
                """;
            var viewsDirectory = linkedView
                ? Directory.CreateDirectory(Path.Combine(root, "Shared"))
                : Directory.CreateDirectory(Path.Combine(projectDirectory, "Views"));
            var viewPath = Path.Combine(viewsDirectory.FullName, viewName);
            var projectPath = Path.Combine(projectDirectory, "Preview.vbproj");
            await File.WriteAllTextAsync(viewPath, viewMarkup);
            if (applicationResource)
            {
                await File.WriteAllTextAsync(viewPath, """
                    <UserControl xmlns="https://github.com/avaloniaui">
                      <TextBlock Foreground="{StaticResource PreviewBrush}" />
                    </UserControl>
                    """);
                var applicationDirectory = linkedDictionary ? resourcesDirectory.FullName : projectDirectory;
                await File.WriteAllTextAsync(Path.Combine(applicationDirectory, applicationName), $$"""
                    <Application xmlns="https://github.com/avaloniaui">
                      <Application.Resources>
                        <ResourceDictionary>
                          <ResourceDictionary.MergedDictionaries>
                            <ResourceInclude Source="{{applicationSource}}" />
                          </ResourceDictionary.MergedDictionaries>
                        </ResourceDictionary>
                      </Application.Resources>
                    </Application>
                    """);
            }
            var linkedItem = linkedView
                ? $$"""<ItemGroup><AvaloniaResource Include="../Shared/{{viewName}}" Link="Views/{{viewName}}" /></ItemGroup>"""
                : "";
            var linkedResource = linkedDictionary
                ? $$"""<ItemGroup><AvaloniaResource Include="../Shared/{{dictionaryName}}" Link="Resources/{{dictionaryName}}" /></ItemGroup>"""
                : "";
            var linkedApplication = applicationResource && linkedDictionary
                ? $$"""<ItemGroup><AvaloniaResource Include="../Shared/{{applicationName}}" Link="{{applicationName}}" /></ItemGroup>"""
                : "";
            await File.WriteAllTextAsync(projectPath, $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>CustomPreview</AssemblyName>
                  </PropertyGroup>
                  {{linkedItem}}
                  {{linkedResource}}
                  {{linkedApplication}}
                </Project>
                """);

            using var host = new TestWindow();
            var model = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
            await model.OpenSolutionAsync(projectPath);
            if (linkedView)
            {
                Assert.True(model.Explorer.SelectPath(viewPath));
                var node = Assert.IsType<SolutionTreeNode>(model.Explorer.SelectedNode);
                Assert.True(node.IsLinked);
                await model.OpenExplorerDesignerAsync(node);
            }
            else
            {
                await model.OpenFileAsync(viewPath, inDesigner: true);
            }
            var designDocument = Assert.Single(model.OpenDocuments,
                document => document.OpenInDesigner && document.FilePath == viewPath);
            var session = Assert.IsType<DesignerSession>(model.DesignerSessionFor(designDocument));
            var preview = await session.RenderAsync(CancellationToken.None);

            Assert.True(preview.Succeeded, preview.Error);
            var text = Assert.IsType<TextBlock>(Assert.IsType<UserControl>(preview.Root).Content);
            var brush = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(text.Foreground);
            Assert.Equal(Avalonia.Media.Color.Parse("#1267A0"), brush.Color);

            if (linkedView)
            {
                var savedSession = System.Text.Json.JsonSerializer.Serialize(model.CaptureSession());
                var restoredSession = Assert.IsType<Basalt.Core.Settings.SolutionSession>(
                    System.Text.Json.JsonSerializer.Deserialize<Basalt.Core.Settings.SolutionSession>(savedSession));
                var linkedPath = Path.Combine(projectDirectory, "Views", viewName);
                var savedTab = Assert.Single(restoredSession.OpenTabs);
                Assert.Equal(linkedPath, savedTab.LinkedXamlPath);
                if (applicationResource)
                    savedTab.LinkedXamlPath = null;
                else if (linkedDictionary)
                    savedTab.LinkedXamlPath = Path.Combine(projectDirectory, "OldViews", viewName);

                model.CloseAllDocuments();
                await model.RestoreSessionAsync(restoredSession);

                var reopened = Assert.Single(model.OpenDocuments, document => document.OpenInDesigner);
                Assert.Equal(viewPath, reopened.FilePath);
                Assert.Equal(linkedPath, reopened.LinkedProjectFilePath);
                session = Assert.IsType<DesignerSession>(model.DesignerSessionFor(reopened));
                var restoredPreview = await session.RenderAsync(CancellationToken.None);
                Assert.True(restoredPreview.Succeeded, restoredPreview.Error);
                var restoredText = Assert.IsType<TextBlock>(Assert.IsType<UserControl>(restoredPreview.Root).Content);
                var restoredBrush = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(restoredText.Foreground);
                Assert.Equal(Avalonia.Media.Color.Parse("#1267A0"), restoredBrush.Color);
            }

            if (applicationResource || linkedDictionary)
            {
                if (!absoluteInclude)
                    session.SetPreviewContext(typeof(XamlPreviewRendererTests).Assembly, projectDirectory);
                var dictionaryPath = linkedDictionary
                    ? Path.Combine(resourcesDirectory.FullName, "..", resourcesDirectory.Name, dictionaryName)
                    : Path.Combine(resourcesDirectory.FullName, dictionaryName);
                await model.OpenFileAsync(dictionaryPath);
                var dictionary = Assert.IsType<EditorDocumentViewModel>(model.ActiveDocument);
                dictionary.Text = dictionary.Text.Replace("#1267A0", "#982C55", StringComparison.Ordinal);
                var refreshRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.PreviewContextChanged += (_, _) => refreshRequested.TrySetResult();
                await dictionary.SaveAsync();
                var refreshed = await session.RenderAsync(CancellationToken.None);

                Assert.True(refreshed.Succeeded, refreshed.Error);
                var refreshedText = Assert.IsType<TextBlock>(Assert.IsType<UserControl>(refreshed.Root).Content);
                var refreshedBrush = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(refreshedText.Foreground);
                Assert.Equal(Avalonia.Media.Color.Parse("#982C55"), refreshedBrush.Color);
                await refreshRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void IstanziaIControlliDichiaratiNelXaml()
    {
        const string xaml = """
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <StackPanel>
                <TextBlock Text="Ciao" />
                <Button Content="Premi" />
              </StackPanel>
            </UserControl>
            """;

        var result = new XamlPreviewRenderer().Render(xaml);

        Assert.True(result.Succeeded, result.Error);
        var panel = Assert.IsType<StackPanel>(Assert.IsType<UserControl>(result.Root).Content);
        Assert.Equal("Ciao", Assert.IsType<TextBlock>(panel.Children[0]).Text);
        Assert.Equal("Premi", Assert.IsType<Button>(panel.Children[1]).Content);
    }

    [AvaloniaFact]
    public void EstraeIlContenutoDiUnaFinestraPreservandoneLeDimensioni()
    {
        // A Window cannot be hosted inside the preview panel.
        const string xaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    Width="480" Height="320">
              <Grid><TextBlock Text="contenuto" /></Grid>
            </Window>
            """;

        var result = new XamlPreviewRenderer().Render(xaml);

        Assert.True(result.Succeeded, result.Error);
        var presentation = Assert.IsAssignableFrom<Decorator>(result.CreatePresentation());
        Assert.Same(Assert.IsType<Grid>(result.Root), presentation.Child);
        Assert.Equal(480, presentation.Width);
        Assert.Equal(320, presentation.Height);
    }

    [AvaloniaFact]
    public void SegnalaUnErroreLeggibileSenzaSollevareEccezioniQuandoIlXamlNonEValido()
    {
        // While typing, the document is almost always incomplete.
        var result = new XamlPreviewRenderer().Render("<UserControl xmlns=\"https://github.com/avaloniaui\"><Butt");

        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [AvaloniaFact]
    public void SegnalaUnErroreQuandoUnControlloNonEsiste()
    {
        const string xaml = """
            <UserControl xmlns="https://github.com/avaloniaui"><ControlloInesistente /></UserControl>
            """;

        var result = new XamlPreviewRenderer().Render(xaml);

        Assert.False(result.Succeeded);
        Assert.Contains("ControlloInesistente", result.Error);
    }

    [AvaloniaFact]
    public void RenderizzaUnDocumentoModificatoDalDesigner()
    {
        // Full path: parse, change through an edit, render.
        var document = XamlDocument.Parse("""
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Button Content="Originale" />
            </UserControl>
            """);

        var button = XamlDocument.ControlChildren(document.Root).Single();
        new EditHistory().Execute(new SetAttributeEdit(button, "Content", "Modificato"));

        var result = new XamlPreviewRenderer().Render(document);

        Assert.True(result.Succeeded, result.Error);
        var rendered = Assert.IsType<Button>(Assert.IsType<UserControl>(result.Root).Content);
        Assert.Equal("Modificato", rendered.Content);
    }
}
