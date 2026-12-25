using System.Text;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>
/// A menu drawn the way Claude Code's renderer (Ink) draws one: every frame erases the lines of the previous frame
/// by walking the cursor up, then writes the menu again, all between synchronized-output markers. Until the
/// terminal honoured the cursor movement, each arrow press added another copy of the menu underneath.
/// </summary>
public class TerminalInkRedrawTests
{
    private const string Esc = "\u001b";

    private static readonly string[] Options = ["Yes, proceed", "Yes, and don't ask again", "No, tell Claude what to do"];

    /// <summary>The lines of one frame: a question, the options with a pointer on the selected one, and a hint.</summary>
    private static string[] FrameLines(int selected) =>
    [
        "Do you want to run this command?",
        .. Options.Select((option, index) => (index == selected ? "\u276f " : "  ") + $"{index + 1}. {option}"),
        "Esc to cancel"
    ];

    /// <summary>
    /// One frame as Ink writes it: hold the display, erase the previous frame's lines (an erase-line and a
    /// cursor-up for each, a plain erase-line for the last, then the cursor to column one), write the new lines
    /// each ended by a line break, release the display.
    /// </summary>
    private static string Frame(int selected, int previousLineCount)
    {
        var frame = new StringBuilder($"{Esc}[?2026h");

        for (var line = 0; line < previousLineCount; line++)
        {
            frame.Append($"{Esc}[2K");
            if (line < previousLineCount - 1) frame.Append($"{Esc}[1A");
        }

        if (previousLineCount > 0) frame.Append($"{Esc}[G");

        foreach (var text in FrameLines(selected)) frame.Append(text).Append("\r\n");

        frame.Append($"{Esc}[?2026l");

        return frame.ToString();
    }

    /// <summary>The first frame and then ten arrow presses, each redrawing the menu with the next option selected.</summary>
    internal static string Recording()
    {
        var recording = new StringBuilder(Frame(0, 0));

        // The frame's lines plus the empty line the final line break leaves the cursor on.
        var erasedLines = FrameLines(0).Length + 1;

        for (var press = 1; press <= 10; press++) recording.Append(Frame(press % Options.Length, erasedLines));

        return recording.ToString();
    }

    internal static string ExpectedAfterTenPresses() => string.Join('\n', FrameLines(10 % Options.Length)) + "\n";

    [Fact]
    public void ARedrawnMenuAppearsOnceAfterTenArrowPresses()
    {
        var screen = new TerminalScreen(80, 24);

        screen.Write(Recording());

        Assert.Equal(ExpectedAfterTenPresses(), screen.Text);
    }

    [Fact]
    public void TheSameMenuRedrawnInASmallWindowStillAppearsOnce()
    {
        // Few rows: the menu and its cursor sit at the bottom, and the redraws walk up through rows that scrolled.
        var screen = new TerminalScreen(80, 7);
        screen.Write(string.Concat(Enumerable.Repeat("earlier output\r\n", 20)));
        screen.Write(Recording());

        var text = screen.Text;
        Assert.EndsWith(ExpectedAfterTenPresses(), text);
        Assert.Equal(1, text.Split("Do you want to run this command?").Length - 1);
    }

    [Fact]
    public void TheRecordingCutAtEveryPositionGivesTheSameScreen()
    {
        var recording = Recording();
        var whole = new TerminalScreen(80, 24);
        whole.Write(recording);
        var expected = ScreenOf(whole);

        for (var cut = 1; cut < recording.Length; cut++)
        {
            var split = new TerminalScreen(80, 24);
            split.Write(recording[..cut]);
            split.Write(recording[cut..]);

            Assert.Equal(expected, ScreenOf(split));
        }
    }

    [Fact]
    public void TheRecordingWrittenOneCharacterAtATimeGivesTheSameScreen()
    {
        var recording = Recording();
        var whole = new TerminalScreen(80, 24);
        whole.Write(recording);

        var single = new TerminalScreen(80, 24);
        foreach (var character in recording) single.Write(character.ToString());

        Assert.Equal(ScreenOf(whole), ScreenOf(single));
    }

    /// <summary>Everything that tells two screens apart: the rows, how the cells are coloured, and where the cursor is.</summary>
    private static string ScreenOf(TerminalScreen screen)
    {
        var snapshot = screen.Snapshot();
        var rows = Enumerable.Range(0, snapshot.Rows).Select(snapshot.RowText);

        return string.Join('\n', rows) + $"|{snapshot.CursorRow},{snapshot.CursorColumn}|{screen.Text}";
    }
}
