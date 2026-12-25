namespace Basalt.Workspace.Ai.Markdown;

/// <summary>
/// What an assistant's reply says, as plain data: the panel draws it and the
/// tests read it, neither needs the other.
/// </summary>
public sealed record MarkdownDocument(IReadOnlyList<MarkdownBlockNode> Blocks);

/// <summary>A block of a reply. <see cref="Source"/> is the text it was read from, set on the top-level blocks.</summary>
public abstract record MarkdownBlockNode
{
    /// <summary>
    /// The lines this block came from. A streamed reply is parsed again with every
    /// delta; a block whose source did not change keeps the control that draws it.
    /// </summary>
    public string Source { get; init; } = "";
}

public sealed record MarkdownHeading(int Level, IReadOnlyList<MarkdownInlineNode> Inlines) : MarkdownBlockNode;

public sealed record MarkdownParagraph(IReadOnlyList<MarkdownInlineNode> Inlines) : MarkdownBlockNode;

/// <param name="Language">The word after the opening fence, lower-cased; empty when there is none.</param>
/// <param name="IsClosed">False while the closing fence has not arrived, which is the normal state of a streamed block.</param>
public sealed record MarkdownCodeBlock(string Language, string Code, bool IsClosed) : MarkdownBlockNode;

public sealed record MarkdownQuote(IReadOnlyList<MarkdownBlockNode> Blocks) : MarkdownBlockNode;

public sealed record MarkdownRule : MarkdownBlockNode;

/// <param name="Start">The number the first item of an ordered list carries.</param>
public sealed record MarkdownList(bool IsOrdered, int Start, IReadOnlyList<MarkdownListItem> Items) : MarkdownBlockNode;

/// <param name="IsChecked">Null for an ordinary item, otherwise the state of a task-list box.</param>
public sealed record MarkdownListItem(bool? IsChecked, IReadOnlyList<MarkdownBlockNode> Blocks);

public enum MarkdownAlignment { None, Left, Center, Right }

public sealed record MarkdownTable(
    IReadOnlyList<MarkdownAlignment> Alignments,
    IReadOnlyList<IReadOnlyList<MarkdownInlineNode>> Header,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInlineNode>>> Rows) : MarkdownBlockNode;

/// <summary>A run of text within a paragraph, heading, list item or table cell.</summary>
public abstract record MarkdownInlineNode;

public sealed record MarkdownText(string Text) : MarkdownInlineNode;

public sealed record MarkdownCode(string Text) : MarkdownInlineNode;

public sealed record MarkdownLineBreak(bool IsHard) : MarkdownInlineNode;

public enum MarkdownEmphasisKind { Italic, Bold, Strike }

public sealed record MarkdownEmphasis(MarkdownEmphasisKind Kind, IReadOnlyList<MarkdownInlineNode> Children) : MarkdownInlineNode;

/// <param name="IsImage">
/// True for <c>![alt](url)</c>. Nothing is ever fetched: an image is shown as its alt text, as a link.
/// </param>
public sealed record MarkdownLink(string Url, IReadOnlyList<MarkdownInlineNode> Children, bool IsImage = false) : MarkdownInlineNode;
