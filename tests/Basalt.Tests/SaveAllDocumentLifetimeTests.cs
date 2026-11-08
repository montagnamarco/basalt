using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Shell.ViewModels;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Tests;

public sealed class SaveAllDocumentLifetimeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("basalt-save-all-lifetime-").FullName;

    public void Dispose() => ScratchFolder.Delete(_folder);

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RevalidatesTheCurrentBufferAfterFormatting(bool reopenDocument, bool saveAll)
    {
        var path = Path.Combine(_folder, "Second.vb");
        const string original = "Module Second\nEnd Module\n";
        await File.WriteAllTextAsync(path, original);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenFileAsync(path);
        var obsolete = Assert.Single(viewModel.OpenDocuments);
        obsolete.Text += "' Obsolete changes\n";

        await ReplaceDuringFormattingAsync(viewModel, obsolete, original, reopenDocument, saveAll);

        var expectedStatus = reopenDocument
            ? Localizer.Get(StringKeys.StatusSaved, "Second.vb")
            : Localizer.Get(StringKeys.StatusNothingToSave);
        Assert.Equal(expectedStatus, viewModel.StatusMessage);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevalidatesAFormCompanionAfterFormatting(bool reopenDocument)
    {
        var designerPath = Path.Combine(_folder, "MainForm.Designer.vb");
        var codePath = Path.Combine(_folder, "MainForm.vb");
        const string original = "Partial Class MainForm\nEnd Class\n";
        await File.WriteAllTextAsync(designerPath, WinFormsDesignerDocumentTests.Source);
        await File.WriteAllTextAsync(codePath, original);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        await viewModel.OpenFileAsync(designerPath, inDesigner: true);
        await viewModel.OpenFileAsync(codePath);
        var designer = viewModel.OpenDocuments.Single(document => document.FilePath == designerPath);
        var obsolete = viewModel.OpenDocuments.Single(document => document.FilePath == codePath);
        designer.Text += "\n' Save designer first\n";
        obsolete.Text += "' Obsolete changes\n";

        await ReplaceDuringFormattingAsync(viewModel, obsolete, original, reopenDocument);

        Assert.Equal(designer.Text, await File.ReadAllTextAsync(designerPath));
        Assert.False(designer.IsModified);
    }

    private static async Task ReplaceDuringFormattingAsync(
        MainWindowViewModel viewModel, EditorDocumentViewModel obsolete,
        string original, bool reopenDocument, bool saveAll = true)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.FormatOnSave = true;
        viewModel.FormattingGateForTests = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var save = saveAll
            ? viewModel.SaveAllAsync()
            : viewModel.SaveCommand.ExecuteAsync(null);
        EditorDocumentViewModel? replacement = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            viewModel.OpenDocuments.Remove(obsolete);
            if (reopenDocument)
            {
                replacement = new EditorDocumentViewModel(obsolete.FilePath, original);
                replacement.Text += "' Current changes\n";
                viewModel.OpenDocuments.Add(replacement);
            }
        }
        finally
        {
            release.TrySetResult();
            await save.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(replacement?.Text ?? original, await File.ReadAllTextAsync(obsolete.FilePath));
        Assert.True(obsolete.IsModified);
        if (replacement is not null)
            Assert.False(replacement.IsModified);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavesTheCurrentBufferInsteadOfAClosedOrReplacedOne(bool reopenDocument)
    {
        var firstPath = Path.Combine(_folder, "First.vb");
        var secondPath = Path.Combine(_folder, "Second.vb");
        const string original = "Module Second\nEnd Module\n";
        await File.WriteAllTextAsync(firstPath, "Module First\nEnd Module\n");
        await File.WriteAllTextAsync(secondPath, original);
        using var host = new TestWindow();
        var viewModel = Assert.IsType<MainWindowViewModel>(host.Window.DataContext);
        viewModel.FormatOnSave = false;
        await viewModel.OpenFileAsync(firstPath);
        await viewModel.OpenFileAsync(secondPath);

        var first = viewModel.OpenDocuments.Single(document => document.FilePath == firstPath);
        var obsolete = viewModel.OpenDocuments.Single(document => document.FilePath == secondPath);
        first.Text += "' Save first\n";
        obsolete.Text += "' Do not save this obsolete buffer\n";
        EditorDocumentViewModel? replacement = null;
        var changed = false;
        first.Saved += (_, _) =>
        {
            void ReplacePendingBuffer()
            {
                viewModel.OpenDocuments.Remove(obsolete);
                if (reopenDocument)
                {
                    replacement = new EditorDocumentViewModel(secondPath, original);
                    replacement.Text += "' Save the current buffer\n";
                    viewModel.OpenDocuments.Add(replacement);
                }

                changed = true;
            }

            if (Dispatcher.UIThread.CheckAccess())
                ReplacePendingBuffer();
            else
                Dispatcher.UIThread.InvokeAsync(ReplacePendingBuffer).GetAwaiter().GetResult();
        };

        await viewModel.SaveAllAsync();

        Assert.True(changed);
        Assert.Equal(first.Text, await File.ReadAllTextAsync(firstPath));
        Assert.False(first.IsModified);
        Assert.Equal(reopenDocument ? replacement!.Text : original, await File.ReadAllTextAsync(secondPath));
        Assert.True(obsolete.IsModified);
        if (replacement is not null)
            Assert.False(replacement.IsModified);

        var expectedStatus = reopenDocument
            ? Localizer.Get(StringKeys.StatusSavedMany, 2)
            : Localizer.Get(StringKeys.StatusSaved, "First.vb");
        Assert.Equal(expectedStatus, viewModel.StatusMessage);
    }
}
