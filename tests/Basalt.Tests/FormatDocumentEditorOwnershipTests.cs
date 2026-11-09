using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;

namespace Basalt.Tests;

public sealed class FormatDocumentEditorOwnershipTests
{
    [AvaloniaFact]
    public async Task ContextMenuFormatsItsOwnUnsavedDocumentWhenAnotherIsActive()
    {
        var directory = Directory.CreateTempSubdirectory("basalt-format-owner-").FullName;
        var firstPath = Path.Combine(directory, "First.vb");
        var secondPath = Path.Combine(directory, "Second.vb");
        const string firstDisk = "Class First\nEnd Class\n";
        const string secondDisk = "Class Second\nEnd Class\n";
        const string firstDraft = "Class First\nSub M()\nDim x = 1\nEnd Sub\nEnd Class\n";
        const string secondDraft = "Class Second\nSub N()\nDim y = 2\nEnd Sub\nEnd Class\n";
        await File.WriteAllTextAsync(firstPath, firstDisk);
        await File.WriteAllTextAsync(secondPath, secondDisk);
        try
        {
            using var host = new TestWindow();
            var viewModel = (MainWindowViewModel)host.Window.DataContext!;
            await viewModel.OpenFileAsync(firstPath);
            await host.SettleAsync();
            var firstEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>());
            var first = firstEditor.Document;
            var firstText = Assert.Single(firstEditor.GetVisualDescendants().OfType<TextEditor>());
            firstText.Text = firstDraft;
            Assert.Equal(firstDraft, first.Text);
            await viewModel.OpenFileAsync(secondPath);
            await host.SettleAsync();
            var second = viewModel.ActiveDocument!;
            var secondEditor = Assert.Single(host.Window.GetVisualDescendants().OfType<CodeEditor>(),
                editor => editor.Document == second);
            var secondText = Assert.Single(secondEditor.GetVisualDescendants().OfType<TextEditor>());
            secondText.Text = secondDraft;
            Assert.Equal(secondDraft, second.Text);
            Assert.Equal(secondPath, second.FilePath);

            firstEditor.EditorMenu.Items[EditorCommand.FormatDocument]
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (first.Text == firstDraft && second.Text == secondDraft)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, timeout.Token);
            }

            Assert.NotEqual(firstDraft, first.Text);
            Assert.Contains("    Sub M()", first.Text);
            Assert.Equal(secondDraft, second.Text);
            Assert.True(first.IsModified);
            Assert.True(second.IsModified);
            Assert.Equal(firstDisk, await File.ReadAllTextAsync(firstPath));
            Assert.Equal(secondDisk, await File.ReadAllTextAsync(secondPath));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("edit")]
    [InlineData("retarget")]
    public async Task PendingFormatDoesNotOverwriteChangedOrRetiredDocument(string change)
    {
        var directory = Directory.CreateTempSubdirectory("basalt-format-pending-").FullName;
        var path = Path.Combine(directory, "First.vb");
        const string draft = "Class First\nSub M()\nEnd Sub\nEnd Class\n";
        await File.WriteAllTextAsync(path, draft);
        try
        {
            using var viewModel = new MainWindowViewModel();
            var document = new EditorDocumentViewModel(path, draft);
            viewModel.OpenDocuments.Add(document);
            viewModel.ActiveDocument = document;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.FormattingGateForTests = () =>
            {
                entered.TrySetResult();
                return release.Task;
            };
            var status = viewModel.StatusMessage;
            var formatting = viewModel.FormatDocumentAsync(document);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (change == "close")
                {
                    viewModel.CloseDocument(document);
                    viewModel.OpenDocuments.Add(new EditorDocumentViewModel(path, draft));
                }
                else if (change == "edit") document.Text = draft + "' typed while formatting\n";
                else document.Retarget(Path.Combine(directory, "Moved.vb"));
            }
            finally
            {
                release.TrySetResult();
                await formatting.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal(change == "edit" ? draft + "' typed while formatting\n" : draft, document.Text);
            Assert.Equal(status, viewModel.StatusMessage);
            Assert.Equal(draft, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaFact]
    public async Task AlreadyClosedDocumentIsNotFormatted()
    {
        using var viewModel = new MainWindowViewModel();
        var document = new EditorDocumentViewModel("Closed.vb", "Class C\nSub M()\nEnd Sub\nEnd Class\n");
        var entered = false;
        viewModel.FormattingGateForTests = () =>
        {
            entered = true;
            return Task.CompletedTask;
        };
        await viewModel.FormatDocumentAsync(document);
        Assert.False(entered);
        Assert.Equal("Class C\nSub M()\nEnd Sub\nEnd Class\n", document.Text);
    }
}
