using System.Diagnostics;
using Basalt.Workspace.Ai.Markdown;

namespace Basalt.Tests;

/// <summary>The Markdown model an assistant's reply is read into.</summary>
public sealed class MarkdownParserTests
{
    private static IReadOnlyList<MarkdownBlockNode> Blocks(string text) => MarkdownParser.Parse(text).Blocks;

    private static string Plain(IEnumerable<MarkdownInlineNode> nodes) => string.Concat(nodes.Select(node => node switch
    {
        MarkdownText text => text.Text,
        MarkdownCode code => code.Text,
        MarkdownEmphasis emphasis => Plain(emphasis.Children),
        MarkdownLink link => Plain(link.Children),
        MarkdownLineBreak => "\n",
        _ => ""
    }));

    [Fact]
    public void ReadsHeadingsWithTheirLevelAndDropsTheClosingHashes()
    {
        var blocks = Blocks("# Title ##\n###### Small\n####### Seven\nC#");

        Assert.Equal(1, Assert.IsType<MarkdownHeading>(blocks[0]).Level);
        Assert.Equal("Title", Plain(((MarkdownHeading)blocks[0]).Inlines));
        Assert.Equal(6, Assert.IsType<MarkdownHeading>(blocks[1]).Level);

        // Seven hashes is not a heading, and a trailing # that belongs to a word stays.
        Assert.IsType<MarkdownParagraph>(blocks[2]);
        Assert.Contains("C#", Plain(((MarkdownParagraph)blocks[2]).Inlines));
    }

    [Fact]
    public void ReadsNestedBulletAndOrderedListsWithTasks()
    {
        var blocks = Blocks("1. First\n   - inner a\n   - inner b\n2. Second\n\n- [x] done\n- [ ] todo");

        var ordered = Assert.IsType<MarkdownList>(blocks[0]);

        Assert.True(ordered.IsOrdered);
        Assert.Equal(2, ordered.Items.Count);

        var inner = Assert.IsType<MarkdownList>(ordered.Items[0].Blocks[1]);

        Assert.Equal(["inner a", "inner b"], inner.Items.Select(item => Plain(((MarkdownParagraph)item.Blocks[0]).Inlines)));

        var tasks = Assert.IsType<MarkdownList>(blocks[1]);

        Assert.Equal([true, false], tasks.Items.Select(item => item.IsChecked));
    }

    [Fact]
    public void ReadsAListIndentedByTwoSpacesUnderAnOrderedItem()
    {
        var list = Assert.IsType<MarkdownList>(Blocks("1. Step\n  - detail\n2. Next")[0]);

        Assert.Equal(2, list.Items.Count);
        Assert.IsType<MarkdownList>(list.Items[0].Blocks[1]);
    }

    [Fact]
    public void ReadsATableWithAlignmentAndEscapedPipes()
    {
        var table = Assert.IsType<MarkdownTable>(Blocks("| A | B |\n|:--|--:|\n| 1 | x \\| y |\n| 2 |")[0]);

        Assert.Equal([MarkdownAlignment.Left, MarkdownAlignment.Right], table.Alignments);
        Assert.Equal("x | y", Plain(table.Rows[0][1]));
        Assert.Equal("", Plain(table.Rows[1][1]));
    }

    [Fact]
    public void ReadsQuotesRulesAndQuotesInsideQuotes()
    {
        var blocks = Blocks("> outer\n> > inner\n\n---\ntext");

        var quote = Assert.IsType<MarkdownQuote>(blocks[0]);

        Assert.IsType<MarkdownQuote>(quote.Blocks[^1]);
        Assert.IsType<MarkdownRule>(blocks[1]);
        Assert.IsType<MarkdownParagraph>(blocks[2]);
    }

    [Fact]
    public void ReadsAnUnclosedFenceAsAnOpenBlockAndDropsTheClosingFenceBeingTyped()
    {
        var open = Assert.IsType<MarkdownCodeBlock>(Blocks("```VB\nDim x = 1\n``")[0]);

        Assert.Equal("vb", open.Language);
        Assert.Equal("Dim x = 1", open.Code);
        Assert.False(open.IsClosed);

        var closed = Assert.IsType<MarkdownCodeBlock>(Blocks("~~~\na\n~~~")[0]);

        Assert.True(closed.IsClosed);
        Assert.Equal("", closed.Language);
    }

    [Fact]
    public void KeepsACodeFenceInsideAListItemWhateverItsIndentation()
    {
        var list = Assert.IsType<MarkdownList>(Blocks("- Do:\n  ```vb\nDim x\n\nEnd\n  ```\n- Next")[0]);

        var code = Assert.IsType<MarkdownCodeBlock>(list.Items[0].Blocks[1]);

        Assert.Contains("End", code.Code);
        Assert.Equal(2, list.Items.Count);
    }

    [Fact]
    public void ReadsEmphasisCodeStrikeAndLeavesSnakeCaseAlone()
    {
        var inlines = ((MarkdownParagraph)Blocks("**bold** *it* ~~gone~~ `code` snake_case_name 2*3*4")[0]).Inlines;

        Assert.Contains(inlines, node => node is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Bold });
        Assert.Contains(inlines, node => node is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Italic });
        Assert.Contains(inlines, node => node is MarkdownEmphasis { Kind: MarkdownEmphasisKind.Strike });
        Assert.Contains(inlines, node => node is MarkdownCode { Text: "code" });
        Assert.Contains("snake_case_name", Plain(inlines));
    }

    [Fact]
    public void ReadsLinksBareUrlsAndImagesAsLinksWithoutFetchingAnything()
    {
        var inlines = ((MarkdownParagraph)Blocks("[a](https://x.io/p) see https://y.io/z. and ![logo](https://z.io/i.png) <https://w.io>")[0]).Inlines;
        var links = inlines.OfType<MarkdownLink>().ToList();

        Assert.Equal(["https://x.io/p", "https://y.io/z", "https://z.io/i.png", "https://w.io"], links.Select(link => link.Url));
        Assert.True(links[2].IsImage);
        Assert.Equal("logo", Plain(links[2].Children));
    }

    [Fact]
    public void TurnsUnmatchedDelimitersBackIntoText()
    {
        Assert.Equal("**open and [bracket and `tick", Plain(((MarkdownParagraph)Blocks("**open and [bracket and `tick")[0]).Inlines));
    }

    [Theory]
    [InlineData("https://a.io/x", MarkdownLinkKind.Web, "https://a.io/x", 0)]
    [InlineData("javascript:alert(1)", MarkdownLinkKind.Ignored, "", 0)]
    [InlineData("data:text/html,x", MarkdownLinkKind.Ignored, "", 0)]
    [InlineData("vscode://file/x", MarkdownLinkKind.Ignored, "", 0)]
    [InlineData("Form1.vb:42", MarkdownLinkKind.File, "Form1.vb", 42)]
    [InlineData("src/App.vb#L7-L9", MarkdownLinkKind.File, "src/App.vb", 7)]
    [InlineData("C:\\proj\\a.vb:3", MarkdownLinkKind.File, "C:\\proj\\a.vb", 3)]
    [InlineData("#heading", MarkdownLinkKind.Ignored, "", 0)]
    public void ClassifiesLinksSoOnlyPagesAndFilesAreFollowed(string url, MarkdownLinkKind kind, string target, int line)
    {
        var result = MarkdownLinks.Classify(url);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(target, result.Target);
        Assert.Equal(line, result.Line);
    }

    [Theory]
    [InlineData("Form1.vb:42", true)]
    [InlineData("src/Program.vb", true)]
    [InlineData("Console.WriteLine", false)]
    [InlineData("String.Empty", false)]
    [InlineData("List(Of Integer)", false)]
    public void RecognisesInlineCodeThatNamesAFile(string code, bool isFile)
    {
        Assert.Equal(isFile, MarkdownLinks.TryParseFileReference(code, out _, out _));
    }

    [Fact]
    public void RecordsTheSourceOfEachTopLevelBlockSoUnchangedOnesCanBeRecognised()
    {
        var first = Blocks("one\n\ntwo");
        var later = Blocks("one\n\ntwo more");

        Assert.Equal(first[0].Source, later[0].Source);
        Assert.NotEqual(first[1].Source, later[1].Source);
    }

    [Theory]
    [InlineData("*", 200_000)]
    [InlineData("[", 100_000)]
    [InlineData("`", 100_000)]
    [InlineData("](", 60_000)]
    [InlineData("> ", 50_000)]
    [InlineData("- ", 50_000)]
    [InlineData("| a ", 30_000)]
    public void ReadsHostileInputInLinearTime(string unit, int repeat)
    {
        var text = string.Concat(Enumerable.Repeat(unit, repeat));
        var watch = Stopwatch.StartNew();

        MarkdownParser.Parse(text);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{unit.Trim()} x {repeat} took {watch.Elapsed}.");
    }

    [Fact]
    public void ReadsDeepNestingAndHugeTablesInBoundedTime()
    {
        var nested = string.Concat(Enumerable.Range(0, 400).Select(depth => new string(' ', depth * 2) + "- item\n"));
        var table = "| a | b |\n|---|---|\n" + string.Concat(Enumerable.Repeat("| 1 | 2 |\n", 20_000));
        var watch = Stopwatch.StartNew();

        MarkdownParser.Parse(nested);
        var parsed = Assert.IsType<MarkdownTable>(Blocks(table)[0]);

        Assert.Equal(20_000, parsed.Rows.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    /// <remarks>
    /// Whoever draws the result walks it recursively, and a stack overflow cannot be caught: it ends the IDE.
    /// </remarks>
    [Fact]
    public void ALineOfThousandsOfAsterisksDoesNotNestThousandsOfTimes()
    {
        var run = new string('*', 20_000);

        var paragraph = Assert.IsType<MarkdownParagraph>(Assert.Single(Blocks("x" + run + "a" + run)));

        var depth = 0;

        for (var nodes = paragraph.Inlines; nodes.OfType<MarkdownEmphasis>().FirstOrDefault() is { } inner; nodes = inner.Children)
            depth++;

        Assert.InRange(depth, 0, 100);
        Assert.Contains("a", Plain(paragraph.Inlines));
    }

    [Fact]
    public void AnAddressMadeOfBracketsIsReadInReasonableTime()
    {
        var stopwatch = Stopwatch.StartNew();

        Blocks("https://example.com/" + new string(')', 200_000));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), stopwatch.Elapsed.ToString());
    }

    [Theory]
    [InlineData("- a\n- **b** `c`\n- [x] d", "- a\n- **b** `c`\n- [x] d", true)]
    [InlineData("- a\n- b", "- a\n- bc", false)]
    [InlineData("| a |\n|---|\n| 1 |", "| a |\n|---|\n| 1 |", true)]
    [InlineData("| a |\n|---|\n| 1 |", "| a |\n|---|\n| 2 |", false)]
    [InlineData("> [t](https://a.example)", "> [t](https://b.example)", false)]
    public void TwoReadingsOfTheSameTextAreTheSame(string first, string second, bool expected) =>
        Assert.Equal(expected, MarkdownComparison.AreSame(Blocks(first)[0], Blocks(second)[0]));
}
