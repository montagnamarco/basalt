using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal async Task<bool> TryRestoreEditorRevisionAsync(EditorRecoveryCheckpoint.Recoverable candidate)
    {
        var revision = candidate.Revision;
        if (_loadingSolution || HasUnsavedEditorFor(revision.FilePath)) return false;

        var generation = _documentOpenGeneration;
        var diskText = await File.ReadAllTextAsync(revision.FilePath).ConfigureAwait(true);
        if (generation != _documentOpenGeneration
            || !string.Equals(diskText, revision.Baseline, StringComparison.Ordinal)
            || HasUnsavedEditorFor(revision.FilePath))
            return false;

        // Restoring as source keeps the change in the editor's normal save and conflict path.
        await OpenFileAsync(revision.FilePath, inDesigner: false, revision.OwningProjectPath,
            revision.LinkedProjectFilePath).ConfigureAwait(true);

        var checkpoint = await Task.Run(() => EditorRecoveryCheckpoint.TryClaim(candidate)).ConfigureAwait(true);
        if (checkpoint is null) return false;

        var adopted = false;
        try
        {
            // Opening a tab or waiting for the claim can outlast the first disk check.
            diskText = await File.ReadAllTextAsync(revision.FilePath).ConfigureAwait(true);
            if (generation != _documentOpenGeneration || HasUnsavedEditorFor(revision.FilePath)
                || !string.Equals(diskText, revision.Baseline, StringComparison.Ordinal)
                || FindOpenDocument(revision.FilePath, inDesigner: false) is not { IsReadOnly: false } document
                || !string.Equals(document.SavedText, revision.Baseline, StringComparison.Ordinal))
                return false;

            _ = document.RecoveryCheckpoint?.CloseAsync();
            AttachEditorRecovery(document, checkpoint);
            adopted = true;
            document.Text = revision.Text;
            ActivateDocument(document);
            return true;
        }
        finally
        {
            if (!adopted) checkpoint.ReleaseClaim();
        }
    }

    private void AttachEditorRecovery(EditorDocumentViewModel document, EditorRecoveryCheckpoint checkpoint)
    {
        checkpoint.ReportWriteState = exception => OnUiThread(() =>
        {
            if (document.RecoveryCheckpoint != checkpoint || !OpenDocuments.Contains(document)) return;

            var warning = Localizer.Get(StringKeys.EditorRecoveryWriteFailed, document.FileName);
            if (exception is null)
            {
                var resumed = Localizer.Get(StringKeys.EditorRecoveryWriteResumed, document.FileName);
                if (StatusMessage == warning) StatusMessage = resumed;
                WriteOutput(resumed);
                return;
            }

            StatusMessage = warning;
            WriteOutput(Localizer.Get(StringKeys.EditorRecoveryWriteFailedDetail, warning, exception.Message));
        });
        document.RecoveryCheckpoint = checkpoint;
    }

    private bool HasUnsavedEditorFor(string filePath) =>
        OpenDocuments.Any(document => document.IsModified && PathIdentity.Same(document.FilePath, filePath));
}
