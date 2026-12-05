using System.Collections.ObjectModel;
using Basalt.Core.Localization;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Basalt.Workspace.Refactoring;

namespace Basalt.Shell.Controls;

/// <summary>Reviews a fixed set of buffer and disk snapshots before applying an editor action.</summary>
internal sealed class EditorSmartTagTransaction
{
    private sealed record Snapshot(FileChangePreview Change, EditorDocumentViewModel? Document,
        string? DocumentPath, string? DiskText, bool WasModified);

    private readonly ObservableCollection<EditorDocumentViewModel> _documents;
    private readonly IReadOnlyList<Snapshot> _snapshots;
    private readonly PathMatcher? _matcher;
    private readonly IReadOnlyDictionary<string, string>? _physicalPaths;

    private EditorSmartTagTransaction(ObservableCollection<EditorDocumentViewModel> documents,
        IReadOnlyList<Snapshot> snapshots, PathMatcher? matcher, IReadOnlyDictionary<string, string>? physicalPaths)
    {
        _documents = documents;
        _snapshots = snapshots;
        _matcher = matcher;
        _physicalPaths = physicalPaths;
    }

    internal static async Task<EditorSmartTagTransaction> CaptureAsync(RefactoringPreview preview,
        ObservableCollection<EditorDocumentViewModel> documents, PathMatcher? matcher = null)
    {
        var openDocuments = documents.Select(document => (Document: document, Path: document.FilePath)).ToArray();
        IReadOnlyDictionary<string, string>? physicalPaths = null;
        if (matcher is null)
        {
            var paths = preview.Changes.Select(change => change.FilePath)
                .Concat(openDocuments.Select(open => open.Path))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            physicalPaths = await Task.Run(() => ResolvePaths(paths));
            if (documents.Count != openDocuments.Length || openDocuments.Any(open =>
                !documents.Contains(open.Document) || open.Document.FilePath != open.Path))
                throw Changed();
        }

        var buffers = preview.Changes
            .Select(change => (Change: change, Document: Find(documents, change.FilePath, matcher, physicalPaths)))
            .ToArray();
        var snapshots = new List<Snapshot>();
        foreach (var (change, document) in buffers)
        {
            if (document is not null && document.Text != change.OriginalText)
            {
                throw Changed();
            }

            var modified = document?.IsModified == true;
            var disk = await ReadDiskAsync(change.FilePath);
            if (document is null && (disk ?? "") != change.OriginalText)
            {
                throw Changed();
            }

            snapshots.Add(new Snapshot(change, document, document?.FilePath, disk, modified));
        }

        var transaction = new EditorSmartTagTransaction(documents, snapshots, matcher, physicalPaths);
        transaction.ValidateBuffers();
        return transaction;
    }

    internal async Task ApplyAsync(Func<bool>? canApply = null)
    {
        foreach (var snapshot in _snapshots)
        {
            if (await ReadDiskAsync(snapshot.Change.FilePath) != snapshot.DiskText)
            {
                throw Changed();
            }
        }

        await ValidatePhysicalPathsAsync();
        if (canApply?.Invoke() == false)
        {
            throw Changed();
        }
        ValidateBuffers();
        var applied = new List<(Snapshot Snapshot, EditorDocumentViewModel Document, bool Created)>();
        try
        {
            foreach (var snapshot in _snapshots)
            {
                var document = snapshot.Document ?? new EditorDocumentViewModel(snapshot.Change.FilePath, snapshot.Change.OriginalText)
                {
                    HasDiskBaseline = snapshot.DiskText is not null,
                };
                applied.Add((snapshot, document, snapshot.Document is null));
                if (snapshot.Document is null)
                {
                    document.StageInitialHistory(snapshot.Change.OriginalText, snapshot.Change.NewText);
                    _documents.Add(document);
                }

                document.Text = snapshot.Change.NewText;
                ValidateBuffers(applied);
            }

            foreach (var (_, document, created) in applied)
            {
                if (created) document.ConfirmInitialHistory();
            }
        }
        catch (Exception failure)
        {
            var rollbackFailures = new List<Exception>();
            foreach (var (snapshot, document, created) in applied.AsEnumerable().Reverse())
            {
                if (created) document.InvalidateInitialHistory();

                // An observer can make another edit while notified. Never roll
                // that newer edit back just because this transaction failed.
                if (!IsCapturedDocument(snapshot, document)
                    || document.Text != snapshot.Change.NewText && (!created || document.Text != snapshot.Change.OriginalText))
                {
                    continue;
                }

                try
                {
                    if (created)
                    {
                        _documents.Remove(document);
                    }
                    else
                    {
                        try
                        {
                            document.Text = snapshot.Change.OriginalText;
                        }
                        finally
                        {
                            if (document.Text == snapshot.Change.OriginalText)
                            {
                                document.IsModified = snapshot.WasModified;
                            }
                        }
                    }
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }
            }

            if (rollbackFailures.Count > 0)
            {
                throw new AggregateException(new[] { failure }.Concat(rollbackFailures));
            }

            throw;
        }
    }

    private bool IsCapturedDocument(Snapshot snapshot, EditorDocumentViewModel document)
    {
        var expectedPath = snapshot.DocumentPath ?? snapshot.Change.FilePath;
        if (!_documents.Contains(document) || document.FilePath != expectedPath)
            return false;

        if (_matcher is not null)
            return _matcher.Same(document.FilePath, snapshot.Change.FilePath);

        return _physicalPaths is not null
            && _physicalPaths.TryGetValue(document.FilePath, out var documentPath)
            && _physicalPaths.TryGetValue(snapshot.Change.FilePath, out var changePath)
            && string.Equals(documentPath, changePath, StringComparison.Ordinal);
    }

    private void ValidateBuffers(IReadOnlyList<(Snapshot Snapshot, EditorDocumentViewModel Document, bool Created)>? applied = null)
    {
        foreach (var snapshot in _snapshots)
        {
            var written = applied?.FirstOrDefault(entry => ReferenceEquals(entry.Snapshot, snapshot));
            var expectedDocument = written?.Document ?? snapshot.Document;
            var expectedText = written?.Document is not null ? snapshot.Change.NewText : snapshot.Change.OriginalText;
            var current = Find(_documents, snapshot.Change.FilePath, _matcher, _physicalPaths);
            if (!ReferenceEquals(current, expectedDocument) || current is not null && current.Text != expectedText)
            {
                throw Changed();
            }
        }
    }

    private static EditorDocumentViewModel? Find(IEnumerable<EditorDocumentViewModel> documents, string path,
        PathMatcher? matcher, IReadOnlyDictionary<string, string>? physicalPaths)
    {
        if (matcher is not null)
            return documents.FirstOrDefault(document => matcher.Same(document.FilePath, path));

        if (physicalPaths is null || !physicalPaths.TryGetValue(path, out var physicalPath))
            throw Changed();

        EditorDocumentViewModel? found = null;
        foreach (var document in documents)
        {
            if (!physicalPaths.TryGetValue(document.FilePath, out var documentPath))
                throw Changed();

            if (!string.Equals(documentPath, physicalPath, StringComparison.Ordinal))
                continue;

            if (found is not null)
                throw Changed();

            found = document;
        }

        return found;
    }

    private async Task ValidatePhysicalPathsAsync()
    {
        if (_physicalPaths is null)
            return;

        var current = await Task.Run(() => ResolvePaths(_physicalPaths.Keys));
        if (_physicalPaths.Any(path => current[path.Key] != path.Value))
            throw Changed();
    }

    private static IReadOnlyDictionary<string, string> ResolvePaths(IEnumerable<string> paths)
    {
        try
        {
            return paths.ToDictionary(path => path, PathIdentity.Canonical, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw Changed();
        }
    }

    private static Task<string?> ReadDiskAsync(string path) => Task.Run(async () =>
        File.Exists(path) ? await File.ReadAllTextAsync(path) : null);

    private static InvalidOperationException Changed() => new(Localizer.Get(StringKeys.EditorSmartTagsChanged));
}
