using Basalt.Workspace;
using Microsoft.CodeAnalysis;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>Synchronizes the open buffers that a rename preview may need.</summary>
    internal async Task<(Func<bool> IsCurrent, IReadOnlyDictionary<string, string> Targets)?> SynchronizeRenameBuffersAsync(
        CancellationToken cancellationToken = default)
    {
        var solutionPath = SolutionPath;
        var configuration = Configuration;
        var projectGeneration = Volatile.Read(ref _projectEvaluationGeneration);
        var buffers = OpenDocuments
            .Where(document => !document.IsReadOnly)
            .Select(document => (Document: document, Path: document.FilePath, Text: document.Text))
            .ToArray();
        bool Current() => SolutionPath == solutionPath
            && Configuration == configuration
            && projectGeneration == Volatile.Read(ref _projectEvaluationGeneration)
            && OpenDocuments.Count(document => !document.IsReadOnly) == buffers.Length
            && buffers.All(buffer => OpenDocuments.Contains(buffer.Document)
                && buffer.Document.FilePath == buffer.Path
                && buffer.Document.Text == buffer.Text);

        await _languageServiceReloadGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (!Current())
                return null;

            var solution = _languageService.CurrentSolution;
            var bufferPaths = buffers.Select(buffer => buffer.Path).ToArray();
            var targets = await Task.Run(() => ResolveRenameBufferTargets(bufferPaths, solution), cancellationToken).ConfigureAwait(true);
            if (targets is null || !Current())
                return null;

            for (var index = 0; index < buffers.Length; index++)
            {
                var target = targets[index];
                var text = buffers[index].Text;
                await Task.Run(() => _languageService.UpdateDocumentAsync(target, text, cancellationToken), cancellationToken)
                    .ConfigureAwait(true);
                if (!Current())
                    return null;
            }

            var targetsByPath = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var index = 0; index < buffers.Length; index++)
                targetsByPath.Add(buffers[index].Path, targets[index]);

            return (Current, targetsByPath);
        }
        finally
        {
            _languageServiceReloadGate.Release();
        }
    }

    private static string[]? ResolveRenameBufferTargets(string[] bufferPaths, Solution? solution)
    {
        try
        {
            var workspacePaths = solution?.Projects
                .SelectMany(project => project.Documents)
                .Select(document => document.FilePath)
                .OfType<string>() ?? [];
            var workspaceByPhysicalPath = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in workspacePaths)
                workspaceByPhysicalPath.TryAdd(PathIdentity.Canonical(path), path);

            var seenPaths = new HashSet<string>(StringComparer.Ordinal);
            var targets = new string[bufferPaths.Length];
            for (var index = 0; index < bufferPaths.Length; index++)
            {
                var physicalPath = PathIdentity.Canonical(bufferPaths[index]);
                if (!seenPaths.Add(physicalPath))
                    return null;

                targets[index] = workspaceByPhysicalPath.GetValueOrDefault(physicalPath, bufferPaths[index]);
            }

            return targets;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
