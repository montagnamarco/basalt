using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

[Collection(SettingsFileCollection.Name)]
public sealed class XmlSchemaEditorTests : IDisposable
{
    private readonly string _settingsPath = Path.Combine(
        Path.GetTempPath(), "basalt-xsd-settings-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");

    public XmlSchemaEditorTests() => Environment.SetEnvironmentVariable("BASALT_SETTINGS", _settingsPath);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);
        try { File.Delete(_settingsPath); } catch (IOException) { }
    }

    [AvaloniaFact]
    public async Task SchemaTagsAreRenderedInXmlSyntaxColours()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-xsd-editor-").FullName;
        var file = Path.Combine(directory, "DataSet.xsd");
        await File.WriteAllTextAsync(file, "<schema>plaincontent</schema>");
        try
        {
            using var host = new TestWindow();
            var viewModel = (MainWindowViewModel)host.Window.DataContext!;
            await viewModel.OpenFileAsync(file);
            await host.SettleAsync();
            var editor = host.Window.GetVisualDescendants().OfType<CodeEditor>().Single()
                .GetVisualDescendants().OfType<TextEditor>().Single();
            var raster = Raster.Of(host.Window);
            var tag = InkOf(raster, host.Window, editor, "schema");
            var content = InkOf(raster, host.Window, editor, "plaincontent");
            Assert.True(Math.Abs(tag.R - content.R) + Math.Abs(tag.G - content.G) + Math.Abs(tag.B - content.B) > 40,
                $"Tag and content rendered with indistinguishable colours: {tag} and {content}.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExplorerRecognizesXmlSchemaAlongsideXml()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-xsd-explorer-").FullName;
        try
        {
            var project = Path.Combine(directory, "App.vbproj");
            await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            await File.WriteAllTextAsync(Path.Combine(directory, "DataSet.XSD"), "<schema />");
            var explorer = new SolutionExplorerViewModel();
            explorer.Load(project);
            var schema = Assert.Single(explorer.Roots[0].Children, node => node.Name == "DataSet.XSD");
            Assert.Equal(NodeKind.ConfigFile, schema.Kind);
            Assert.Equal(IconKind.XmlFile, ExplorerIcons.For(schema));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Color InkOf(Raster raster, Visual root, TextEditor editor, string token)
    {
        var index = editor.Text.IndexOf(token, StringComparison.Ordinal);
        var view = editor.TextArea.TextView;
        var start = editor.Document.GetLocation(index);
        var end = editor.Document.GetLocation(index + token.Length);
        var from = view.GetVisualPosition(new TextViewPosition(start.Line, start.Column), VisualYPosition.LineTop);
        var to = view.GetVisualPosition(new TextViewPosition(end.Line, end.Column), VisualYPosition.LineBottom);
        var topLeft = view.TranslatePoint(from, root) ?? from;
        var bottomRight = view.TranslatePoint(to, root) ?? to;
        var backgroundPoint = editor.TranslatePoint(new Point(editor.Bounds.Width - 40, 0), root) ?? default;
        var background = raster.At((int)backgroundPoint.X, (int)((topLeft.Y + bottomRight.Y) / 2));
        var counts = new Dictionary<Color, int>();
        for (var y = (int)Math.Floor(topLeft.Y); y < (int)Math.Ceiling(bottomRight.Y); y++)
            for (var x = (int)Math.Floor(topLeft.X); x < (int)Math.Ceiling(bottomRight.X); x++)
            {
                var pixel = raster.At(x, y);
                if (Raster.Contrast(pixel, background) < 1.5) continue;
                counts[pixel] = counts.GetValueOrDefault(pixel) + 1;
            }
        Assert.NotEmpty(counts);
        return counts.MaxBy(pair => pair.Value).Key;
    }
}
