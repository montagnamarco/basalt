using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Basalt.Workspace.Refactoring;

namespace Basalt.Shell.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>Builds the active file's cleanup preview using the current editor settings.</summary>
    public Task<RefactoringPreview> PreviewCodeCleanupAsync(
        string filePath, string originalText, CancellationToken ct = default)
    {
        var settings = CodeStyleCatalog.Snapshot(_codeStyleSettings);
        var formattingService = _formattingService.ForFile(filePath);

        return _languageService.PreviewCodeCleanupAsync(
            filePath, originalText, formattingService, settings, ct);
    }
}
