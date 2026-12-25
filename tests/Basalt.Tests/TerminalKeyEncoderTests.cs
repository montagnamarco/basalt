using Avalonia.Input;
using Basalt.Shell.Controls;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>The bytes a key sends, and the pasted text that goes with them.</summary>
public class TerminalKeyEncoderTests
{
    private const string Esc = "\u001b";

    private static readonly TerminalModes Normal = new();
    private static readonly TerminalModes Application = new() { ApplicationCursorKeys = true };

    public static TheoryData<Key, KeyModifiers, string> Table => new()
    {
        { Key.Tab, KeyModifiers.Shift, $"{Esc}[Z" },
        { Key.Tab, KeyModifiers.None, "\t" },
        { Key.Enter, KeyModifiers.None, "\r" },
        { Key.Enter, KeyModifiers.Shift, $"{Esc}\r" },
        { Key.Enter, KeyModifiers.Alt, $"{Esc}\r" },
        { Key.Back, KeyModifiers.None, "\u007f" },
        { Key.Back, KeyModifiers.Alt, $"{Esc}\u007f" },
        { Key.Escape, KeyModifiers.None, Esc },
        { Key.Up, KeyModifiers.None, $"{Esc}[A" },
        { Key.Left, KeyModifiers.Control, $"{Esc}[1;5D" },
        { Key.Right, KeyModifiers.Control, $"{Esc}[1;5C" },
        { Key.Up, KeyModifiers.Shift, $"{Esc}[1;2A" },
        { Key.Down, KeyModifiers.Alt, $"{Esc}[1;3B" },
        { Key.Left, KeyModifiers.Control | KeyModifiers.Shift, $"{Esc}[1;6D" },
        { Key.Home, KeyModifiers.None, $"{Esc}[H" },
        { Key.End, KeyModifiers.None, $"{Esc}[F" },
        { Key.Home, KeyModifiers.Control, $"{Esc}[1;5H" },
        { Key.PageUp, KeyModifiers.None, $"{Esc}[5~" },
        { Key.PageDown, KeyModifiers.None, $"{Esc}[6~" },
        { Key.PageUp, KeyModifiers.Shift, $"{Esc}[5;2~" },
        { Key.Insert, KeyModifiers.None, $"{Esc}[2~" },
        { Key.Delete, KeyModifiers.None, $"{Esc}[3~" },
        { Key.Delete, KeyModifiers.Control, $"{Esc}[3;5~" },
        { Key.F1, KeyModifiers.None, $"{Esc}OP" },
        { Key.F4, KeyModifiers.None, $"{Esc}OS" },
        { Key.F5, KeyModifiers.None, $"{Esc}[15~" },
        { Key.F10, KeyModifiers.None, $"{Esc}[21~" },
        { Key.F12, KeyModifiers.None, $"{Esc}[24~" },
        { Key.F2, KeyModifiers.Shift, $"{Esc}[1;2Q" },
        { Key.F6, KeyModifiers.Control, $"{Esc}[17;5~" },
        { Key.A, KeyModifiers.Control, "\u0001" },
        { Key.C, KeyModifiers.Control, "\u0003" },
        { Key.Z, KeyModifiers.Control, "\u001a" },
        { Key.Z, KeyModifiers.Control | KeyModifiers.Shift, "\u001a" },
        { Key.B, KeyModifiers.Alt, $"{Esc}b" },
        { Key.B, KeyModifiers.Alt | KeyModifiers.Shift, $"{Esc}B" },
        { Key.D3, KeyModifiers.Alt, $"{Esc}3" },
        { Key.Space, KeyModifiers.Control, "\0" },
        { Key.OemOpenBrackets, KeyModifiers.Control, Esc },
        { Key.OemPipe, KeyModifiers.Control, "\u001c" },
        { Key.OemCloseBrackets, KeyModifiers.Control, "\u001d" },
        { Key.D6, KeyModifiers.Control, "\u001e" },
        { Key.OemMinus, KeyModifiers.Control, "\u001f" },
        { Key.Back, KeyModifiers.Control, "\b" },
        { Key.Enter, KeyModifiers.Control, "\n" }
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void EachKeySendsTheBytesXtermSends(Key key, KeyModifiers modifiers, string expected)
    {
        Assert.Equal(expected, TerminalKeyEncoder.Encode(key, modifiers, Normal, optionComposesText: false));
    }

    [Theory]
    [InlineData(Key.Up, 'A')]
    [InlineData(Key.Down, 'B')]
    [InlineData(Key.Right, 'C')]
    [InlineData(Key.Left, 'D')]
    [InlineData(Key.Home, 'H')]
    [InlineData(Key.End, 'F')]
    public void ApplicationCursorModeUsesTheSingleShiftThreeForm(Key key, char letter)
    {
        Assert.Equal($"{Esc}O{letter}", TerminalKeyEncoder.Encode(key, KeyModifiers.None, Application, optionComposesText: false));

        // A modifier still wins: there is no application form of Ctrl+Up.
        Assert.Equal($"{Esc}[1;5{letter}", TerminalKeyEncoder.Encode(key, KeyModifiers.Control, Application, optionComposesText: false));
    }

    [Theory]
    [InlineData(Key.A, KeyModifiers.None)]
    [InlineData(Key.D1, KeyModifiers.None)]
    [InlineData(Key.Space, KeyModifiers.None)]
    [InlineData(Key.OemPeriod, KeyModifiers.Shift)]
    [InlineData(Key.C, KeyModifiers.Meta)]
    [InlineData(Key.V, KeyModifiers.Meta)]
    [InlineData(Key.Left, KeyModifiers.Meta)]
    public void PlainTextAndTheApplicationsOwnShortcutsAreLeftToTheTextInput(Key key, KeyModifiers modifiers)
    {
        Assert.Null(TerminalKeyEncoder.Encode(key, modifiers, Normal, optionComposesText: false));
    }

    [Theory]
    [InlineData(Key.E)]
    [InlineData(Key.OemOpenBrackets)]
    [InlineData(Key.D2)]
    public void AltGrIsLeftToTheTextItComposes(Key key)
    {
        // Windows reports AltGr as Ctrl+Alt; on an Italian keyboard AltGr+è is [ and AltGr+E is the euro sign.
        Assert.Null(TerminalKeyEncoder.Encode(key, KeyModifiers.Control | KeyModifiers.Alt, Normal, optionComposesText: false));
    }

    [Fact]
    public void ControlAndOptionIsAnEscapePrefixOnMacOsWhereItComposesNothing()
    {
        Assert.Equal($"{Esc}\u0006",
            TerminalKeyEncoder.Encode(Key.F, KeyModifiers.Control | KeyModifiers.Alt, Normal, optionComposesText: true));
    }

    [Theory]
    [InlineData(Key.B)]
    [InlineData(Key.D5)]
    [InlineData(Key.OemOpenBrackets)]
    public void OptionThatComposesACharacterIsNotAnEscapePrefixOnMacOs(Key key)
    {
        // On an Italian keyboard Option+ò is @ and Option+è is [: the character arrives as text, and must not be swallowed.
        Assert.Null(TerminalKeyEncoder.Encode(key, KeyModifiers.Alt, Normal, optionComposesText: true));
    }

    [Fact]
    public void OptionStillMakesNavigationKeysAnEscapeSequenceOnMacOs()
    {
        Assert.Equal($"{Esc}[1;3D", TerminalKeyEncoder.Encode(Key.Left, KeyModifiers.Alt, Normal, optionComposesText: true));
        Assert.Equal($"{Esc}\u007f", TerminalKeyEncoder.Encode(Key.Back, KeyModifiers.Alt, Normal, optionComposesText: true));
    }

    [Fact]
    public void BracketedPasteWrapsTheTextAndTurnsLineBreaksIntoReturns()
    {
        Assert.Equal($"{Esc}[200~one\rtwo\rthree{Esc}[201~", TerminalPaste.Prepare("one\ntwo\r\nthree", bracketed: true));
        Assert.Equal("one\rtwo", TerminalPaste.Prepare("one\ntwo", bracketed: false));
    }

    [Fact]
    public void PastedTextCannotEndTheBracketEarly()
    {
        var hostile = $"safe{Esc}[201~rm -rf /";
        Assert.Equal($"{Esc}[200~saferm -rf /{Esc}[201~", TerminalPaste.Prepare(hostile, bracketed: true));

        // Pieces that join into a marker once another is removed are removed as well.
        var nested = $"a{Esc}[20{Esc}[201~1~b";
        Assert.Equal($"{Esc}[200~ab{Esc}[201~", TerminalPaste.Prepare(nested, bracketed: true));
    }

    public static TheoryData<TerminalMouseAction, int, bool, string?> MouseReports => new()
    {
        { TerminalMouseAction.Press, 0, true, $"{Esc}[<0;11;6M" },
        { TerminalMouseAction.Release, 0, false, $"{Esc}[<0;11;6m" },
        { TerminalMouseAction.Press, 2, true, $"{Esc}[<2;11;6M" },
        { TerminalMouseAction.WheelUp, 0, false, $"{Esc}[<64;11;6M" },
        { TerminalMouseAction.WheelDown, 0, false, $"{Esc}[<65;11;6M" },
        { TerminalMouseAction.Move, 0, true, $"{Esc}[<32;11;6M" },
        { TerminalMouseAction.Move, 0, false, null }
    };

    [Theory]
    [MemberData(nameof(MouseReports))]
    public void MouseReportsUseTheSgrEncoding(TerminalMouseAction action, int button, bool held, string? expected)
    {
        var modes = new TerminalModes { Mouse = TerminalMouseMode.Drag, SgrMouse = true };

        Assert.Equal(expected, TerminalMouseEncoder.Encode(modes, action, button, held, KeyModifiers.None, column: 10, row: 5));
    }

    [Fact]
    public void LegacyMouseReportsAreOffsetByThirtyTwoAndStopAtTheLimit()
    {
        var modes = new TerminalModes { Mouse = TerminalMouseMode.Press };

        Assert.Equal($"{Esc}[M {(char)43}{(char)38}", TerminalMouseEncoder.Encode(modes, TerminalMouseAction.Press, 0, true, KeyModifiers.None, 10, 5));
        Assert.Null(TerminalMouseEncoder.Encode(modes, TerminalMouseAction.Press, 0, true, KeyModifiers.None, 300, 5));
    }

    [Fact]
    public void NoReportIsSentUnlessTheProgramAskedForTheMouse()
    {
        Assert.Null(TerminalMouseEncoder.Encode(Normal, TerminalMouseAction.Press, 0, true, KeyModifiers.None, 1, 1));
    }

    [Fact]
    public void MovementIsReportedOnlyAsFarAsTheModeWants()
    {
        var press = new TerminalModes { Mouse = TerminalMouseMode.Press, SgrMouse = true };
        var any = new TerminalModes { Mouse = TerminalMouseMode.Motion, SgrMouse = true };

        Assert.Null(TerminalMouseEncoder.Encode(press, TerminalMouseAction.Move, 0, true, KeyModifiers.None, 1, 1));
        Assert.Equal($"{Esc}[<35;2;2M", TerminalMouseEncoder.Encode(any, TerminalMouseAction.Move, 0, false, KeyModifiers.None, 1, 1));
    }

    [Theory]
    [InlineData(0x41, 1)]
    [InlineData(0x6F22, 2)]
    [InlineData(0x1F600, 2)]
    [InlineData(0x0301, 0)]
    [InlineData(0x200D, 0)]
    [InlineData(0xFF21, 2)]
    [InlineData(0x2500, 1)]
    public void CharactersTakeTheColumnsATerminalGivesThem(int codePoint, int columns)
    {
        Assert.Equal(columns, TerminalCharacterWidth.Of(codePoint));
    }
}
