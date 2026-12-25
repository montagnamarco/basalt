namespace Basalt.Workspace.Ai.Markdown;

/// <summary>
/// Whether two pieces of a reply say the same. The records cannot tell: they
/// hold lists, which are only equal to themselves, and a reply is parsed into
/// new ones with every piece that arrives.
/// </summary>
public static class MarkdownComparison
{
    public static bool AreSame(MarkdownBlockNode first, MarkdownBlockNode second) => (first, second) switch
    {
        (MarkdownParagraph a, MarkdownParagraph b) => AreSame(a.Inlines, b.Inlines),
        (MarkdownHeading a, MarkdownHeading b) => a.Level == b.Level && AreSame(a.Inlines, b.Inlines),
        (MarkdownCodeBlock a, MarkdownCodeBlock b) =>
            a.Language == b.Language && a.Code == b.Code && a.IsClosed == b.IsClosed,
        (MarkdownQuote a, MarkdownQuote b) => AreSame(a.Blocks, b.Blocks, AreSame),
        (MarkdownRule, MarkdownRule) => true,
        (MarkdownList a, MarkdownList b) =>
            a.IsOrdered == b.IsOrdered && a.Start == b.Start && AreSame(a.Items, b.Items, AreSame),
        (MarkdownTable a, MarkdownTable b) =>
            a.Alignments.SequenceEqual(b.Alignments)
            && AreSame(a.Header, b.Header, AreSame)
            && AreSame(a.Rows, b.Rows, (left, right) => AreSame(left, right, AreSame)),
        _ => false
    };

    private static bool AreSame(MarkdownListItem first, MarkdownListItem second) =>
        first.IsChecked == second.IsChecked && AreSame(first.Blocks, second.Blocks, AreSame);

    private static bool AreSame(IReadOnlyList<MarkdownInlineNode> first, IReadOnlyList<MarkdownInlineNode> second) =>
        AreSame(first, second, AreSame);

    private static bool AreSame(MarkdownInlineNode first, MarkdownInlineNode second) => (first, second) switch
    {
        (MarkdownEmphasis a, MarkdownEmphasis b) => a.Kind == b.Kind && AreSame(a.Children, b.Children),
        (MarkdownLink a, MarkdownLink b) =>
            a.Url == b.Url && a.IsImage == b.IsImage && AreSame(a.Children, b.Children),
        _ => first == second
    };

    private static bool AreSame<T>(IReadOnlyList<T> first, IReadOnlyList<T> second, Func<T, T, bool> areSame)
    {
        if (first.Count != second.Count) return false;

        for (var index = 0; index < first.Count; index++)
            if (!areSame(first[index], second[index])) return false;

        return true;
    }
}
