using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;

namespace Basalt.Shell.ViewModels;

/// <summary>
/// The user's code style from Settings, handed to what formats and analyses: the formatter, the
/// style analyzers of the language service and the file rules a save applies.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>A copy of the settings the code style is read from; the window edits the original.</summary>
    private IdeSettings _codeStyleSettings = new();

    /// <summary>
    /// Passes the code style on. Called when the window opens and whenever Settings change; it does
    /// nothing visible unless the code style itself did.
    /// </summary>
    public void ApplyCodeStyle(IdeSettings settings)
    {
        _codeStyleSettings = CodeStyleCatalog.Snapshot(settings);
        _formattingService.CodeStyleDefaults = _codeStyleSettings;

        _ = PushCodeStyleAsync(_codeStyleSettings);
    }

    /// <summary>Counts the style changes that started a check; a check reports only while its number is the latest.</summary>
    private int _codeStyleGeneration;

    /// <summary>Stops the check of the previous style change, which nobody reads any more.</summary>
    private CancellationTokenSource? _codeStyleCheck;

    /// <summary>
    /// Checks the open files again once the style rules changed, in Settings or in an .editorconfig on
    /// disk: their problems and underlines described the old rules until the next edit. The language
    /// service announces from a pool thread, so this runs on the interface thread, where the lists live;
    /// the analysis itself is the same background work every check does.
    /// </summary>
    /// <remarks>
    /// Arrowing a severity combo announces several changes within a second. Each one cancels the check
    /// of the one before and bumps the generation, so a check that was already past its last await cannot
    /// report the old rules after the newer check did: the older one is the slower when it was the first
    /// to build the compilation.
    /// </remarks>
    private void CheckOpenDocumentsAgainForCodeStyle()
    {
        if (_loadingSolution) return;

        _codeStyleCheck?.Cancel();
        _codeStyleCheck?.Dispose();
        _codeStyleCheck = new CancellationTokenSource();
        _codeStyleGeneration++;

        _ = CheckDocumentsForCodeStyleAsync(OpenDocuments.ToList(), _codeStyleCheck.Token);
    }

    private async Task CheckDocumentsForCodeStyleAsync(
        IReadOnlyList<EditorDocumentViewModel> documents, CancellationToken cancellation)
    {
        foreach (var document in documents)
        {
            if (cancellation.IsCancellationRequested) return;

            try
            {
                await RefreshDiagnosticsAsync(document, cancellation).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // A newer style change took over.
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Started without anyone waiting for it: a failure is reported, never thrown.
                AppendOutput($"[diagnostics] {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Lets a test hold a check between computing its diagnostics and reporting them, which is how a
    /// slow check that finishes after a newer one is made to happen on purpose.
    /// </summary>
    internal Func<EditorDocumentViewModel, Task>? DiagnosticsComputedForTests { get; set; }

    private async Task PushCodeStyleAsync(IdeSettings settings)
    {
        try
        {
            await _languageService.ApplyCodeStyleAsync(settings).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The language service was disposed while the window closed.
        }
    }

    /// <summary>The formatting of the active document: its .editorconfig decides before the user's defaults.</summary>
    private IFormattingService ActiveFormatting => _formattingService.ForFile(ActiveDocument?.FilePath);

    /// <summary>
    /// Applies line endings, trailing whitespace and the final newline as the style wants them
    /// saved. Like formatting, the result is dropped if the user typed while it was computed.
    /// </summary>
    private async Task ApplySaveRulesAsync(EditorDocumentViewModel document)
    {
        var input = document.Text;
        var filePath = document.FilePath;
        var settings = _codeStyleSettings;

        var result = await Task.Run(() =>
            SaveTextRules.Apply(input, EffectiveCodeStyle.Resolve(filePath, settings), filePath))
            .ConfigureAwait(true);

        if (string.Equals(result, input, StringComparison.Ordinal)) return;
        if (!string.Equals(document.Text, input, StringComparison.Ordinal)) return;

        document.Text = result;
    }
}
