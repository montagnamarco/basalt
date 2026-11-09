using Basalt.Core.Localization;
using Basalt.Workspace;
using CommunityToolkit.Mvvm.Input;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private async Task SaveAsync()
    {
        var document = ActiveDocument;
        if (document is null) return;

        var savedPaths = new HashSet<string>(PathIdentity.Comparer);
        var generationFailed = await SaveDocumentAsync(document, savedPaths).ConfigureAwait(true);
        SetSaveStatus(savedPaths, generationFailed);
    }

    /// <summary>Saves every document that has unsaved changes.</summary>
    public async Task SaveAllAsync()
    {
        var pending = OpenDocuments
            .Where(document => document.IsModified)
            .ToList();
        var savedPaths = new HashSet<string>(PathIdentity.Comparer);
        var generationFailed = SettingsGenerationOutcome.None;

        foreach (var pendingDocument in pending)
        {
            var document = CurrentDocumentForSave(pendingDocument);
            if (document is null || !document.IsModified) continue;

            generationFailed |= await SaveDocumentAsync(document, savedPaths).ConfigureAwait(true);
        }

        SetSaveStatus(savedPaths, generationFailed);
    }

    private async Task<SettingsGenerationOutcome> SaveDocumentAsync(EditorDocumentViewModel document, ISet<string> savedPaths)
    {
        if (document.IsReadOnly) return SettingsGenerationOutcome.None;

        var prepared = await PrepareDocumentForSaveAsync(document, applySaveRules: true)
            .ConfigureAwait(true);
        if (prepared is null) return SettingsGenerationOutcome.None;

        var path = prepared.FilePath;
        var text = prepared.Text;
        await prepared.SaveAsync().ConfigureAwait(true);
        savedPaths.Add(path);
        await UpdateSavedDocumentAsync(prepared).ConfigureAwait(true);
        await SaveWinFormsCompanionAsync(prepared, savedPaths).ConfigureAwait(true);
        return await RegenerateSavedVisualBasicSettingsAsync(prepared, path, text).ConfigureAwait(true);
    }

    private async Task<EditorDocumentViewModel?> PrepareDocumentForSaveAsync(
        EditorDocumentViewModel pendingDocument, bool applySaveRules)
    {
        while (CurrentDocumentForSave(pendingDocument) is { } document)
        {
            SynchronizeDesignerForSave(document);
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

    private void SynchronizeDesignerForSave(EditorDocumentViewModel document)
    {
        if (!_designerSessions.TryGetValue(document, out var session)) return;

        // A designer session only owns the text it last produced. A buffer
        // subsequently edited in code must not be replaced by its old model.
        if (_designerSessionText.TryGetValue(document, out var produced) && produced == document.Text)
        {
            document.Text = session.Document.ToXaml();
            _designerSessionText[document] = document.Text;
        }
        else
        {
            ForgetDesignerSession(document);
        }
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
