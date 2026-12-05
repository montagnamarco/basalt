using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string? FindWinFormsFormPath(string path)
    {
        if (!path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
            return null;

        path = PathIdentity.Canonical(path);
        string formPath;
        if (path.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase))
        {
            formPath = path[..^".Designer.vb".Length];
        }
        else if (path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
        {
            formPath = path[..^".vb".Length];
        }
        else if (path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
        {
            formPath = path[..^".resx".Length];
        }
        else
        {
            return null;
        }

        // Prefer an exact form name before interpreting the last part of a
        // resource file name as a culture, as in MainForm.it.resx.
        if (HasWinFormsPair(formPath)) return formPath;
        if (!path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase)) return null;

        var cultureSuffix = Path.GetExtension(formPath);
        if (cultureSuffix.Length == 0) return null;

        var neutralFormPath = formPath[..^cultureSuffix.Length];
        return SolutionExplorerViewModel.IsResourceCompanion(path, neutralFormPath)
            && HasWinFormsPair(neutralFormPath) ? neutralFormPath : null;
    }

    private IEnumerable<EditorDocumentViewModel> ModifiedWinFormsCompanions(EditorDocumentViewModel document)
    {
        if (FindWinFormsFormPath(document.FilePath) is not { } formPath) return [];

        var siblings = new[] { ".vb", ".Designer.vb", ".resx" }
            .Select(extension => PathIdentity.Canonical(formPath + extension))
            .ToHashSet(PathIdentity.Comparer);
        var initiatingPath = PathIdentity.Canonical(document.FilePath);
        return OpenDocuments.Where(item =>
        {
            if (!item.IsModified) return false;

            var path = PathIdentity.Canonical(item.FilePath);
            if (PathIdentity.Comparer.Equals(path, initiatingPath)) return false;

            return siblings.Contains(path)
                || SolutionExplorerViewModel.IsResourceCompanion(path, formPath)
                    && PathIdentity.Comparer.Equals(FindWinFormsFormPath(path), formPath);
        });
    }

    private void CheckWinFormsSaveDestinations(EditorDocumentViewModel document)
    {
        foreach (var companion in ModifiedWinFormsCompanions(document))
        {
            var path = companion.FilePath;
            if (companion.IsReadOnly || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0))
            {
                throw new UnauthorizedAccessException(Localizer.Get(StringKeys.WinFormsSaveReadOnly, path));
            }
        }
    }

    private bool HasFormCompanion(string path) => File.Exists(path)
        || OpenDocuments.Any(document => PathIdentity.Same(document.FilePath, path));

    private bool HasWinFormsPair(string path) =>
        HasFormCompanion(path + ".vb") && HasFormCompanion(path + ".Designer.vb");
}
