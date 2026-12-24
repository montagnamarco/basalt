using Basalt.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Mcp.Workspace;

/// <summary>Where the user is in the editor.</summary>
/// <param name="ActiveFile">Full path of the file in front, or null when none is.</param>
/// <param name="SelectedText">What is selected in it; empty when nothing is.</param>
internal sealed record EditorState(
    string? ActiveFile, int CaretLine, int CaretColumn,
    string SelectedText, int SelectionStartLine, int SelectionEndLine,
    IReadOnlyList<string> OpenFiles, IReadOnlyList<string> UnsavedFiles);

/// <summary>
/// The IDE the server runs inside, when it does.
///
/// Its open editors are then the truth instead of the files, and every change
/// is shown to the user before and after, to accept or refuse file by file.
/// </summary>
internal interface IEditorHost
{
    Task<IReadOnlyDictionary<string, string>> SnapshotBuffersAsync(CancellationToken ct);

    Task<EditorState> GetStateAsync(CancellationToken ct);

    /// <summary>Opens a file and puts the caret in it.</summary>
    Task ShowAsync(string fullPath, int line, int column, CancellationToken ct);

    /// <summary>
    /// Shows the change and waits until every file of it is decided. Returns
    /// with each file accepted, rejected or failed.
    /// </summary>
    Task ReviewAsync(AiChangeSet changes, CancellationToken ct);
}

/// <summary>The running IDE's own services, shared so that both see one solution.</summary>
internal sealed record EditorServices(
    IEditorHost Editor,
    string SolutionPath,
    RoslynLanguageService Roslyn,
    Basalt.Extensibility.LanguageRegistry Languages,
    WindowsDesktopCompatibilitySession Compatibility,
    BuildGate BuildGate);
