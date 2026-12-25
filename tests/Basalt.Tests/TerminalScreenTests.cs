using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>
/// A pseudo-terminal emits escape sequences; rendering them literally would
/// fill the panel with noise like "ESC[0m" instead of the program's output.
/// </summary>
/// <remarks>
/// The first tests are the ones that described the text-only model this replaced, carried over with the same
/// assertions. Two things changed in how the input is written, not in what is asserted: a line feed now only moves
/// down, as on a real terminal (the pseudo-terminal's own output processing adds the carriage return), and a
/// cursor movement now moves the cursor instead of being dropped.
/// </remarks>
public class TerminalScreenTests
{
    /// <summary>ESC, written as an escape so the source stays readable.</summary>
    private const string Esc = "\u001b";

    [Fact]
    public void KeepsPlainTextUnchanged()
    {
        var screen = new TerminalScreen();
        screen.Write("hello world");

        Assert.Equal("hello world", screen.Text);
    }

    [Fact]
    public void StripsColourSequences()
    {
        var screen = new TerminalScreen();
        screen.Write($"{Esc}[31merror{Esc}[0m: something failed");

        Assert.Equal("error: something failed", screen.Text);
    }

    [Fact]
    public void SplitsOnNewlines()
    {
        var screen = new TerminalScreen();
        screen.Write("first\r\nsecond\r\nthird");

        Assert.Equal("first\nsecond\nthird", screen.Text);
    }

    [Fact]
    public void ALineFeedAloneOnlyMovesDown()
    {
        var screen = new TerminalScreen();
        screen.Write("first\nsecond");

        Assert.Equal("first\n     second", screen.Text);
    }

    [Fact]
    public void TreatsCarriageReturnAsRewritingTheLine()
    {
        // How progress indicators update in place.
        var screen = new TerminalScreen();
        screen.Write("Downloading 10%\rDownloading 99%");

        Assert.Equal("Downloading 99%", screen.Text);
    }

    [Fact]
    public void HandlesCarriageReturnFollowedByShorterText()
    {
        var screen = new TerminalScreen();
        screen.Write("aaaaaaaaaa\rbbb");

        // The tail of the previous text survives, exactly as on a real terminal.
        Assert.Equal("bbbaaaaaaa", screen.Text);
    }

    [Fact]
    public void AppliesBackspace()
    {
        var screen = new TerminalScreen();
        screen.Write("abcX\b!");

        Assert.Equal("abc!", screen.Text);
    }

    [Fact]
    public void ExpandsTabsToEightColumnStops()
    {
        var screen = new TerminalScreen();
        screen.Write("ab\tc");

        Assert.Equal("ab      c", screen.Text);
    }

    [Fact]
    public void ClearsTheScreenOnEraseDisplay()
    {
        var screen = new TerminalScreen();
        screen.Write("old content\r\n");
        screen.Write($"{Esc}[H{Esc}[2Jfresh");

        Assert.Equal("fresh", screen.Text);
    }

    [Fact]
    public void ErasesFromTheCursorToTheEndOfTheLine()
    {
        var screen = new TerminalScreen();
        screen.Write("keep this remove that\r");
        screen.Write($"keep this {Esc}[K");

        Assert.Equal("keep this ", screen.Text);
    }

    [Fact]
    public void DiscardsWindowTitleSequences()
    {
        // Shells set the window title on every prompt.
        var screen = new TerminalScreen();
        screen.Write($"{Esc}]0;user@host: ~\a$ ls");

        Assert.Equal("$ ls", screen.Text);
        Assert.Equal("user@host: ~", screen.Title);
    }

    [Fact]
    public void CursorMovementLeavesNoResidueAndPutsTheTextWhereItWasSent()
    {
        var screen = new TerminalScreen();
        screen.Write($"{Esc}[2;5Htext{Esc}[1;1H");

        Assert.Equal("\n    text", screen.Text);
    }

    [Fact]
    public void LimitsScrollbackToTheConfiguredNumberOfLines()
    {
        // The limit counts every line kept, the rows of the screen included, so it needs a screen smaller than it.
        var screen = new TerminalScreen(80, 5) { Scrollback = 10 };
        for (var i = 0; i < 50; i++) screen.Write($"line {i}\r\n");

        var lines = screen.Text.Split('\n');
        Assert.True(lines.Length <= 10, $"expected at most 10 lines, found {lines.Length}");
        Assert.Contains("line 49", screen.Text);
        Assert.DoesNotContain("line 0\n", screen.Text);
    }

    [Fact]
    public void HandlesSequencesSplitAcrossAppends()
    {
        // Reads from a terminal cut escape sequences at arbitrary points.
        var screen = new TerminalScreen();
        screen.Write($"value: {Esc}[32m");
        screen.Write($"ok{Esc}[0m");

        Assert.Equal("value: ok", screen.Text);
    }

    [Fact]
    public void ShrinkingTheLimitDropsTheOldestLinesAtOnce()
    {
        var screen = new TerminalScreen(80, 5);
        for (var i = 0; i < 100; i++) screen.Write($"line {i}\r\n");

        Assert.Contains("line 0\n", screen.Text);

        screen.Scrollback = 20;

        Assert.DoesNotContain("line 0\n", screen.Text);
        Assert.Contains("line 99", screen.Text);
        Assert.True(screen.Text.Split('\n').Length <= 20);
    }

    // ------------------------------------------------------------------
    // What the text-only model could not do.
    // ------------------------------------------------------------------

    private static string[] RowsOf(TerminalScreen screen)
    {
        var snapshot = screen.Snapshot();

        return [.. Enumerable.Range(0, snapshot.Rows).Select(snapshot.RowText)];
    }

    [Fact]
    public void TextPastTheRightEdgeWrapsOntoTheNextRow()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("abcdefghijklmno");

        var rows = RowsOf(screen);
        Assert.Equal("abcdefghij", rows[0]);
        Assert.Equal("klmno", rows[1]);

        // One logical line: nothing separates the two rows in the text.
        Assert.Equal("abcdefghijklmno", screen.Text);
    }

    [Fact]
    public void FillingTheLastColumnDoesNotWrapUntilTheNextCharacter()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("abcdefghij\r\nnext");

        // The wrap is deferred: the line break after a full row does not leave an empty row behind.
        var rows = RowsOf(screen);
        Assert.Equal("abcdefghij", rows[0]);
        Assert.Equal("next", rows[1]);
    }

    [Fact]
    public void TheMainScreenIsRestoredAfterTheAlternateOne()
    {
        var screen = new TerminalScreen(20, 5);
        screen.Write("prompt$ ls\r\nfile\r\n");

        screen.Write($"{Esc}[?1049h{Esc}[2J{Esc}[Halternate text");
        Assert.Contains("alternate text", screen.Text);
        Assert.True(screen.Modes.AlternateScreen);

        screen.Write($"{Esc}[?1049l");

        Assert.False(screen.Modes.AlternateScreen);
        Assert.Equal("prompt$ ls\nfile\n", screen.Text);
        Assert.Equal(2, screen.Snapshot().CursorRow);
    }

    [Fact]
    public void TheAlternateScreenKeepsNothingInTheHistory()
    {
        var screen = new TerminalScreen(20, 3);
        screen.Write($"{Esc}[?1049h");
        for (var i = 0; i < 20; i++) screen.Write($"row {i}\r\n");
        screen.Write($"{Esc}[?1049l");

        Assert.Equal("", screen.Text);
    }

    [Fact]
    public void LinesScrolledOffTheTopStayReachableInTheHistory()
    {
        var screen = new TerminalScreen(20, 3);
        for (var i = 0; i < 10; i++) screen.Write($"row {i}\r\n");

        var snapshot = screen.Snapshot();
        Assert.True(snapshot.OldestLine < snapshot.TopLine);

        var earlier = screen.Snapshot(pinnedTopLine: snapshot.TopLine - 4);
        Assert.False(earlier.IsLive);
        Assert.Equal("row 4", earlier.RowText(0));
    }

    [Fact]
    public void AViewPinnedToALineStaysOnItWhileOutputScrolls()
    {
        var screen = new TerminalScreen(20, 3);
        for (var i = 0; i < 10; i++) screen.Write($"row {i}\r\n");

        var pinned = screen.Snapshot().TopLine - 3;
        var before = screen.Snapshot(pinned).RowText(0);

        screen.Write("more\r\nand more\r\n");

        Assert.Equal(before, screen.Snapshot(pinned).RowText(0));
    }

    [Fact]
    public void EraseDisplay3ClearsTheHistoryButNotTheScreen()
    {
        var screen = new TerminalScreen(20, 3);
        for (var i = 0; i < 10; i++) screen.Write($"row {i}\r\n");

        screen.Write($"{Esc}[3J");

        Assert.DoesNotContain("row 0", screen.Text);
        Assert.Contains("row 9", screen.Text);
    }

    [Fact]
    public void ScrollingARegionLeavesTheRowsOutsideItAlone()
    {
        var screen = new TerminalScreen(10, 5);
        screen.Write($"{Esc}[1;1Hheader{Esc}[5;1Hfooter{Esc}[2;4r{Esc}[4;1H");
        screen.Write("a\r\nb\r\nc\r\nd");

        var rows = RowsOf(screen);
        Assert.Equal("header", rows[0]);
        Assert.Equal("footer", rows[4]);
        Assert.Equal("c", rows[2]);
    }

    [Fact]
    public void LinesScrolledOutOfARegionThatStartsAtTheTopJoinTheHistory()
    {
        // A program that prints above a fixed footer scrolls a region from row one; what leaves it is output.
        var screen = new TerminalScreen(10, 4);
        screen.Write($"{Esc}[1;3r{Esc}[3;1H");

        for (var i = 0; i < 8; i++) screen.Write($"{i}\r\n");

        var snapshot = screen.Snapshot();
        Assert.True(snapshot.TopLine > snapshot.OldestLine);
        Assert.Contains("0\n1\n2\n3\n", screen.Text);
    }

    [Fact]
    public void InsertAndDeleteLinesShiftTheRowsBelow()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("a\r\nb\r\nc\r\nd");

        screen.Write($"{Esc}[2;1H{Esc}[L");
        Assert.Equal(["a", "", "b", "c"], RowsOf(screen));

        screen.Write($"{Esc}[M{Esc}[M");
        Assert.Equal(["a", "c", "", ""], RowsOf(screen));
    }

    [Fact]
    public void InsertDeleteAndEraseCharactersWorkWithinTheLine()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write($"abcdef{Esc}[1;3H{Esc}[2@");
        Assert.Equal("ab  cdef", RowsOf(screen)[0]);

        screen.Write($"{Esc}[2P");
        Assert.Equal("abcdef", RowsOf(screen)[0]);

        screen.Write($"{Esc}[1;2H{Esc}[3X");
        Assert.Equal("a   ef", RowsOf(screen)[0]);
    }

    [Fact]
    public void ReverseIndexAtTheTopScrollsDown()
    {
        var screen = new TerminalScreen(10, 3);
        screen.Write($"one\r\ntwo{Esc}[1;1H{Esc}M");

        Assert.Equal(["", "one", "two"], RowsOf(screen));
    }

    [Fact]
    public void RepeatAndTabStopsAreHonoured()
    {
        var screen = new TerminalScreen(40, 2);
        screen.Write($"x{Esc}[4b");
        Assert.Equal("xxxxx", RowsOf(screen)[0]);

        screen.Write($"{Esc}[3g{Esc}[1;11H{Esc}H\r\t|");
        Assert.Equal(10, RowsOf(screen)[0].IndexOf('|'));
    }

    [Fact]
    public void SavedCursorIsRestoredBothWays()
    {
        var screen = new TerminalScreen(20, 5);
        screen.Write($"{Esc}[2;3H{Esc}7{Esc}[5;9H{Esc}8x");
        screen.Write($"{Esc}[4;4H{Esc}[s{Esc}[1;1H{Esc}[uy");

        var rows = RowsOf(screen);
        Assert.Equal("  x", rows[1]);
        Assert.Equal("   y", rows[3]);
    }

    [Fact]
    public void KittyKeyboardQueriesAreNotMistakenForRestoringTheCursor()
    {
        var screen = new TerminalScreen(20, 5);
        screen.Write($"{Esc}[3;5H{Esc}[s{Esc}[1;1H");

        screen.Write($"{Esc}[?u{Esc}[>1u{Esc}[<u{Esc}[=5;1u");
        screen.Write("x");

        // Had one of them restored the cursor, the character would have gone to row three.
        Assert.Equal("x", RowsOf(screen)[0]);
    }

    [Fact]
    public void AnswersTheQuestionsAProgramAsks()
    {
        var screen = new TerminalScreen(20, 5);
        screen.SetDefaultColors(0x112233, 0xAABBCC);
        var replies = new List<string>();
        screen.Reply += (_, text) => replies.Add(text);

        screen.Write($"{Esc}[3;7H{Esc}[6n{Esc}[5n{Esc}[c{Esc}[>c");
        screen.Write($"{Esc}]10;?{Esc}\\{Esc}]11;?\a{Esc}[?2026$p{Esc}[?1004$p{Esc}[?9999$p");

        var combined = string.Concat(replies);
        Assert.Contains($"{Esc}[3;7R", combined);
        Assert.Contains($"{Esc}[0n", combined);
        Assert.Contains($"{Esc}[?62;22c", combined);
        Assert.Contains($"{Esc}[>0;10;1c", combined);
        Assert.Contains($"{Esc}]10;rgb:1111/2222/3333{Esc}\\", combined);
        Assert.Contains($"{Esc}]11;rgb:aaaa/bbbb/cccc{Esc}\\", combined);
        Assert.Contains($"{Esc}[?2026;2$y", combined);
        Assert.Contains($"{Esc}[?9999;0$y", combined);
    }

    [Fact]
    public void ModesAreSetAndReset()
    {
        var screen = new TerminalScreen();
        screen.Write($"{Esc}[?1h{Esc}[?2004h{Esc}[?1004h{Esc}[?1002h{Esc}[?1006h{Esc}[?25l{Esc}[5 q");

        var modes = screen.Modes;
        Assert.True(modes.ApplicationCursorKeys);
        Assert.True(modes.BracketedPaste);
        Assert.True(modes.FocusReporting);
        Assert.Equal(TerminalMouseMode.Drag, modes.Mouse);
        Assert.True(modes.SgrMouse);
        Assert.False(modes.CursorVisible);
        Assert.Equal(TerminalCursorShape.Bar, modes.CursorShape);

        screen.Write($"{Esc}[?1l{Esc}[?2004l{Esc}[?1004l{Esc}[?1002l{Esc}[?1006l{Esc}[?25h");

        Assert.Equal(new TerminalModes { CursorVisible = true, CursorShape = TerminalCursorShape.Bar }, screen.Modes);
    }

    [Fact]
    public void ColoursAndAttributesAreStoredInTheCells()
    {
        var screen = new TerminalScreen(40, 3);
        screen.Write($"{Esc}[1;3;4;31mA{Esc}[0m{Esc}[38;5;200;48;2;1;2;3mB{Esc}[0m{Esc}[38:2::10:20:30mC{Esc}[0m{Esc}[7;9;2mD{Esc}[22;27mE");

        var snapshot = screen.Snapshot();
        var all = TerminalAttributes.Bold | TerminalAttributes.Italic | TerminalAttributes.Underline;

        Assert.Equal(TerminalColor.FromIndex(1), snapshot[0, 0].Style.Foreground);
        Assert.Equal(all, snapshot[0, 0].Style.Attributes);
        Assert.Equal(TerminalColor.FromIndex(200), snapshot[0, 1].Style.Foreground);
        Assert.Equal(TerminalColor.FromRgb(1, 2, 3), snapshot[0, 1].Style.Background);
        Assert.Equal(TerminalColor.FromRgb(10, 20, 30), snapshot[0, 2].Style.Foreground);
        Assert.Equal(
            TerminalAttributes.Inverse | TerminalAttributes.Strikethrough | TerminalAttributes.Dim,
            snapshot[0, 3].Style.Attributes);

        // 22 ends bold and dim together, 27 ends inverse: strikethrough is all that is left.
        Assert.Equal(TerminalAttributes.Strikethrough, snapshot[0, 4].Style.Attributes);
    }

    [Fact]
    public void BrightColoursMapToTheUpperHalfOfThePalette()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write($"{Esc}[91;102mX");

        var cell = screen.Snapshot()[0, 0];
        Assert.Equal(TerminalColor.FromIndex(9), cell.Style.Foreground);
        Assert.Equal(TerminalColor.FromIndex(10), cell.Style.Background);
    }

    [Fact]
    public void ErasedCellsKeepTheBackgroundColourInUse()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write($"{Esc}[44m{Esc}[2K");

        Assert.Equal(TerminalColor.FromIndex(4), screen.Snapshot()[0, 5].Style.Background);
    }

    [Fact]
    public void WideCharactersTakeTwoCellsAndNeverSplit()
    {
        var screen = new TerminalScreen(5, 3);
        screen.Write("a\u6f22\u5b57b");

        var snapshot = screen.Snapshot();
        Assert.Equal(TerminalCellSpan.WideHead, snapshot[0, 1].Span);
        Assert.Equal(TerminalCellSpan.WideTail, snapshot[0, 2].Span);
        Assert.Equal(TerminalCellSpan.WideHead, snapshot[0, 3].Span);
        Assert.Equal("a\u6f22\u5b57", snapshot.RowText(0));

        // The next one does not fit in the last column and goes to the next row whole.
        Assert.Equal("b", snapshot.RowText(1));

        screen.Write($"{Esc}[1;3Hz");
        Assert.Equal("a z", screen.Snapshot().RowText(0).Substring(0, 3));
        Assert.Equal(TerminalCellSpan.Single, screen.Snapshot()[0, 1].Span);
    }

    [Fact]
    public void CombiningMarksAndJoinedEmojiShareACell()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write("e\u0301x\U0001F468\u200D\U0001F469y");

        var snapshot = screen.Snapshot();
        Assert.Equal("e\u0301", snapshot[0, 0].Text);
        Assert.Equal("x", snapshot[0, 1].Text);
        Assert.Equal("\U0001F468\u200D\U0001F469", snapshot[0, 2].Text);
        Assert.Equal("y", snapshot[0, 4].Text);
    }

    [Fact]
    public void ASurrogatePairSplitBetweenWritesIsOneCharacter()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write("\ud83d");
        screen.Write("\ude00!");

        Assert.Equal("\U0001F600!", screen.Text);
    }

    [Fact]
    public void LineDrawingCharacterSetDrawsBoxes()
    {
        var screen = new TerminalScreen(10, 2);
        screen.Write($"{Esc}(0lqk{Esc}(Bq");

        Assert.Equal("\u250c\u2500\u2510q", screen.Text);
    }

    [Fact]
    public void HyperlinksAreRemembered()
    {
        var screen = new TerminalScreen(30, 2);
        screen.Write($"see {Esc}]8;;https://example.com/a{Esc}\\here{Esc}]8;;{Esc}\\ now");

        var snapshot = screen.Snapshot();
        Assert.Null(snapshot.LinkOf(snapshot[0, 0]));
        Assert.Equal("https://example.com/a", snapshot.LinkOf(snapshot[0, 5]));
        Assert.Null(snapshot.LinkOf(snapshot[0, 9]));
    }

    [Fact]
    public void ATitleChangeIsAnnounced()
    {
        var screen = new TerminalScreen();
        var raised = 0;
        screen.TitleChanged += (_, _) => raised++;

        screen.Write($"{Esc}]2;build{Esc}\\{Esc}]2;build{Esc}\\");

        Assert.Equal(1, raised);
        Assert.Equal("build", screen.Title);
    }

    [Fact]
    public void ADisplayHeldBySynchronizedOutputShowsTheLastCompleteFrame()
    {
        var screen = new TerminalScreen(20, 3);
        screen.Write("complete frame");

        screen.Write($"{Esc}[?2026h{Esc}[2J{Esc}[Hhalf drawn");
        Assert.True(screen.Snapshot().IsHeld);
        Assert.Equal("complete frame", screen.Snapshot().RowText(0));

        screen.Write($"{Esc}[?2026l");
        Assert.False(screen.Snapshot().IsHeld);
        Assert.Equal("half drawn", screen.Snapshot().RowText(0));
    }

    [Fact]
    public void ALostEndOfSynchronizedOutputDoesNotFreezeTheDisplay()
    {
        var screen = new TerminalScreen(20, 3) { SynchronizedUpdateTimeout = TimeSpan.FromMilliseconds(40) };
        screen.Write($"before{Esc}[?2026hafter");

        Assert.Equal("before", screen.Snapshot().RowText(0));

        Thread.Sleep(120);

        Assert.Equal("beforeafter", screen.Snapshot().RowText(0));
    }

    [Fact]
    public void ExtractedTextJoinsWrappedRowsAndReachesIntoTheHistory()
    {
        var screen = new TerminalScreen(10, 3);
        screen.Write("0123456789ABCDEFGHIJ\r\nsecond\r\nthird\r\nfourth");

        var oldest = screen.Snapshot().OldestLine;
        var copied = screen.ExtractText(new TerminalPosition(oldest, 3), new TerminalPosition(oldest + 2, 2));

        Assert.Equal("3456789ABCDEFGHIJ\nsec", copied);
    }

    [Fact]
    public void ADoubleClickSelectsAWord()
    {
        var screen = new TerminalScreen(40, 4);
        screen.Write("go to well-known place");

        var line = screen.Snapshot().TopLine;
        var (start, end) = screen.WordAt(new TerminalPosition(line, 8));

        Assert.Equal("well-known", screen.ExtractText(start, end));
    }

    [Fact]
    public void ATripleClickSelectsTheWholeLineAcrossItsWrappedRows()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("go to well-known place");

        var line = screen.Snapshot().TopLine;
        var (start, end) = screen.LogicalLineAt(new TerminalPosition(line + 1, 2));

        Assert.Equal("go to well-known place", screen.ExtractText(start, end));
    }

    [Fact]
    public void HostileInputIsBounded()
    {
        var screen = new TerminalScreen(20, 3);

        screen.Write($"{Esc}[{new string('9', 5000)};{string.Join(';', Enumerable.Repeat("1", 500))}m");
        screen.Write($"{Esc}]0;{new string('t', 100000)}\a");
        screen.Write($"{Esc}P{new string('q', 2000)}");
        screen.Write($"{Esc}\\{Esc}[99999999C{Esc}[99999999B{Esc}[99999999Lx");
        screen.Write($"{Esc}]8;;{new string('u', 5000)}{Esc}\\y");

        Assert.True(screen.Title.Length <= 256 || screen.Title == "");
        Assert.Contains("x", screen.Text);
    }

    [Fact]
    public void ADeviceControlStringIsSwallowedUpToItsTerminator()
    {
        var screen = new TerminalScreen(20, 3);
        screen.Write($"a{Esc}Pq#0;2;0;0;0#0~~~{Esc}\\b{Esc}_Gf=24;AAAA{Esc}\\c");

        Assert.Equal("abc", screen.Text);
    }

    [Fact]
    public void ClearKeepsTheCurrentLineAtTheTop()
    {
        var screen = new TerminalScreen(20, 4);
        screen.Write("old\r\nolder\r\n$ prompt");

        screen.Clear();

        Assert.Equal("$ prompt", screen.Text);
        Assert.Equal(0, screen.Snapshot().CursorRow);
    }

    [Fact]
    public void ASoftResetKeepsTheTextButRestoresTheModes()
    {
        var screen = new TerminalScreen(20, 4);
        screen.Write($"text{Esc}[?1h{Esc}[?25l{Esc}[1m{Esc}[!pX");

        Assert.False(screen.Modes.ApplicationCursorKeys);
        Assert.True(screen.Modes.CursorVisible);
        Assert.Equal(TerminalAttributes.None, screen.Snapshot()[0, 4].Style.Attributes);
        Assert.StartsWith("text", screen.Text);
    }

    [Fact]
    public void AFullResetClearsEverything()
    {
        var screen = new TerminalScreen(20, 3);
        for (var i = 0; i < 10; i++) screen.Write($"row {i}\r\n");

        screen.Write($"{Esc}c");

        Assert.Equal("", screen.Text);
    }
}
