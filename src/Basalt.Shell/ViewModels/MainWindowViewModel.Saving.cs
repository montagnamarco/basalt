using Basalt.Core.Localization;
using Basalt.Workspace;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _designerSaveGate = new(1, 1);

    [RelayCommand]
    private async Task SaveAsync()
    {
        var document = ActiveDocument;
        if (document is null) return;

        try
        {
            await SaveDocumentWithStatusAsync(document).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusMessage = LogSaveFailure(document, exception);
        }
    }

    internal async Task SaveDocumentWithStatusAsync(EditorDocumentViewModel document)
    {
        var savedPaths = new HashSet<string>(PathIdentity.Comparer);
        var generationFailed = await SaveDocumentAsync(document, savedPaths).ConfigureAwait(true);
        SetSaveStatus(savedPaths, generationFailed);
    }

    internal Task SaveAllFromEditorAsync() => SaveAllAsync(continueAfterFailure: true);

    /// <summary>Saves every document that has unsaved changes.</summary>
    public Task SaveAllAsync() => SaveAllAsync(continueAfterFailure: false);

    private async Task SaveAllAsync(bool continueAfterFailure)
    {
        var pending = OpenDocuments
            .Where(document => document.IsModified)
            .ToList();
        var savedPaths = new HashSet<string>(PathIdentity.Comparer);
        var generationFailed = SettingsGenerationOutcome.None;

        var failedFormPaths = new HashSet<string>(PathIdentity.Comparer);
        string? failureMessage = null;
        foreach (var pendingDocument in pending)
        {
            var document = CurrentDocumentForSave(pendingDocument);
            if (document is null || !document.IsModified) continue;

            var formPath = continueAfterFailure ? FindWinFormsFormPath(document.FilePath) : null;
            if (formPath is not null && failedFormPaths.Contains(formPath)) continue;

            try
            {
                generationFailed |= await SaveDocumentAsync(document, savedPaths, saveAll: true).ConfigureAwait(true);
            }
            catch (Exception exception) when (continueAfterFailure && exception is (IOException or UnauthorizedAccessException))
            {
                if (formPath is not null) failedFormPaths.Add(formPath);
                failureMessage = LogSaveFailure(document, exception);
            }
        }

        SetSaveStatus(savedPaths, generationFailed);
        if (failureMessage is not null) StatusMessage = failureMessage;
    }

    private string LogSaveFailure(EditorDocumentViewModel document, Exception exception)
    {
        var message = Localizer.Get(StringKeys.SaveChangesSaveFailedMessage, document.FileName, exception.Message);
        AppendOutput($"[save] {message}");
        return message;
    }

    private async Task<SettingsGenerationOutcome> SaveDocumentAsync(
        EditorDocumentViewModel document, ISet<string> savedPaths, bool saveAll = false)
    {
        if (!RequiresDesignerSave(document.FilePath))
            return await SaveCurrentDocumentAsync(document, savedPaths, saveAll).ConfigureAwait(true);

        await _designerSaveGate.WaitAsync().ConfigureAwait(true);
        try
        {
            // Another command may have saved this buffer as a designer companion while we waited.
            if (CurrentDocumentForSave(document) is not { } current || (saveAll && !current.IsModified))
                return SettingsGenerationOutcome.None;

            return await SaveCurrentDocumentAsync(current, savedPaths, saveAll).ConfigureAwait(true);
        }
        finally
        {
            _designerSaveGate.Release();
        }
    }

    private async Task<SettingsGenerationOutcome> SaveCurrentDocumentAsync(
        EditorDocumentViewModel document, ISet<string> savedPaths, bool saveAll)
    {
        if (document.IsReadOnly) return SettingsGenerationOutcome.None;

        var prepared = await PrepareDocumentForSaveAsync(document, applySaveRules: true)
            .ConfigureAwait(true);
        if (prepared is null) return SettingsGenerationOutcome.None;

        CheckWinFormsSaveDestinations(prepared);
        var path = prepared.FilePath;
        var text = prepared.Text;
        var formPath = FindWinFormsFormPath(path);
        if (formPath is not null && saveAll && OpenDocuments.Any(peer => !ReferenceEquals(peer, prepared)
            && peer.IsModified && PathIdentity.Same(peer.FilePath, path)))
        {
            // Save All has no explicit choice between the two edited views.
            throw new IOException(Localizer.Get(StringKeys.DesignerSaveMultipleEdits, path));
        }

        if (formPath is not null || IsXamlSave(path))
        {
            await SaveDesignerDocumentsAsync(prepared, savedPaths).ConfigureAwait(true);
        }
        else
        {
            await prepared.SaveAsync().ConfigureAwait(true);
            savedPaths.Add(path);
            await UpdateSavedDocumentAsync(prepared).ConfigureAwait(true);
        }
        return await RegenerateSavedVisualBasicSettingsAsync(prepared, path, text).ConfigureAwait(true);
    }

    private bool RequiresDesignerSave(string path) => FindWinFormsFormPath(path) is not null || IsXamlSave(path);

    private static bool IsXamlSave(string path) =>
        path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);

    private async Task<EditorDocumentViewModel?> PrepareDocumentForSaveAsync(
        EditorDocumentViewModel pendingDocument, bool applySaveRules)
    {
        while (CurrentDocumentForSave(pendingDocument) is { } document)
        {
            ForgetStaleDesignerSession(document);
            if (FormatOnSave && !document.OpenInDesigner)
                await FormatDocumentAsync(document).ConfigureAwait(true);

            // Formatting and file rules yield to user input. A closed buffer
            // must not overwrite a newer tab for the same file when they finish.
            if (!ReferenceEquals(CurrentDocumentForSave(document), document))
            {
                pendingDocument = document;
                continue;
            }

            if (applySaveRules && !document.OpenInDesigner)
                await ApplySaveRulesAsync(document).ConfigureAwait(true);

            if (ReferenceEquals(CurrentDocumentForSave(document), document)) return document;
            pendingDocument = document;
        }

        return null;
    }

    private void ForgetStaleDesignerSession(EditorDocumentViewModel document)
    {
        if (!_designerSessions.ContainsKey(document)) return;

        // Designer edits already update the buffer. A save must preserve its
        // current markup, including any subsequent edits made in the text view.
        if (!_designerSessionText.TryGetValue(document, out var synchronizedText)
            || synchronizedText != document.Text)
            ForgetDesignerSession(document);
    }

    private EditorDocumentViewModel? CurrentDocumentForSave(EditorDocumentViewModel pendingDocument)
    {
        // Keep a live instance after a rename, otherwise resolve its current
        // replacement without performing file-system work on the UI thread.
        if (OpenDocuments.Contains(pendingDocument)) return pendingDocument;

        return OpenDocuments.FirstOrDefault(document =>
            string.Equals(document.FilePath, pendingDocument.FilePath, PathIdentity.Comparison));
    }

    private Task UpdateSavedDocumentAsync(EditorDocumentViewModel document)
    {
        var current = CurrentDocumentForSave(document) ?? document;
        return _languageService.UpdateDocumentAsync(current.FilePath, current.Text);
    }

    private void SetSaveStatus(IReadOnlyCollection<string> savedPaths, SettingsGenerationOutcome generationFailed)
    {
        if (generationFailed.HasFlag(SettingsGenerationOutcome.PartialFailure))
        {
            StatusMessage = Localizer.Get(StringKeys.SettingsOutputPartialFailure);
            AppendOutput(StatusMessage);
            return;
        }
        if (generationFailed.HasFlag(SettingsGenerationOutcome.Refused))
        {
            StatusMessage = Localizer.Get(StringKeys.SettingsDesignerNotRegenerated);
            AppendOutput(StatusMessage);
            return;
        }

        StatusMessage = savedPaths.Count switch
        {
            0 => Localizer.Get(StringKeys.StatusNothingToSave),
            1 => Localizer.Get(StringKeys.StatusSaved, Path.GetFileName(savedPaths.First())),
            _ => Localizer.Get(StringKeys.StatusSavedMany, savedPaths.Count)
        };
    }
}
