using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Basalt.Shell.Controls;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>
/// The terminal drawn: cells rasterised headless and read back as pixels, since a claim about colours, selection
/// and joined lines is only true if it shows on the screen.
/// </summary>
public sealed class TerminalSurfaceTests
{
    private const string Esc = "\u001b";
    private const double WindowWidth = 400;

    private static readonly Color Background = Color.FromRgb(0x20, 0x20, 0x40);
    private static readonly Color Foreground = Color.FromRgb(0xE0, 0xE0, 0xE0);
    private static readonly Color SelectionBackground = Color.FromRgb(0xAA, 0x33, 0x99);
    private static readonly Color SelectionForeground = Color.FromRgb(0xFF, 0xFF, 0xFF);

    private static TerminalPalette Palette() => new(Background, Foreground, SelectionBackground, SelectionForeground);

    /// <summary>A surface in a window with the given output on screen, rendered to a bitmap.</summary>
    private sealed class Drawing : IDisposable
    {
        private readonly Window _window;

        public Drawing(
            string output,
            TerminalPosition? selectionStart = null,
            TerminalPosition? selectionEnd = null,
            bool focused = true)
        {
            Screen = new TerminalScreen(20, 6);
            Screen.Write(output);

            Surface = new TerminalSurface { Palette = Palette() };
            _window = new Window { Width = WindowWidth, Height = 200, Content = Surface };
            _window.Show();
            Dispatcher.UIThread.RunJobs();

            Snapshot = Screen.Snapshot();
            Surface.Present(Snapshot, selectionStart, selectionEnd, focused);
            Dispatcher.UIThread.RunJobs();

            Frame = _window.CaptureRenderedFrame()!;
        }

        public TerminalScreen Screen { get; }

        public TerminalSurface Surface { get; }

        public TerminalSnapshot Snapshot { get; }

        public Avalonia.Media.Imaging.WriteableBitmap Frame { get; }

        /// <summary>The colour of the pixel at a point of the surface, given in device-independent pixels.</summary>
        public Color PixelAt(double x, double y)
        {
            var scale = Frame.PixelSize.Width / WindowWidth;
            var pixel = new byte[4];
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixel, System.Runtime.InteropServices.GCHandleType.Pinned);

            try
            {
                Frame.CopyPixels(new PixelRect((int)(x * scale), (int)(y * scale), 1, 1), handle.AddrOfPinnedObject(), 4, 4);
            }
            finally
            {
                handle.Free();
            }

            var redFirst = Frame.Format == Avalonia.Platform.PixelFormats.Rgba8888;

            return redFirst ? Color.FromRgb(pixel[0], pixel[1], pixel[2]) : Color.FromRgb(pixel[2], pixel[1], pixel[0]);
        }

        public double Left(int column) => TerminalSurface.ContentPadding.Left + column * Surface.CellSize.Width;

        public double Top(int row) => TerminalSurface.ContentPadding.Top + row * Surface.CellSize.Height;

        /// <summary>A point inside a cell that no glyph reaches: one pixel in from its top left corner.</summary>
        public Color CornerOf(int row, int column) => PixelAt(Left(column) + 1.5, Top(row) + 1.5);

        public Color CenterOf(int row, int column) =>
            PixelAt(Left(column) + Surface.CellSize.Width / 2, Top(row) + Surface.CellSize.Height / 2);

        public void Dispose() => _window.Close();
    }

    private static string Name(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    [AvaloniaFact]
    public void TheDefaultBackgroundFillsTheSurface()
    {
        using var drawing = new Drawing("");

        Assert.Equal(Name(Background), Name(drawing.PixelAt(200, 150)));
    }

    [AvaloniaFact]
    public void AColouredCellIsDrawnInItsColour()
    {
        using var drawing = new Drawing($"{Esc}[41m {Esc}[0m{Esc}[48;2;10;200;30m {Esc}[0m{Esc}[38;2;0;255;0m\u2588{Esc}[0m \u2588");

        var red = Palette().Resolve(TerminalColor.FromIndex(1), foreground: false);

        Assert.Equal(Name(red), Name(drawing.CornerOf(0, 0)));
        Assert.Equal("#0AC81E", Name(drawing.CornerOf(0, 1)));
        Assert.Equal("#00FF00", Name(drawing.CenterOf(0, 2)));
        Assert.Equal(Name(Background), Name(drawing.CornerOf(0, 3)));
        Assert.Equal(Name(Foreground), Name(drawing.CenterOf(0, 4)));
    }

    [AvaloniaFact]
    public void InverseSwapsTheColoursAndFaintBlendsTowardTheBackground()
    {
        using var drawing = new Drawing($"{Esc}[7m {Esc}[0m{Esc}[2m\u2588{Esc}[0m");

        Assert.Equal(Name(Foreground), Name(drawing.CornerOf(0, 0)));
        Assert.Equal(Name(TerminalPalette.Blend(Foreground, Background, 0.5)), Name(drawing.CenterOf(0, 1)));
    }

    [AvaloniaFact]
    public void TextIsDrawnInTheCellsItBelongsTo()
    {
        using var drawing = new Drawing("   MMM");

        Assert.Equal(Name(Background), Name(drawing.CenterOf(0, 1)));

        var inked = false;
        for (var y = drawing.Top(0); y < drawing.Top(1) && !inked; y++)
        {
            for (var x = drawing.Left(4); x < drawing.Left(5); x++)
            {
                if (drawing.PixelAt(x, y) != Background) inked = true;
            }
        }

        Assert.True(inked, "the letter in the fifth column left no pixel.");
    }

    [AvaloniaFact]
    public void ASelectedCellIsDrawnInTheSelectionColours()
    {
        var line = 0L;
        using var drawing = new Drawing(
            "      ",
            new TerminalPosition(line, 2),
            new TerminalPosition(line, 3));

        Assert.Equal(Name(Background), Name(drawing.CornerOf(0, 1)));
        Assert.Equal(Name(SelectionBackground), Name(drawing.CornerOf(0, 2)));
        Assert.Equal(Name(SelectionBackground), Name(drawing.CornerOf(0, 3)));
        Assert.Equal(Name(Background), Name(drawing.CornerOf(0, 4)));
    }

    [AvaloniaFact]
    public void ASelectionReachingIntoTheNextRowSelectsTheWholeRowBetween()
    {
        using var drawing = new Drawing($"{Esc}[?25l", new TerminalPosition(0, 1), new TerminalPosition(2, 0));

        Assert.Equal(Name(Background), Name(drawing.CornerOf(0, 0)));
        Assert.Equal(Name(SelectionBackground), Name(drawing.CornerOf(0, 2)));
        Assert.Equal(Name(SelectionBackground), Name(drawing.CornerOf(1, 10)));
        Assert.Equal(Name(SelectionBackground), Name(drawing.CornerOf(2, 0)));
        Assert.Equal(Name(Background), Name(drawing.CornerOf(2, 1)));
    }

    [AvaloniaFact]
    public void BoxDrawingLinesJoinFromRowToRow()
    {
        using var drawing = new Drawing("   \u2502\r\n   \u2502\r\n   \u2575\u2500\u2500\u250c\u2500\u2510");

        // The line's exact column depends on how the cell's middle rounds to device pixels: look for it next to the middle.
        var middle = drawing.Left(3) + drawing.Surface.CellSize.Width / 2;
        var boundary = drawing.Top(1);
        var line = Enumerable.Range(-3, 7)
            .Select(offset => middle + offset)
            .FirstOrDefault(x => drawing.PixelAt(x, boundary - 1) == Foreground);

        Assert.NotEqual(0, line);

        // No row of pixels between the cells of the column is left in the background colour.
        foreach (var edge in new[] { drawing.Top(1), drawing.Top(2) })
        {
            Assert.Equal(Name(Foreground), Name(drawing.PixelAt(line, edge - 1)));
            Assert.Equal(Name(Foreground), Name(drawing.PixelAt(line, edge)));
        }

        // And across: the line runs through the border between neighbouring cells.
        var centre = drawing.Top(2) + drawing.Surface.CellSize.Height / 2;
        var across = Enumerable.Range(-3, 7)
            .Select(offset => centre + offset)
            .FirstOrDefault(y => drawing.PixelAt(drawing.Left(5) - 1, y) == Foreground);

        Assert.NotEqual(0, across);
        Assert.Equal(Name(Foreground), Name(drawing.PixelAt(drawing.Left(5), across)));
    }

    [AvaloniaFact]
    public void ABlockCursorFillsItsCellWhileTheTerminalHasTheKeyboardAndOutlinesItOtherwise()
    {
        using var focused = new Drawing("ab");
        using var idle = new Drawing("ab", focused: false);

        Assert.Equal(Name(Foreground), Name(focused.CenterOf(0, 2)));
        Assert.Equal(Name(Background), Name(idle.CenterOf(0, 2)));
        Assert.NotEqual(Name(Background), Name(idle.PixelAt(idle.Left(2) + 0.5, idle.Top(0) + idle.Surface.CellSize.Height / 2)));
    }

    [AvaloniaFact]
    public void AHiddenCursorIsNotDrawn()
    {
        using var drawing = new Drawing($"ab{Esc}[?25l");

        Assert.Equal(Name(Background), Name(drawing.CenterOf(0, 2)));
    }

    [AvaloniaFact]
    public void ABarCursorIsNarrowAndAnUnderlineCursorIsLow()
    {
        using var bar = new Drawing($"ab{Esc}[6 q");
        using var underline = new Drawing($"ab{Esc}[4 q");

        Assert.Equal(Name(Foreground), Name(bar.CornerOf(0, 2)));
        Assert.Equal(Name(Background), Name(bar.PixelAt(bar.Left(2) + bar.Surface.CellSize.Width - 1, bar.Top(0) + 4)));

        Assert.Equal(Name(Background), Name(underline.CornerOf(0, 2)));
        Assert.Equal(Name(Foreground), Name(underline.PixelAt(underline.Left(2) + 2, underline.Top(1) - 1)));
    }

    [AvaloniaFact]
    public void AWideCharacterCoversTwoColumnsAndTheNextTextStaysInItsColumn()
    {
        using var drawing = new Drawing($"{Esc}[?25l\u6f22{Esc}[41m {Esc}[0m");

        var red = Palette().Resolve(TerminalColor.FromIndex(1), foreground: false);

        Assert.Equal(Name(red), Name(drawing.CornerOf(0, 2)));
        Assert.Equal(Name(Background), Name(drawing.CornerOf(0, 3)));
    }

    [AvaloniaFact]
    public void TheGridFollowsTheSizeOfTheControlAndTheFont()
    {
        using var drawing = new Drawing("");

        var columns = (int)Math.Floor((WindowWidth - TerminalSurface.ContentPadding.Left - TerminalSurface.ContentPadding.Right)
                                      / drawing.Surface.CellSize.Width);
        Assert.Equal(columns, drawing.Surface.Columns);

        drawing.Surface.SetFontSize(24);

        Assert.True(drawing.Surface.Columns < columns);
    }

    [Theory]
    [InlineData(0xFFFFFF)]
    [InlineData(0x1F1F1F)]
    [InlineData(0x002B36)]
    [InlineData(0xFDF6E3)]
    public void EveryColourOfThePaletteIsReadableOnTheBackgroundItIsUsedOn(int background)
    {
        var color = Color.FromRgb((byte)(background >> 16), (byte)(background >> 8), (byte)background);
        var palette = new TerminalPalette(color, Colors.Gray, Colors.Blue, Colors.White);
        var dark = Luminance(color) < 0.18;

        for (var index = 0; index < 16; index++)
        {
            // Black on a dark background is invisible in every terminal; programs that print it give it a background.
            if (dark && index == 0) continue;

            var ratio = Contrast(palette.Resolve(TerminalColor.FromIndex(index), foreground: true), color);
            Assert.True(ratio >= 2.9, $"colour {index} has a contrast of {ratio:0.0} on #{background:X6}");
        }
    }

    [Fact]
    public void The256ColourPaletteHasTheCubeAndTheGreys()
    {
        var palette = Palette();

        Assert.Equal("#000000", Name(palette.Resolve(TerminalColor.FromIndex(16), foreground: true)));
        Assert.Equal("#FFFFFF", Name(palette.Resolve(TerminalColor.FromIndex(231), foreground: true)));
        Assert.Equal("#FF0000", Name(palette.Resolve(TerminalColor.FromIndex(196), foreground: true)));
        Assert.Equal("#080808", Name(palette.Resolve(TerminalColor.FromIndex(232), foreground: true)));
        Assert.Equal("#EEEEEE", Name(palette.Resolve(TerminalColor.FromIndex(255), foreground: true)));
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var scaled = value / 255.0;

            return scaled <= 0.03928 ? scaled / 12.92 : Math.Pow((scaled + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static double Contrast(Color first, Color second)
    {
        var lighter = Math.Max(Luminance(first), Luminance(second));
        var darker = Math.Min(Luminance(first), Luminance(second));

        return (lighter + 0.05) / (darker + 0.05);
    }
}
