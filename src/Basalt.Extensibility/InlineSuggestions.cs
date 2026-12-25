namespace Basalt.Extensibility;

/// <summary>
/// What a suggestion offers to write for you.
/// </summary>
/// <param name="Text">
/// The text as it would be inserted, which may run over several lines.
/// </param>
/// <param name="Position">Where in the document it belongs.</param>
public sealed record InlineSuggestion(string Text, int Position)
{
    /// <summary>The first line, which is where a word is taken from.</summary>
    /// <remarks>
    /// The editor draws every line of a suggestion, moving the code below
    /// down by as many lines as it has, as writing it would.
    /// </remarks>
    public string FirstLine =>
        Text.Replace("\r\n", "\n").Split('\n')[0];

    /// <summary>
    /// The first word, for accepting a suggestion a piece at a time.
    /// </summary>
    /// <remarks>
    /// A suggestion is often right at the start and wrong further along, and
    /// taking the first word is how someone keeps the useful part without
    /// deleting the rest afterwards.
    /// </remarks>
    public string FirstWord
    {
        get
        {
            var line = FirstLine;
            var at = 0;

            // Past any leading space, then to the end of the word: a
            // suggestion beginning with a space would otherwise accept as
            // nothing at all and look broken.
            while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
            while (at < line.Length && !char.IsWhiteSpace(line[at])) at++;

            return line.Substring(0, at);
        }
    }
}

/// <summary>
/// Something that suggests what to write next.
/// </summary>
/// <remarks>
/// An interface rather than a Copilot client directly, because the editor
/// should not know which service answered — and because a provider that
/// returns a fixed answer is the only way to test the editor's half without a
/// network and an account.
/// </remarks>
public interface IInlineSuggestionProvider
{
    /// <summary>Whether this provider is able to answer at all.</summary>
    /// <remarks>
    /// Asked before the request, so an editor with no provider signed in does
    /// not pay for a round trip that can only fail.
    /// </remarks>
    bool IsAvailable { get; }

    /// <summary>
    /// What might come next at this position, or null.
    /// </summary>
    /// <param name="filePath">Which file, so the provider can see its kind.</param>
    /// <param name="text">The document as it stands.</param>
    /// <param name="position">Where the caret is.</param>
    Task<InlineSuggestion?> SuggestAsync(
        string filePath, string text, int position, CancellationToken ct = default);

    /// <summary>
    /// Every alternative for this position, best first; empty when there is
    /// none. A provider that knows only one answer need not implement it.
    /// </summary>
    async Task<IReadOnlyList<InlineSuggestion>> SuggestAlternativesAsync(
        string filePath, string text, int position, CancellationToken ct = default) =>
        await SuggestAsync(filePath, text, position, ct).ConfigureAwait(false) is { } only ? [only] : [];

    /// <summary>A suggestion of this provider came on screen. Some services ask to be told.</summary>
    void Shown(InlineSuggestion suggestion) { }

    /// <summary>
    /// The user took the first <paramref name="acceptedLength"/> characters of
    /// a suggestion, counted from its start and including what was taken before.
    /// </summary>
    void Accepted(InlineSuggestion suggestion, int acceptedLength) { }
}
