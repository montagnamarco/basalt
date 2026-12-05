using Avalonia.Headless.XUnit;
using Basalt.Designer;

namespace Basalt.Tests;

/// <summary>
/// The XAML a real window actually contains.
/// </summary>
/// <remarks>
/// The sample used to check the designer was written to be easy: a Canvas and
/// two controls, no x:Class, no styles, no design-time attributes. A file
/// someone actually has carries all of those, and the preview showed white.
/// </remarks>
public sealed class XamlPreviewCasesTests
{
    private static string Failure(string xaml)
    {
        var result = new XamlPreviewRenderer().Render(xaml);

        return result.Succeeded ? "" : result.Error ?? "unknown";
    }

    [AvaloniaFact]
    public void AWindowWithCodeBehindRenders()
    {
        // x:Class names a type the loader wants to find, and at design time
        // it is almost never built yet.
        Assert.Equal("", Failure("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="MyApp.MainWindow" Title="Hello">
              <StackPanel><Button Content="Go" /></StackPanel>
            </Window>
            """));
    }

    [AvaloniaFact]
    public void ThePreviewPreservesTheWindowThemeForDynamicResources()
    {
        var projectDirectory = Path.Combine(Path.GetTempPath(), "preview theme project");
        var document = Basalt.Designer.Model.XamlDocument.Parse("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    RequestedThemeVariant="Dark">
              <Window.Resources>
                <ResourceDictionary>
                  <ResourceDictionary.ThemeDictionaries>
                    <ResourceDictionary x:Key="Light">
                      <SolidColorBrush x:Key="PanelBrush" Color="#FFFFFF" />
                    </ResourceDictionary>
                    <ResourceDictionary x:Key="Dark">
                      <SolidColorBrush x:Key="PanelBrush" Color="#102030" />
                    </ResourceDictionary>
                  </ResourceDictionary.ThemeDictionaries>
                </ResourceDictionary>
              </Window.Resources>
              <Border Name="PreviewPanel" Background="{DynamicResource PanelBrush}" />
            </Window>
            """, Path.Combine(projectDirectory, "MainWindow.axaml"));
        var session = new DesignerSession(document, Basalt.Core.Model.SourceLanguage.VisualBasic);
        session.SetPreviewContext(typeof(XamlPreviewCasesTests).Assembly, projectDirectory, """
            <Application xmlns="https://github.com/avaloniaui" RequestedThemeVariant="Light" />
            """);
        var result = session.Render();

        Assert.True(result.Succeeded, result.Error);
        var host = new Avalonia.Controls.Window
        {
            Content = result.CreatePresentation(),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light
        };
        host.Show();

        try
        {
            var panel = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(host)
                .OfType<Avalonia.Controls.Border>()
                .Where(control => control.Name == "PreviewPanel"));
            var brush = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(panel.Background);
            Assert.Equal(Avalonia.Media.Color.Parse("#102030"), brush.Color);
        }
        finally
        {
            host.Close();
        }
    }

    [AvaloniaFact]
    public void ThePreviewLoadsAnImageRelativeToTheCompiledView()
    {
        var projectDirectory = Path.Combine(Path.GetTempPath(), "preview project");
        var document = Basalt.Designer.Model.XamlDocument.Parse("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <Image Source="../Assets/basalt.png" />
            </UserControl>
            """, Path.Combine(projectDirectory, "Views", "Sample View.axaml"));
        var renderer = new XamlPreviewRenderer
        {
            LocalAssembly = typeof(Basalt.Shell.Controls.DesignSurface).Assembly
        };

        var result = renderer.Render(document, projectDirectory);

        Assert.True(result.Succeeded, result.Error);
        var userControl = Assert.IsType<Avalonia.Controls.UserControl>(result.Root);
        var image = Assert.IsType<Avalonia.Controls.Image>(userControl.Content);
        var bitmap = Assert.IsType<Avalonia.Media.Imaging.Bitmap>(image.Source);
        Assert.True(bitmap.PixelSize.Width > 0);
    }

    [AvaloniaFact]
    public void AnEmptyWindowRenders()
    {
        Assert.Equal("", Failure("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" />
            """));
    }

    [AvaloniaFact]
    public void ThePreviewUsesDesignTimeDimensionsInsteadOfRuntimeDimensions()
    {
        // Every window the Avalonia templates generate carries these.
        var result = new XamlPreviewRenderer().Render("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
                    xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                    mc:Ignorable="d" Width="640" Height="360" d:DesignWidth="800" d:DesignHeight="450">
              <TextBlock Text="hello" />
            </Window>
            """);

        Assert.True(result.Succeeded, result.Error);
        var presentation = Assert.IsAssignableFrom<Avalonia.Controls.Control>(result.CreatePresentation());
        Assert.Equal(800, presentation.Width);
        Assert.Equal(450, presentation.Height);
        Assert.IsType<Avalonia.Controls.TextBlock>(result.Root);
    }

    [AvaloniaFact]
    public void TheWindowSizeDoesNotResizeItsCentredContent()
    {
        var result = new XamlPreviewRenderer().Render("""
            <Window xmlns="https://github.com/avaloniaui" Width="640" Height="360">
              <Border Width="120" Height="80"
                      HorizontalAlignment="Center" VerticalAlignment="Center" />
            </Window>
            """);

        Assert.True(result.Succeeded, result.Error);
        var content = Assert.IsType<Avalonia.Controls.Border>(result.Root);
        var presentation = Assert.IsAssignableFrom<Avalonia.Controls.Control>(result.CreatePresentation());
        var size = new Avalonia.Size(640, 360);
        presentation.Measure(size);
        presentation.Arrange(new Avalonia.Rect(size));

        Assert.Equal(size, presentation.Bounds.Size);
        Assert.Equal(new Avalonia.Rect(260, 140, 120, 80), content.Bounds);
    }

    [AvaloniaFact]
    public void ThePreviewPreservesTheWindowDesignDataContext()
    {
        var result = new XamlPreviewRenderer().Render("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
                    xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
                    mc:Ignorable="d" d:DataContext="Sample customer">
                <TextBlock Text="{Binding}" />
            </Window>
            """);

        Assert.True(result.Succeeded, result.Error);
        var text = Assert.IsType<Avalonia.Controls.TextBlock>(result.Root);
        Assert.Equal("Sample customer", text.Text);
    }

    [AvaloniaFact]
    public void LocalStylesRender()
    {
        Assert.Equal("", Failure("""
            <Window xmlns="https://github.com/avaloniaui">
              <Window.Styles>
                <Style Selector="Button"><Setter Property="Width" Value="80" /></Style>
              </Window.Styles>
              <Button Content="Go" />
            </Window>
            """));
    }

    [AvaloniaTheory]
    [InlineData("", Avalonia.Media.FlowDirection.RightToLeft)]
    [InlineData(" FlowDirection=\"LeftToRight\"", Avalonia.Media.FlowDirection.LeftToRight)]
    public void ThePreviewPreservesWindowFlowDirectionUnlessContentOverridesIt(
        string contentAttributes, Avalonia.Media.FlowDirection expected)
    {
        var result = new XamlPreviewRenderer().Render($"""
            <Window xmlns="https://github.com/avaloniaui" FlowDirection="RightToLeft">
                <Grid{contentAttributes}>
                    <TextBlock Text="Sample" />
                </Grid>
            </Window>
            """);

        Assert.True(result.Succeeded, result.Error);
        var content = Assert.IsType<Avalonia.Controls.Grid>(result.Root);
        Assert.Equal(expected, content.FlowDirection);
        Assert.Equal(expected, Assert.Single(content.Children).FlowDirection);
    }

    [AvaloniaFact]
    public void AUserControlRenders()
    {
        Assert.Equal("", Failure("""
            <UserControl xmlns="https://github.com/avaloniaui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         x:Class="MyApp.Panel">
              <Grid><Button Content="Go" /></Grid>
            </UserControl>
            """));
    }
}
