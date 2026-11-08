using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace.Refactoring;

namespace Basalt.Shell;

public sealed partial class MainWindow
{
    /// <summary>Cleans the active native VB document after showing its complete diff.</summary>
    internal async Task CleanUpDocumentAsync()
    {
        if (ActingDocument is not { } document)
        {
            return;
        }

        if (document.IsReadOnly
            || document.Language != SourceLanguage.VisualBasic
            || DesignerInFront is not null
            || WinFormsDesignerInFront is not null
            || CurrentCodeEditor() is null)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.CodeCleanupUnavailable));
            return;
        }

        await ViewModel.SyncActiveDocumentAsync();

        var originalText = document.Text;
        bool Current() => ReferenceEquals(ActingDocument, document)
            && ViewModel.OpenDocuments.Contains(document)
            && string.Equals(document.Text, originalText, StringComparison.Ordinal);

        var preview = await Task.Run(() => ViewModel.PreviewCodeCleanupAsync(
            document.FilePath, originalText));

        if (!Current())
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorSmartTagsChanged));
            return;
        }

        if (!preview.CanApply)
        {
            ViewModel.WriteOutput(preview.Problem ?? Localizer.Get(StringKeys.CodeCleanupUnchanged));
            return;
        }

        EditorSmartTagTransaction transaction;

        try
        {
            transaction = await EditorSmartTagTransaction.CaptureAsync(
                preview, ViewModel.OpenDocuments);
        }
        catch (InvalidOperationException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorSmartTagsChanged));
            return;
        }

        if (!Current())
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorSmartTagsChanged));
            return;
        }

        var dialog = new RefactoringPreviewDialog(preview);
        await dialog.ShowDialog(this);

        if (!dialog.Accepted)
        {
            return;
        }

        try
        {
            await transaction.ApplyAsync(Current);
        }
        catch (InvalidOperationException)
        {
            ViewModel.WriteOutput(Localizer.Get(StringKeys.EditorSmartTagsChanged));
        }
    }
}
