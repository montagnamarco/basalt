using Basalt.Core.Settings;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace.CodeStyle;

/// <summary>
/// Brings the .editorconfig files that MSBuild handed to Roslyn up to date with the disk.
///
/// MSBuildWorkspace reads the files once, when the solution loads. The formatter and the page
/// read them from the disk each time, so without this the analyzers, the quick actions and Sort
/// Imports kept the copy of the load until the solution was reopened, and disagreed with the
/// formatter in between.
/// </summary>
public static class EditorConfigDocuments
{
    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// The solution with every project's .editorconfig documents as the disk has them now: changed
    /// text replaced, deleted files removed, new files added. The same instance when nothing differs.
    /// </summary>
    public static async Task<Solution> RefreshAsync(Solution solution, CancellationToken ct = default)
    {
        var contents = new Dictionary<string, string?>(PathComparer);

        foreach (var project in solution.Projects)
        {
            var onDisk = FilesFor(project, contents);

            foreach (var document in project.AnalyzerConfigDocuments.Where(IsEditorConfig))
            {
                var path = document.FilePath!;

                if (!onDisk.TryGetValue(path, out var text))
                {
                    solution = solution.RemoveAnalyzerConfigDocument(document.Id);
                    continue;
                }

                var current = (await document.GetTextAsync(ct).ConfigureAwait(false)).ToString();

                if (!string.Equals(current, text, StringComparison.Ordinal))
                    solution = solution.WithAnalyzerConfigDocumentText(document.Id, SourceText.From(text));

                onDisk.Remove(path);
            }

            // What is left on disk is a file the project has no document for yet.
            foreach (var (path, text) in onDisk)
            {
                solution = solution.AddAnalyzerConfigDocument(
                    DocumentId.CreateNewId(project.Id), ".editorconfig", SourceText.From(text), filePath: path);
            }
        }

        return solution;
    }

    private static bool IsEditorConfig(AnalyzerConfigDocument document) =>
        document.FilePath is { } path
        && string.Equals(Path.GetFileName(path), ".editorconfig", StringComparison.OrdinalIgnoreCase);

    /// <summary>The .editorconfig files that apply to a project's folder and to the folders of its documents.</summary>
    private static Dictionary<string, string> FilesFor(Project project, Dictionary<string, string?> contents)
    {
        var directories = new HashSet<string>(PathComparer);

        if (project.FilePath is { Length: > 0 } projectPath)
            directories.Add(Path.GetDirectoryName(Path.GetFullPath(projectPath))!);

        foreach (var document in project.Documents)
        {
            if (document.FilePath is { Length: > 0 } documentPath && Path.IsPathRooted(documentPath))
                directories.Add(Path.GetDirectoryName(Path.GetFullPath(documentPath))!);
        }

        var files = new Dictionary<string, string>(PathComparer);

        foreach (var directory in directories)
        {
            foreach (var path in FilesAbove(directory, contents)) files[path] = contents[path]!;
        }

        return files;
    }

    /// <summary>The .editorconfig files from a folder upwards, ending at the first that says "root = true".</summary>
    private static IEnumerable<string> FilesAbove(string directory, Dictionary<string, string?> contents)
    {
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            var path = Path.Combine(current, ".editorconfig");

            if (!contents.TryGetValue(path, out var text)) contents[path] = text = TryRead(path);

            if (text is null) continue;

            yield return path;

            if (string.Equals(EditorConfigText.ValueIn(text, "", "root"), "true", StringComparison.OrdinalIgnoreCase))
                yield break;
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file being written right now is read again when its last write is announced.
            return null;
        }
    }
}
