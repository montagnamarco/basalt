using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Basalt.Shell.Controls;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>
/// The terminal panel with a recording stand-in for the pseudo-terminal: what a program's output does to the
/// display, what keys, the wheel, the mouse, the clipboard and the window's size send back.
/// </summary>
public sealed class TerminalViewTests
{
    private const string Esc = "\u001b";

    /// <summary>A pseudo-terminal that records what the panel sends and lets a test play the program's output.</summary>
    internal sealed class RecordingPty : IPtyConnection
    {
        private readonly object _gate = new();
        private readonly List<string> _written = [];
        private readonly List<(int Columns, int Rows)> _resizes = [];

        public bool IsRunning => true;

        public int ProcessId => 4242;

        public int Interrupts { get; private set; }

        public event EventHandler<string>? OutputReceived;

        public event EventHandler<int>? Exited;

        public string Written
        {
            get
            {
                lock (_gate) return string.Concat(_written);
            }
        }

        public IReadOnlyList<(int Columns, int Rows)> Resizes
        {
            get
            {
                lock (_gate) return [.. _resizes];
            }
        }

        public void Play(string output) => OutputReceived?.Invoke(this, output);

        public void Write(string text)
        {
            lock (_gate) _written.Add(text);
        }

        public void Resize(int columns, int rows)
        {
            lock (_gate) _resizes.Add((columns, rows));
        }

        public void Interrupt() => Interrupts++;

        public void Dispose() => Exited?.Invoke(this, 0);
    }

    private sealed class Host : IDisposable
    {
        public Host(double width = 800, double height = 400)
        {
            Pty = new RecordingPty();
            View = new TerminalView(Path.GetTempPath(), () => Pty) { IsMacOs = false };
            Other = new Button { Content = "elsewhere" };
            DockPanel.SetDock(Other, Avalonia.Controls.Dock.Bottom);
            Window = new Window { Width = width, Height = height, Content = new DockPanel { Children = { Other, View } } };
            Window.Show();
            Settle();
        }

        public RecordingPty Pty { get; }

        public TerminalView View { get; }

        /// <summary>Somewhere else for the keyboard focus to go.</summary>
        public Button Other { get; }

        public Window Window { get; }

        /// <summary>Lays out and runs everything queued, including the frame the output asked for.</summary>
        public void Settle()
        {
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Play(string output)
        {
            Pty.Play(output);
            Settle();
        }

        public void Dispose()
        {
            View.Dispose();
            Window.Close();
        }
    }

    [AvaloniaFact]
    public void TheGridTakesTheSizeOfThePanelAndTheProgramIsToldAtOnce()
    {
        using var host = new Host();

        var surface = host.View.Surface;
        Assert.True(surface.Columns > 80, $"only {surface.Columns} columns in an 800 pixel panel");
        Assert.Equal((surface.Columns, surface.Rows), (host.View.Screen.Columns, host.View.Screen.Rows));
        Assert.Equal((surface.Columns, surface.Rows), Assert.Single(host.Pty.Resizes));
    }

    [AvaloniaFact]
    public async Task ADragIsOneResizeAndNoSizeHasNoRowsOrColumns()
    {
        using var host = new Host();
        var first = host.Pty.Resizes.Count;

        for (var width = 780; width > 600; width -= 20)
        {
            host.Window.Width = width;
            host.Settle();
        }

        Assert.Equal(first, host.Pty.Resizes.Count);

        await Task.Delay(150);
        host.Settle();

        Assert.Equal(first + 1, host.Pty.Resizes.Count);
        Assert.All(host.Pty.Resizes, size => Assert.True(size.Columns > 0 && size.Rows > 0));
        Assert.Equal(host.View.Surface.Columns, host.Pty.Resizes[^1].Columns);
        Assert.Equal(host.View.Surface.Columns, host.View.Screen.Columns);
    }

    [AvaloniaFact]
    public void OutputIsShownInPlaceWhenTheProgramRedrawsIt()
    {
        using var host = new Host();

        host.Play($"first\r\nsecond{Esc}[1A{Esc}[2K{Esc}[Gredrawn\r\n");

        Assert.Equal("redrawn", host.View.DisplayedText.Split('\n')[0]);
        Assert.Contains("redrawn", host.View.ScreenText);
        Assert.DoesNotContain("first", host.View.DisplayedText);
    }

    [AvaloniaFact]
    public void ManyWritesAreDrawnOncePerFrame()
    {
        using var host = new Host();
        var framesBefore = host.View.FramesDrawn;

        for (var line = 0; line < 500; line++) host.Pty.Play($"line {line}\r\n");

        Assert.Equal(framesBefore, host.View.FramesDrawn);

        host.Settle();

        Assert.Equal(framesBefore + 1, host.View.FramesDrawn);
        Assert.Contains("line 499", host.View.DisplayedText);
    }

    [AvaloniaFact]
    public void TheProgramsQuestionsAreAnswered()
    {
        using var host = new Host();

        host.Play($"{Esc}[6n{Esc}[c");

        Assert.Contains($"{Esc}[1;1R", host.Pty.Written);
        Assert.Contains($"{Esc}[?62;22c", host.Pty.Written);
    }

    private static void Press(Host host, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        host.View.Focus();
        host.Window.KeyPress(key, RawOf(modifiers), PhysicalKeyOf(key), null);
        host.Window.KeyRelease(key, RawOf(modifiers), PhysicalKeyOf(key), null);
        host.Settle();
    }

    private static PhysicalKey PhysicalKeyOf(Key key) => key switch
    {
        Key.Tab => PhysicalKey.Tab,
        Key.Enter => PhysicalKey.Enter,
        Key.Up => PhysicalKey.ArrowUp,
        Key.Left => PhysicalKey.ArrowLeft,
        Key.C => PhysicalKey.C,
        Key.V => PhysicalKey.V,
        Key.B => PhysicalKey.B,
        Key.F5 => PhysicalKey.F5,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private static RawInputModifiers RawOf(KeyModifiers modifiers)
    {
        var raw = RawInputModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) raw |= RawInputModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Shift)) raw |= RawInputModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Alt)) raw |= RawInputModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Meta)) raw |= RawInputModifiers.Meta;
        return raw;
    }

    [AvaloniaFact]
    public void KeysReachTheProgramAsTheBytesItExpects()
    {
        using var host = new Host();

        Press(host, Key.Tab, KeyModifiers.Shift);
        Press(host, Key.Enter, KeyModifiers.Shift);
        Press(host, Key.Left, KeyModifiers.Control);
        Press(host, Key.F5);

        Assert.Equal($"{Esc}[Z{Esc}\r{Esc}[1;5D{Esc}[15~", host.Pty.Written);
    }

    [AvaloniaFact]
    public void ArrowsFollowTheApplicationCursorMode()
    {
        using var host = new Host();

        host.Play($"{Esc}[?1h");
        Press(host, Key.Up);
        host.Play($"{Esc}[?1l");
        Press(host, Key.Up);

        Assert.Equal($"{Esc}OA{Esc}[A", host.Pty.Written);
    }

    [AvaloniaFact]
    public void ControlCInterruptsWhenNothingIsSelected()
    {
        using var host = new Host();

        Press(host, Key.C, KeyModifiers.Control);

        Assert.Equal(1, host.Pty.Interrupts);
        Assert.Equal("", host.Pty.Written);
    }

    [AvaloniaFact]
    public void TypedTextAndImeTextReachTheProgram()
    {
        using var host = new Host();
        host.View.Focus();

        host.Window.KeyTextInput("ls");
        host.Window.KeyTextInput("\u3053\u3093\u306b\u3061\u306f");

        Assert.Equal("ls\u3053\u3093\u306b\u3061\u306f", host.Pty.Written);
    }

    [AvaloniaFact]
    public void FocusIsReportedOnlyWhenTheProgramAsksForIt()
    {
        using var host = new Host();
        host.View.Focus();
        host.Other.Focus();
        Assert.Equal("", host.Pty.Written);

        host.Play($"{Esc}[?1004h");
        host.View.Focus();
        host.Other.Focus();

        Assert.Equal($"{Esc}[I{Esc}[O", host.Pty.Written);
    }

    private static Point InWindow(Host host, int row, int column)
    {
        var cell = host.View.Surface.CellSize;
        var inSurface = new Point(
            TerminalSurface.ContentPadding.Left + cell.Width * (column + 0.5),
            TerminalSurface.ContentPadding.Top + cell.Height * (row + 0.5));

        return host.View.Surface.TranslatePoint(inSurface, host.Window)!.Value;
    }

    [AvaloniaFact]
    public void DraggingSelectsTextAndTheSelectionCopiesAsOneLine()
    {
        using var host = new Host();
        host.Play("alpha beta\r\ngamma");

        host.Window.MouseDown(InWindow(host, 0, 6), MouseButton.Left);
        host.Window.MouseMove(InWindow(host, 1, 2));
        host.Window.MouseUp(InWindow(host, 1, 2), MouseButton.Left);

        Assert.Equal("beta\ngam", host.View.SelectedText);
    }

    [AvaloniaFact]
    public void DoubleClickSelectsAWordAndTripleClickTheLine()
    {
        using var host = new Host();
        host.Play("one two-three four");

        var point = InWindow(host, 0, 6);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        Assert.Equal("two-three", host.View.SelectedText);

        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        Assert.Equal("one two-three four", host.View.SelectedText);
    }

    [AvaloniaFact]
    public async Task ControlCCopiesWhenTextIsSelectedAndOtherwiseInterrupts()
    {
        using var host = new Host();
        host.Play("copy me");
        var point = InWindow(host, 0, 1);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);

        Press(host, Key.C, KeyModifiers.Control);

        Assert.Equal(0, host.Pty.Interrupts);
        Assert.Equal("copy", await host.Window.Clipboard!.TryGetTextAsync());

        // Copied once: the same keys now stop the program.
        Press(host, Key.C, KeyModifiers.Control);
        Assert.Equal(1, host.Pty.Interrupts);
    }

    [AvaloniaFact]
    public void ACharacterComposedWithAltGrArrivesAsItIs()
    {
        using var host = new Host();
        host.View.FocusInput();

        host.Window.KeyPress(Key.OemOpenBrackets, RawInputModifiers.Control | RawInputModifiers.Alt, PhysicalKey.BracketLeft, "[");
        host.Window.KeyTextInput("[");

        Assert.Equal("[", host.Pty.Written);
    }

    [AvaloniaFact]
    public void ALinkThatCannotBeOpenedIsSaidInTheTerminal()
    {
        using var host = new Host();
        host.View.OpenLink = _ => throw new InvalidOperationException("no browser here");
        host.Play("https://example.com");

        Click(host, 0, 3, KeyModifiers.Control);

        Assert.Contains("no browser here", host.View.ScreenText);
    }

    [AvaloniaFact]
    public async Task PasteIsBracketedWhenAskedAndCannotEndTheBracketEarly()
    {
        using var host = new Host();
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText($"one\ntwo{Esc}[201~three"));
        await host.Window.Clipboard!.SetDataAsync(transfer);

        host.Play($"{Esc}[?2004h");
        Press(host, Key.V, KeyModifiers.Control | KeyModifiers.Shift);
        await Task.Delay(100);
        host.Settle();

        Assert.Equal($"{Esc}[200~one\rtwothree{Esc}[201~", host.Pty.Written);
    }

    [AvaloniaFact]
    public void ControlClickOnALinkOpensOnlyWebAddresses()
    {
        using var host = new Host();
        var opened = new List<Uri>();
        host.View.OpenLink = opened.Add;

        host.Play($"see https://example.com/docs, and {Esc}]8;;file:///etc/passwd{Esc}\\this{Esc}]8;;{Esc}\\ or {Esc}]8;;https://marked.example/x{Esc}\\that{Esc}]8;;{Esc}\\");

        // A detected address, a link the program marked with a file address, one it marked with a web address, and
        // a plain click on the address.
        Click(host, 0, 12, KeyModifiers.Control);
        Click(host, 0, 35, KeyModifiers.Control);
        Click(host, 0, 43, KeyModifiers.Control);
        Click(host, 0, 12, KeyModifiers.None);

        Assert.Equal(["https://example.com/docs", "https://marked.example/x"], opened.Select(uri => uri.AbsoluteUri));
    }

    private static void Click(Host host, int row, int column, KeyModifiers modifiers)
    {
        var point = InWindow(host, row, column);
        host.Window.MouseDown(point, MouseButton.Left, RawOf(modifiers));
        host.Window.MouseUp(point, MouseButton.Left, RawOf(modifiers));
    }

    [AvaloniaFact]
    public void TheWheelScrollsBackAndStaysThereWhileOutputArrives()
    {
        using var host = new Host(800, 200);
        for (var line = 0; line < 100; line++) host.Pty.Play($"line {line}\r\n");
        host.Settle();

        host.Window.MouseWheel(InWindow(host, 2, 2), new Vector(0, 5));
        host.Settle();

        var scrolled = host.View.LinesScrolledBack;
        Assert.True(scrolled >= 15, $"scrolled back only {scrolled} lines");
        var shown = host.View.DisplayedText.Split('\n')[0];

        host.Play("more\r\nmore output\r\n");

        Assert.Equal(shown, host.View.DisplayedText.Split('\n')[0]);

        host.View.Focus();
        host.Window.KeyTextInput("x");
        host.Settle();

        Assert.Equal(0, host.View.LinesScrolledBack);
    }

    [AvaloniaFact]
    public void TheWheelMovesTheCursorInTheAlternateScreenAndReportsWhenTheMouseIsWanted()
    {
        using var host = new Host();
        host.Play($"{Esc}[?1049h");

        host.Window.MouseWheel(InWindow(host, 2, 2), new Vector(0, -1));
        Assert.Equal($"{Esc}[B{Esc}[B{Esc}[B", host.Pty.Written);

        host.Play($"{Esc}[?1000h{Esc}[?1006h");
        host.Window.MouseWheel(InWindow(host, 2, 2), new Vector(0, 1));
        Assert.EndsWith($"{Esc}[<64;3;3M{Esc}[<64;3;3M{Esc}[<64;3;3M", host.Pty.Written);
    }

    [AvaloniaFact]
    public void ClicksAreReportedWhenTheProgramWantsTheMouseAndShiftKeepsThemForSelecting()
    {
        using var host = new Host();
        host.Play($"{Esc}[?1000h{Esc}[?1006hselect me");

        var point = InWindow(host, 0, 3);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        Assert.Equal($"{Esc}[<0;4;1M{Esc}[<0;4;1m", host.Pty.Written);
        Assert.Null(host.View.SelectedText);

        // Elsewhere in the word, so these two presses are not counted with the one above.
        var elsewhere = InWindow(host, 0, 1);
        host.Window.MouseDown(elsewhere, MouseButton.Left, RawInputModifiers.Shift);
        host.Window.MouseUp(elsewhere, MouseButton.Left, RawInputModifiers.Shift);
        host.Window.MouseDown(elsewhere, MouseButton.Left, RawInputModifiers.Shift);
        host.Window.MouseUp(elsewhere, MouseButton.Left, RawInputModifiers.Shift);

        Assert.Equal("select", host.View.SelectedText);
    }

    [AvaloniaFact]
    public void TheHostsMenuEntriesAreAskedForEachTimeTheMenuOpens()
    {
        using var host = new Host();
        var asked = 0;
        host.View.ExtraMenuActions = () =>
        {
            asked++;
            return [new MenuAction("Explain this", () => { })];
        };

        host.View.Surface.RaiseEvent(new ContextRequestedEventArgs());
        host.View.Surface.RaiseEvent(new ContextRequestedEventArgs());

        Assert.Equal(2, asked);
        var headers = host.View.Menu!.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray();
        Assert.Contains("Explain this", headers);
    }

    [AvaloniaFact]
    public void ARedrawnMenuInTheViewAppearsOnce()
    {
        using var host = new Host();

        host.Play(TerminalInkRedrawTests.Recording());

        Assert.Equal(TerminalInkRedrawTests.ExpectedAfterTenPresses(), host.View.ScreenText);
        Assert.Equal(1, host.View.DisplayedText.Split("Do you want to run this command?").Length - 1);
    }
}
