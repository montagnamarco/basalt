using Basalt.Core.Model;
using Basalt.Core.Services;

namespace Basalt.Workspace;

/// <summary>
/// A <see cref="RoslynFormattingService"/> that formats as one particular file should be formatted:
/// the .editorconfig files above it decide the indentation before the user's defaults do.
/// </summary>
/// <remarks>
/// A wrapper rather than a path parameter on every method: the interface is shared with the
/// language server and with languages that have no .editorconfig, and the shell already holds the
/// path of the document it is formatting.
/// </remarks>
internal sealed class FileFormatting(RoslynFormattingService service, string? filePath) : IFormattingService
{
    public Task<FormattingResult> FormatAsync(string text, SourceLanguage language, CancellationToken ct = default) =>
        service.RunAsync(text, language, span: null, filePath, ct);

    public Task<FormattingResult> FormatRangeAsync(
        string text, SourceLanguage language, int start, int length, CancellationToken ct = default) =>
        service.FormatRangeAsync(text, language, start, length, filePath, ct);

    public Task<TypingFormattingResult> FormatLineAsync(
        string text, SourceLanguage language, int caret, CancellationToken ct = default) =>
        service.FormatLineAsync(text, language, caret, filePath, ct);

    public bool TriggersFormatting(char character, SourceLanguage language) =>
        service.TriggersFormatting(character, language);

    public Task<TypingFormattingResult> ApplyTypingConventionsAsync(
        string text, SourceLanguage language, int caret, CancellationToken ct = default) =>
        service.ApplyTypingConventionsAsync(text, language, caret, filePath, ct);

    public Task<TypingFormattingResult> CompleteLineAsync(
        string text, SourceLanguage language, int caret, CancellationToken ct = default) =>
        service.CompleteLineAsync(text, language, caret, filePath, ct);

    public Task<int> GetIndentationAsync(
        string text, SourceLanguage language, int position, CancellationToken ct = default) =>
        service.GetIndentationAsync(text, language, position, filePath, ct);

    public bool CompletesWord(char character, SourceLanguage language) =>
        service.CompletesWord(character, language);
}
