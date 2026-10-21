using Basalt.Core.Model;
using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Basalt.Workspace;

/// <summary>The user's code style: Roslyn's style analyzers, run on the project's own files.</summary>
public sealed partial class RoslynLanguageService
{
    /// <summary>
    /// The user's code style as a global config (see <see cref="CodeStyleOverlay"/>). Kept so that a
    /// solution opened later gets it too.
    /// </summary>
    /// <remarks>
    /// Starts as the out-of-the-box style, every rule silent, not as nothing: without an overlay
    /// Roslyn's analyzers use their own defaults, several of which are visible suggestions, and a
    /// host that never reads Settings would underline code nobody asked it to judge.
    /// </remarks>
    private CodeStyleOverlay.Config _codeStyleConfig = CodeStyleOverlay.For(new IdeSettings());

    /// <summary>
    /// Makes the user's code style the default of every project, below the solution's own
    /// .editorconfig, so a rule the team wrote there still wins.
    /// </summary>
    /// <remarks>
    /// Settings pushes arrive on every change, a font size step included. Nothing happens unless the
    /// code style itself changed: announcing <see cref="CodeStyleChanged"/> would run the diagnostics
    /// of every open file again for a font. The window re-runs them when it hears it; the language
    /// service does not, because the open files' diagnostics are the window's to show.
    /// </remarks>
    public Task ApplyCodeStyleAsync(IdeSettings settings, CancellationToken ct = default)
    {
        // Numbered here, on the caller's thread, because the work below runs on pool threads that reach
        // the gate in any order: the last push must be the one that stays, not the one that got there last.
        var order = Interlocked.Increment(ref _codeStylePushes);

        return Task.Run(() => ApplyCodeStyleOffThreadAsync(settings, order, ct), ct);
    }

    /// <summary>The number of the latest push of the code style, in the order the callers made them.</summary>
    private int _codeStylePushes;

    /// <summary>The number of the push whose style is applied now.</summary>
    private int _appliedCodeStylePush;

    // Settings call from the interface thread, and an uncontended gate is taken without yielding:
    // without the Task.Run above, laying the overlay over every project would run right there.
    private async Task ApplyCodeStyleOffThreadAsync(IdeSettings settings, int order, CancellationToken ct)
    {
        var config = CodeStyleOverlay.For(settings);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A newer push already got through the gate: this one is the older style, and applying it
            // now would put the old rules back.
            if (order < _appliedCodeStylePush) return;

            _appliedCodeStylePush = order;

            if (config == _codeStyleConfig) return;

            _codeStyleConfig = config;
            await ApplyCodeStyleLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        CodeStyleChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Lays the overlay over the current solution. The caller holds the gate.</summary>
    private async Task ApplyCodeStyleLockedAsync()
    {
        if (Current is not { } solution) return;

        // In memory like the editors' text, and for the same reason: see _edited.
        _edited = await CodeStyleOverlay.ApplyAsync(solution, _codeStyleConfig).ConfigureAwait(false);
    }

    /// <summary>
    /// What the style rules say about a file, as the problems list shows it: only the rules the user
    /// or the solution raised above "refactoring only". Runs the analyzers, so off the interface thread.
    /// </summary>
    private async Task<IReadOnlyList<IdeDiagnostic>> StyleDiagnosticsAsync(Document document, CancellationToken ct)
    {
        if (!IsVisualBasicFile(document)) return [];

        try
        {
            if (!await CodeStyleAnalyzers.AnyRuleVisibleAsync(document, ct).ConfigureAwait(false)) return [];

            var found = await CodeStyleAnalyzers.AnalyzeAsync(document, null, ct).ConfigureAwait(false);

            return [.. found
                .Where(diagnostic => diagnostic.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Hidden)
                .Select(ToIdeDiagnostic)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A style analyzer that fails must not take the compiler's own errors down with it.
            return [];
        }
    }

    /// <summary>
    /// The style diagnostics covering a position, hidden ones too: a rule on "refactoring only" has no
    /// underline but still offers its fix at the caret. Only the caret's line is analysed.
    /// </summary>
    private static async Task<IReadOnlyList<RoslynDiagnostic>> StyleDiagnosticsAtAsync(
        Document document, int position, CancellationToken ct)
    {
        if (!IsVisualBasicFile(document)) return [];

        try
        {
            var text = await document.GetTextAsync(ct).ConfigureAwait(false);
            var line = text.Lines.GetLineFromPosition(Math.Clamp(position, 0, text.Length));
            var found = await CodeStyleAnalyzers.AnalyzeAsync(document, line.Span, ct).ConfigureAwait(false);

            return [.. found.Where(diagnostic =>
                diagnostic.Location.SourceSpan.Start <= position && position <= diagnostic.Location.SourceSpan.End
                && !IsQuietUnusedCode(diagnostic))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>
    /// A hidden unused-code finding. Offering "Remove redundant assignment" at every local that is
    /// merely declared would put a fix where the code shows no problem, so those rules offer their
    /// fix only once the user or the solution has raised them.
    /// </summary>
    private static bool IsQuietUnusedCode(RoslynDiagnostic diagnostic) =>
        diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Hidden
        && CodeStyleCatalog.In(CodeStyleGroup.UnusedCode).Any(option => option.DiagnosticIds.Contains(diagnostic.Id));

    private static bool IsVisualBasicFile(Document document) =>
        document.Project.Language == LanguageNames.VisualBasic
        && string.Equals(Path.GetExtension(document.FilePath), ".vb", StringComparison.OrdinalIgnoreCase);
}
