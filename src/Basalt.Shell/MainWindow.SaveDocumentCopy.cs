using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell;

public partial class MainWindow
{
    private AsyncRelayCommand? _saveDocumentCopyCommand;

    private AsyncRelayCommand SaveDocumentCopyCommand => _saveDocumentCopyCommand ??=
        new AsyncRelayCommand(SaveActiveDocumentCopyAsync, () => ViewModel.ActiveDocument is not null);

    internal Func<EditorDocumentViewModel, Task<string?>>? PickDocumentCopyPathForTests { get; set; }

    private Task SaveActiveDocumentCopyAsync() =>
        ViewModel.ActiveDocument is { } document ? SaveDocumentCopyAsync(document) : Task.CompletedTask;

    private async Task SaveDocumentCopyAsync(EditorDocumentViewModel document)
    {
        if (!ViewModel.OpenDocuments.Contains(document)) return;

        try
        {
            var destination = await PickDocumentCopyPathAsync(document);
            if (destination is null || !ViewModel.OpenDocuments.Contains(document)) return;

            await document.WriteCopyAsync(destination);
            ViewModel.StatusMessage = Localizer.Get(StringKeys.StatusDocumentCopySaved, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await ReportSaveFailureAsync(document, exception);
        }
    }

    private async Task<string?> PickDocumentCopyPathAsync(EditorDocumentViewModel document, TopLevel? owner = null)
    {
        if (PickDocumentCopyPathForTests is { } pick)
            return await pick(document);

        var file = await (owner ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Localizer.Get(StringKeys.MenuFileSaveCopy),
            SuggestedFileName = Localizer.Get(StringKeys.DocumentCopySuggestedName,
                Path.GetFileNameWithoutExtension(document.FileName), Path.GetExtension(document.FileName)),
            ShowOverwritePrompt = false,
        });
        return file?.TryGetLocalPath();
    }
}
