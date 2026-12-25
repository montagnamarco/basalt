using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Basalt.Shell.Controls;
using Basalt.Workspace.Terminal;

namespace Basalt.Tests;

/// <summary>
/// Changing the size: the grid keeps its text and its cursor, and a real program is told, and answers with the
/// size it now sees.
/// </summary>
public sealed class TerminalResizeTests : IDisposable
{
    private const string Esc = "\u001b";

    private readonly string _root = Directory.CreateTempSubdirectory("basalt-terminal-resize-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string[] RowsOf(TerminalScreen screen)
    {
        var snapshot = screen.Snapshot();

        return [.. Enumerable.Range(0, snapshot.Rows).Select(snapshot.RowText)];
    }

    [Fact]
    public void NarrowingReflowsAWrappedLineAndKeepsTheCursorOnItsCharacter()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("abcdefghijKLM");

        screen.Resize(5, 4);

        Assert.Equal(["abcde", "fghij", "KLM", ""], RowsOf(screen));
        Assert.Equal((2, 3), (screen.Snapshot().CursorRow, screen.Snapshot().CursorColumn));
        Assert.Equal("abcdefghijKLM", screen.Text);

        screen.Write("N");
        Assert.Equal("KLMN", RowsOf(screen)[2]);
    }

    [Fact]
    public void WideningJoinsTheRowsThatWrapped()
    {
        var screen = new TerminalScreen(5, 4);
        screen.Write("abcdefghijKLM");

        screen.Resize(20, 4);

        Assert.Equal("abcdefghijKLM", RowsOf(screen)[0]);
        Assert.Equal((0, 13), (screen.Snapshot().CursorRow, screen.Snapshot().CursorColumn));
    }

    [Fact]
    public void LinesTheProgramBrokeAreNotJoined()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("one\r\ntwo\r\nthree");

        screen.Resize(40, 4);

        Assert.Equal(["one", "two", "three", ""], RowsOf(screen));
    }

    [Fact]
    public void AWideCharacterIsNeverSplitByReflow()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("ab\u6f22\u5b57cd");

        screen.Resize(3, 4);

        var rows = RowsOf(screen);
        Assert.Equal("ab", rows[0]);
        Assert.Equal("\u6f22", rows[1]);
        Assert.Equal("\u5b57c", rows[2]);
        Assert.Equal("ab\u6f22\u5b57cd", screen.Text);
    }

    [Fact]
    public void ShorteningPushesTheTopRowsIntoTheHistoryAndLengtheningBringsThemBack()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("1\r\n2\r\n3\r\n4");

        screen.Resize(10, 2);

        Assert.Equal(["3", "4"], RowsOf(screen));
        Assert.Equal(1, screen.Snapshot().CursorRow);
        Assert.Equal("1\n2\n3\n4", screen.Text);

        screen.Resize(10, 4);

        Assert.Equal(["1", "2", "3", "4"], RowsOf(screen));
        Assert.Equal(3, screen.Snapshot().CursorRow);
    }

    [Fact]
    public void TheAlternateScreenIsCutAndPaddedAndTheMainScreenReflowsBehindIt()
    {
        var screen = new TerminalScreen(10, 4);
        screen.Write("abcdefghijKLM");
        screen.Write($"{Esc}[?1049h{Esc}[Halt screen");

        screen.Resize(6, 3);

        Assert.Equal("alt sc", RowsOf(screen)[0]);

        screen.Write($"{Esc}[?1049l");

        Assert.Equal("abcdefghijKLM", screen.Text);
        Assert.Equal((2, 1), (screen.Snapshot().CursorRow, screen.Snapshot().CursorColumn));
    }

    [Fact]
    public void ASizeBelowOneOrAboveTheLimitIsClamped()
    {
        var screen = new TerminalScreen(10, 4);

        screen.Resize(0, -3);
        Assert.Equal((1, 1), (screen.Columns, screen.Rows));

        screen.Resize(100000, 100000);
        Assert.Equal((TerminalScreen.MaxColumns, TerminalScreen.MaxRows), (screen.Columns, screen.Rows));
    }

    [Fact]
    public void TheScrollbackLimitFollowsTheSize()
    {
        var screen = new TerminalScreen(10, 5) { Scrollback = 20 };
        for (var line = 0; line < 100; line++) screen.Write($"{line}\r\n");

        screen.Resize(10, 15);

        Assert.True(screen.Text.Split('\n').Length <= 20);
    }

    /// <summary>Collects what a connection prints and waits for the lines that hold a size, as "stty size" prints it.</summary>
    private sealed class SizeLog
    {
        private readonly System.Text.StringBuilder _output = new();

        public SizeLog(IPtyConnection pty) =>
            pty.OutputReceived += (_, text) =>
            {
                lock (_output) _output.Append(text);
            };

        public string[] Sizes()
        {
            string text;
            lock (_output) text = _output.ToString();

            return [.. text.Split('\n').Select(line => line.Trim()).Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+ \d+$"))];
        }

        public async Task<string[]> WaitForAsync(int count)
        {
            for (var attempt = 0; attempt < 400 && Sizes().Length < count; attempt++) await Task.Delay(25);

            return Sizes();
        }
    }

    [Fact]
    public async Task ARealProgramSeesTheSizeBeforeAndAfterAResize()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The pseudo-terminal here is the Unix one; ConPTY is covered separately.");

        // The program prints its size when it reads a line, so the size it reports is the one in force at that moment.
        using var pty = new UnixPtyConnection("/bin/sh", ["-c", "read a; stty size; read b; stty size; read c"], _root, columns: 80, rows: 24);
        var log = new SizeLog(pty);

        pty.Write("\n");
        Assert.Equal(["24 80"], await log.WaitForAsync(1));

        pty.Resize(132, 50);
        pty.Write("\n");

        Assert.Equal(["24 80", "50 132"], await log.WaitForAsync(2));
    }

    [Fact]
    public async Task AZeroSizeIsIgnoredAndTheProgramKeepsItsSize()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The pseudo-terminal here is the Unix one; ConPTY is covered separately.");

        using var pty = new UnixPtyConnection("/bin/sh", ["-c", "read a; stty size; read b"], _root, columns: 90, rows: 30);
        var log = new SizeLog(pty);

        pty.Resize(0, 0);
        pty.Resize(120, 0);
        pty.Write("\n");

        Assert.Equal(["30 90"], await log.WaitForAsync(1));
    }

    /// <summary>Lays out and runs what is queued on the interface thread.</summary>
    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    [AvaloniaFact]
    public async Task ThePanelsSizeReachesARealProgramAndAResizeOfThePanelDoes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The pseudo-terminal here is the Unix one; ConPTY is covered separately.");

        var view = new TerminalView(
            _root,
            () => ProgramTerminal.Connect("/bin/sh", ["-c", "read a; stty size; read b; stty size; read c"], _root, null));
        var window = new Window { Width = 700, Height = 300, Content = view };

        try
        {
            window.Show();
            Settle(window);

            var first = (view.Surface.Rows, view.Surface.Columns);
            view.Focus();
            PressEnter(window);

            Assert.True(await WaitForAsync(window, () => SizesPrinted(view).Length >= 1), "the program did not print its size.");
            Assert.Equal($"{first.Rows} {first.Columns}", SizesPrinted(view)[0]);

            window.Width = 420;
            window.Height = 200;
            Settle(window);
            await Task.Delay(200);
            Settle(window);

            var second = (view.Surface.Rows, view.Surface.Columns);
            Assert.NotEqual(first, second);

            PressEnter(window);

            Assert.True(await WaitForAsync(window, () => SizesPrinted(view).Length >= 2), "the program did not print its size again.");
            Assert.Equal($"{second.Rows} {second.Columns}", SizesPrinted(view)[1]);
        }
        finally
        {
            view.Dispose();
            window.Close();
        }
    }

    private static void PressEnter(Window window)
    {
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    }

    private static string[] SizesPrinted(TerminalView view) =>
    [
        .. view.ScreenText.Split('\n')
            .Select(line => line.Trim())
            .Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+ \d+$"))
    ];

    private static async Task<bool> WaitForAsync(Window window, Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            Settle(window);
            if (condition()) return true;

            await Task.Delay(25);
        }

        return condition();
    }
}
