using System.Text;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task SaveDesignerDocumentsAsync(EditorDocumentViewModel document, ISet<string> savedPaths)
    {
        using var session = new WinFormsResourcePublication.SaveSession(EditorRecoveryDirectory);
        var published = new List<(EditorDocumentViewModel Document, string Path, string PreviousText, string SavedText)>();
        try
        {
            await CheckDesignerCompanionBaselinesAsync(document).ConfigureAwait(true);

            // A clean form tab can initiate a save of its modified resources
            // without rewriting the designer file or requiring write access to it.
            if (document.IsModified || !ModifiedWinFormsCompanions(document).Any())
                await PublishDesignerDocumentAsync(document, session, published).ConfigureAwait(true);
            // A tab can be replaced while another companion is being saved.
            var pendingPaths = ModifiedWinFormsCompanions(document)
                .Select(item => PathIdentity.Canonical(item.FilePath))
                .Distinct(PathIdentity.Comparer)
                .ToArray();
            foreach (var companionPath in pendingPaths)
            {
                var modifiedTabs = OpenDocuments.Where(item => item.IsModified
                    && PathIdentity.Same(item.FilePath, companionPath))
                    .Take(2)
                    .ToArray();
                if (modifiedTabs.Length == 0) continue;
                if (modifiedTabs.Length > 1)
                    throw new IOException(Localizer.Get(StringKeys.DesignerSaveMultipleEdits, companionPath));

                var prepared = await PrepareDocumentForSaveAsync(modifiedTabs[0], applySaveRules: false)
                    .ConfigureAwait(true);
                if (prepared is null || !prepared.IsModified) continue;

                await PublishDesignerDocumentAsync(prepared, session, published).ConfigureAwait(true);
            }
        }
        catch (Exception failure)
        {
            try
            {
                await Task.Run(session.Revert).ConfigureAwait(true);
            }
            catch (IOException recovery)
            {
                throw new IOException(Localizer.Get(StringKeys.DesignerSaveRecovery, recovery.Message), failure);
            }
            finally
            {
                foreach (var (savedDocument, _, previousText, _) in published)
                    savedDocument.UpdateSavedText(previousText);
            }
            throw;
        }

        await Task.Run(session.CompletePublication).ConfigureAwait(true);

        foreach (var (savedDocument, path, _, savedText) in published)
        {
            savedPaths.Add(path);
            var peerTabs = OpenDocuments.Where(peer => !ReferenceEquals(peer, savedDocument)
                && PathIdentity.Same(peer.FilePath, path)).ToArray();
            foreach (var peer in peerTabs)
                peer.RefreshCleanBuffer(savedText);


            savedDocument.NotifySaved();
            await UpdateSavedDocumentAsync(savedDocument).ConfigureAwait(true);
        }
    }

    private Task CheckDesignerCompanionBaselinesAsync(EditorDocumentViewModel document)
    {
        var companions = ModifiedWinFormsCompanions(document)
            .Select(companion => (companion.FilePath, companion.SavedText))
            .ToArray();
        if (companions.Length == 0) return Task.CompletedTask;

        return Task.Run(() =>
        {
            foreach (var (path, baseline) in companions)
                ReadDesignerSaveSource(path, baseline);
        });
    }

    private static async Task PublishDesignerDocumentAsync(
        EditorDocumentViewModel document,
        WinFormsResourcePublication.SaveSession session,
        List<(EditorDocumentViewModel Document, string Path, string PreviousText, string SavedText)> published)
    {
        var path = document.FilePath;
        var text = document.Text;
        var previousText = document.SavedText;
        await Task.Run(() =>
        {
            var (originalBytes, encoding) = ReadDesignerSaveSource(path, previousText);
            var updatedBytes = encoding.GetPreamble()
                .Concat(encoding.GetBytes(text))
                .ToArray();
            session.Publish(new WinFormsResourcePublication.Output(path, originalBytes, updatedBytes));
        }).ConfigureAwait(true);

        published.Add((document, path, previousText, text));
        document.UpdateSavedText(text);
    }

    private static (byte[] Bytes, Encoding Encoding) ReadDesignerSaveSource(string path, string baseline)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new IOException(Localizer.Get(StringKeys.DesignerSaveDiskConflict, path), exception);
        }

        using var stream = new MemoryStream(bytes);
        using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!string.Equals(reader.ReadToEnd(), baseline, StringComparison.Ordinal))
            throw new IOException(Localizer.Get(StringKeys.DesignerSaveDiskConflict, path));

        return (bytes, reader.CurrentEncoding);
    }
}
