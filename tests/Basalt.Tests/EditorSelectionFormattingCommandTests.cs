using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class EditorSelectionFormattingCommandTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MenuFormatsAllSelectedLinesIndependentlyOfAutomaticTyping(bool automaticTyping)
    {
        const string source = "Module M\n    Sub Main()\n        Dim first=1\n        Dim second=2\n        Dim third=3\n    End Sub\nEnd Module\n";
        var directory = Directory.CreateTempSubdirectory("basalt-selection-menu-");
        var path = Path.Combine(directory.FullName, "Program.vb");
        await File.WriteAllTextAsync(path, source);

        try
        {
            using var host = new TestWindow();
            var viewModel = (MainWindowViewModel)host.Window.DataContext!;
            await viewModel.OpenFileAsync(path);
            await host.SettleAsync();

            var code = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
            var editor = Assert.Single(code.GetVisualDescendants().OfType<TextEditor>());
            code.AutoFormatWhileTyping = automaticTyping;
            var firstLine = editor.Document.GetLineByNumber(3);
            var secondLine = editor.Document.GetLineByNumber(4);
            editor.Select(firstLine.Offset, secondLine.EndOffset - firstLine.Offset);
            code.EditorMenu.UpdateAvailabilityForTests();
            Assert.True(code.EditorMenu.IsEnabled(EditorCommand.FormatSelection));

            code.EditorMenu.Items[EditorCommand.FormatSelection]
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (editor.Text == source)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, timeout.Token);
            }

            Assert.Contains("        Dim first = 1\n", editor.Text);
            Assert.Contains("        Dim second = 2\n", editor.Text);
            Assert.Contains("        Dim third=3\n", editor.Text);
            Assert.Equal(editor.Text, code.Document.Text);
            Assert.Equal(source, await File.ReadAllTextAsync(path));

            editor.Undo();
            Assert.Equal(source, editor.Text);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
