using System.Data;
using System.Globalization;
using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Core.Localization;
using Basalt.Shell;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;

namespace Basalt.Tests;

[Collection(SettingsFileCollection.Name)]
public sealed class DataSetSchemaOutlineDialogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-dataset-outline-ui-").FullName;
    private readonly string? _previousSettings = Environment.GetEnvironmentVariable("BASALT_SETTINGS");
    private readonly ThemeVariant? _previousVariant = Application.Current?.RequestedThemeVariant;

    public DataSetSchemaOutlineDialogTests() =>
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", Path.Combine(_root, "settings.json"));

    [AvaloniaFact]
    public async Task TheEditorPreviewsUnsavedSchemaTextWithoutChangingTheFileOrUndoHistory()
    {
        var schemaPath = Path.Combine(_root, "Business.xsd");
        var original = Schema("OldColumn");
        await File.WriteAllTextAsync(schemaPath, original);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenFileAsync(schemaPath);
        await host.SettleAsync();
        var editor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
        var document = editor.DocumentForTests;
        var columnOffset = document.Text.IndexOf("OldColumn", StringComparison.Ordinal);
        document.Replace(columnOffset, "OldColumn".Length, "UnsavedColumn");
        var unsaved = document.Text;
        var sourceDocument = Assert.IsType<EditorDocumentViewModel>(shell.ActiveDocument);
        Assert.True(sourceDocument.IsModified);
        Assert.True(document.UndoStack.CanUndo);
        var otherPath = Path.Combine(_root, "Other.xsd");
        await File.WriteAllTextAsync(otherPath, Schema("OtherDocumentColumn"));
        await shell.OpenFileAsync(otherPath);
        await host.SettleAsync();
        var otherDocument = shell.ActiveDocument;
        Assert.NotSame(sourceDocument, otherDocument);
        editor.EditorMenu.UpdateAvailabilityForTests();
        var preview = Assert.Single(editor.EditorMenu.Items.Values.Where(item =>
            Equals(item.Header, Localizer.Get("Editor_MenuPreviewDataSetSchema"))));
        Assert.True(preview.IsEnabled);
        preview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        var outlineWindow = Assert.Single(host.Window.OwnedWindows);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!outlineWindow.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "UnsavedColumn"))
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
                outlineWindow.UpdateLayout();
            }
            Assert.Equal(unsaved, document.Text);
            Assert.True(sourceDocument.IsModified);
            Assert.Same(otherDocument, shell.ActiveDocument);
            Assert.Equal(original, await File.ReadAllTextAsync(schemaPath));
        }
        finally
        {
            outlineWindow.Close();
        }

        document.UndoStack.Undo();
        Assert.Equal(original, document.Text);
        Assert.Equal(original, await File.ReadAllTextAsync(schemaPath));
    }

    [AvaloniaFact]
    public async Task OtherExtensionsAndAQueuedActionFromAClosedEditorDoNotOpenAnOutline()
    {
        var schemaPath = Path.Combine(_root, "Business.XSD");
        var sourcePath = Path.Combine(_root, "Program.vb");
        await File.WriteAllTextAsync(schemaPath, Schema("Name"));
        await File.WriteAllTextAsync(sourcePath, "Module Program\nEnd Module");
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenFileAsync(schemaPath);
        await host.SettleAsync();
        var schemaEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
        var schemaDocument = Assert.IsType<EditorDocumentViewModel>(shell.ActiveDocument);
        schemaEditor.EditorMenu.UpdateAvailabilityForTests();
        var schemaAction = SchemaAction(schemaEditor);
        Assert.True(schemaAction.IsEnabled);

        await shell.OpenFileAsync(sourcePath);
        await host.SettleAsync();
        var sourceEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>()
            .Where(editor => ReferenceEquals(editor.Document, shell.ActiveDocument)));
        sourceEditor.EditorMenu.UpdateAvailabilityForTests();
        var sourceAction = SchemaAction(sourceEditor);
        Assert.False(sourceAction.IsEnabled);
        sourceAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        shell.CloseDocument(schemaDocument);
        schemaAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        await Task.Yield();

        Assert.Empty(host.Window.OwnedWindows);
        Assert.DoesNotContain(schemaDocument, shell.OpenDocuments);
    }

    [AvaloniaFact]
    public async Task ARejectedCaptureHasNoTextAndTheTooLargeStateDoesNotParseIt()
    {
        var schemaPath = Path.Combine(_root, "Business.xsd");
        var original = Schema("Name");
        await File.WriteAllTextAsync(schemaPath, original);
        using var host = new TestWindow();
        var shell = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await shell.OpenFileAsync(schemaPath);
        await host.SettleAsync();
        var editor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
        var captured = editor.TryCaptureTextSnapshot(editor.DocumentForTests.TextLength - 1, out var refusedText);
        Assert.False(captured);
        Assert.Empty(refusedText);
        Assert.Equal(original, editor.DocumentForTests.Text);

        var dialog = DataSetSchemaOutlineDialog.ForUnavailable("Business.xsd", DataSetSchemaOutlineUnavailableReason.TooLarge);
        dialog.Show();
        try
        {
            await dialog.CurrentReadForTests;
            Assert.Equal(Localizer.Get(StringKeys.DataSetSchemaTooLarge), dialog.StatusForTests);
            Assert.Empty(Columns(dialog));
        }
        finally
        {
            dialog.Close();
        }
        Assert.Equal(original, await File.ReadAllTextAsync(schemaPath));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResultOrErrorAfterClosingDoesNotChangeTheOutline(bool fail)
    {
        var pending = new TaskCompletionSource<DataSetSchemaOutlineResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cancellation = default;
        var calls = 0;
        var dialog = new DataSetSchemaOutlineDialog("Business.xsd", "captured schema", (text, token) =>
        {
            Assert.Equal("captured schema", text);
            calls++;
            cancellation = token;
            return pending.Task;
        });
        dialog.Show();
        var read = dialog.CurrentReadForTests;
        var status = dialog.StatusForTests;
        dialog.Close();
        Assert.True(cancellation.IsCancellationRequested);
        if (fail) pending.SetException(new IOException("An obsolete read failed."));
        else pending.SetResult(OutlineResult());
        await read;

        Assert.Equal(1, calls);
        Assert.Equal(status, dialog.StatusForTests);
        Assert.Empty(Columns(dialog));
    }

    [AvaloniaFact]
    public async Task TheMinimumWindowRendersColumnGlyphsAndCanSwitchTables()
    {
        var dialog = new DataSetSchemaOutlineDialog("Business.xsd", "captured schema", (_, _) => Task.FromResult(OutlineResult()));
        dialog.Width = 520;
        dialog.Height = 400;
        dialog.Show();
        try
        {
            await dialog.CurrentReadForTests;
            Assert.Equal("Customer Name", Assert.Single(Columns(dialog)).Name);
            dialog.TableSelectorForTests.SelectedIndex = 1;
            Assert.Equal("OrderId", Assert.Single(Columns(dialog)).Name);
            dialog.TableSelectorForTests.SelectedIndex = 0;
            dialog.ColumnListForTests.SelectedIndex = -1;
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var columnText = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.Text == "Customer Name"));
            var textBounds = Raster.BoundsIn(columnText, dialog);
            var listBounds = Raster.BoundsIn(dialog.ColumnListForTests, dialog);
            var raster = Raster.Of(dialog);
            Assert.True(textBounds.Width > 0 && textBounds.Height > 0);
            Assert.True(textBounds.X >= listBounds.X && textBounds.Y >= listBounds.Y);
            Assert.True(textBounds.Right <= listBounds.Right && textBounds.Bottom <= listBounds.Bottom);
            Assert.True(listBounds.Right <= 520 && listBounds.Bottom <= 400);
            Assert.True(raster.BestContrastAgainst(textBounds, Colors.White) > 1.05);
            using var bitmap = new RenderTargetBitmap(new PixelSize(520, 400));
            bitmap.Render(dialog);
            bitmap.Save(Path.Combine(Path.GetTempPath(), "basalt-dataset-schema-outline.png"));
        }
        finally
        {
            dialog.Close();
        }
    }

    private static MenuItem SchemaAction(CodeEditor editor) => Assert.Single(editor.EditorMenu.Items.Values
        .Where(item => Equals(item.Header, Localizer.Get(StringKeys.EditorMenuPreviewDataSetSchema))));

    private static IEnumerable<DataSetSchemaColumn> Columns(DataSetSchemaOutlineDialog dialog) =>
        dialog.ColumnListForTests.ItemsSource as IEnumerable<DataSetSchemaColumn> ?? [];

    private static DataSetSchemaOutlineResult OutlineResult() => new(new DataSetSchemaOutline("Business",
        [new DataSetSchemaTable("Customers", [new DataSetSchemaColumn("Customer Name", "string", true, DataSetSchemaColumnMapping.Element)]),
         new DataSetSchemaTable("Orders", [new DataSetSchemaColumn("OrderId", "int", false, DataSetSchemaColumnMapping.Attribute)])]),
        DataSetSchemaOutlineUnavailableReason.None);

    private static string Schema(string columnName)
    {
        using var dataSet = new DataSet("Business");
        var customers = dataSet.Tables.Add("Customers");
        customers.Columns.Add("Id", typeof(int)).AllowDBNull = false;
        customers.Columns.Add(columnName, typeof(string));
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true }))
            dataSet.WriteXmlSchema(writer);
        return text.ToString();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BASALT_SETTINGS", _previousSettings);
        if (Application.Current is { } application) application.RequestedThemeVariant = _previousVariant;
        Directory.Delete(_root, recursive: true);
    }
}
