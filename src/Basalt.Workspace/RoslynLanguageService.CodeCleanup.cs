using Basalt.Core.Localization;
using Basalt.Core.Model;
using Basalt.Core.Services;
using Basalt.Core.Settings;
using Basalt.Workspace.CodeStyle;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace;

/// <summary>Previews a full cleanup of one native Visual Basic document.</summary>
public sealed partial class RoslynLanguageService
{
    /// <summary>
    /// Cleans up imports and applies the file's formatting and save rules to a captured text snapshot.
    /// </summary>
    public async Task<Refactoring.RefactoringPreview> PreviewCodeCleanupAsync(
        string filePath,
        string originalText,
        IFormattingService formattingService,
        IdeSettings settings,
        CancellationToken ct = default)
    {
        var title = Localizer.Get(StringKeys.CodeCleanupTitle);

        if (!string.Equals(Path.GetExtension(filePath), ".vb", StringComparison.OrdinalIgnoreCase))
        {
            return Refactoring.RefactoringPreview.Refused(
                title, Localizer.Get(StringKeys.CodeCleanupUnavailable));
        }

        var currentSolution = Current;

        if (currentSolution is null)
        {
            return Refactoring.RefactoringPreview.Refused(
                title, Localizer.Get(StringKeys.CodeCleanupNoSolution));
        }

        var document = currentSolution.Projects
            .Where(project => project.Language == LanguageNames.VisualBasic)
            .SelectMany(project => project.Documents)
            .FirstOrDefault(candidate => string.Equals(
                candidate.FilePath, filePath, StringComparison.Ordinal));

        if (document is null)
        {
            return Refactoring.RefactoringPreview.Refused(
                title, Localizer.Get(StringKeys.CodeCleanupFileUnavailable));
        }

        ct.ThrowIfCancellationRequested();

        var snapshotSolution = currentSolution.WithDocumentText(
            document.Id, SourceText.From(originalText));
        var importsPreview = await new Refactoring.ImportsRefactoring(snapshotSolution)
            .PreviewAsync(filePath, ct)
            .ConfigureAwait(false);

        var importsText = importsPreview.CanApply
            ? importsPreview.Changes[0].NewText
            : originalText;

        var formatted = await formattingService
            .FormatAsync(importsText, SourceLanguage.VisualBasic, ct)
            .ConfigureAwait(false);

        var style = EffectiveCodeStyle.Resolve(filePath, settings);
        var updatedText = SaveTextRules.Apply(formatted.Text, style, filePath);

        if (string.Equals(updatedText, originalText, StringComparison.Ordinal))
        {
            return Refactoring.RefactoringPreview.Refused(
                title, Localizer.Get(StringKeys.CodeCleanupUnchanged));
        }

        return new Refactoring.RefactoringPreview(
            title,
            [new Refactoring.FileChangePreview(filePath, originalText, updatedText)]);
    }
}
