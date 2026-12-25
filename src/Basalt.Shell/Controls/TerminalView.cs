using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Workspace.Terminal;

namespace Basalt.Shell.Controls;

/// <summary>
/// A terminal panel backed by a real pseudo-terminal.
///
/// Keystrokes go straight to the child process rather than through a separate
/// input box: that is what lets the shell draw its own prompt, complete with
/// Tab, recall history with the arrow keys, and run full-screen programs.
/// </summary>
public sealed partial class TerminalView : UserControl, IDisposable
{
    /// <summary>How long a resize waits for the next one before it is applied, so dragging a splitter is one resize.</summary>
    private static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Lines the wheel scrolls for one notch.</summary>
    private const int WheelLinesPerNotch = 3;

    private readonly IPtyConnection _pty;
    private readonly TerminalScreen _screen = new();
    private readonly TerminalSurface _surface = new();
    private readonly ScrollBar _scrollBar;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _holdTimer;
    private bool _disposed;

    // Output arrives on the reader thread and any amount of it is drawn once per frame: this is set while a frame
    // is queued.
    private int _frameQueued;

    // The line the view is held on while the person reads back, or null while it follows the program.
    private long? _pinnedTopLine;
    private TerminalSnapshot? _drawn;
    private int _framesDrawn;
    private bool _updatingScrollBar;
    private double _wheelRemainder;
    private int _appliedColumns;
    private int _appliedRows;

    private TerminalPosition? _selectionStart;
    private TerminalPosition? _selectionEnd;
    private bool _selectionInAlternateScreen;
    private TerminalPosition? _pressedAt;
    private bool _selecting;
    private bool _reportingMouse;
    private int _heldButton;
    private (int Row, int Column)? _lastReportedCell;
    private string? _pendingOptionKey;
    private bool _altHeld;

    // The exit is raised on a threadpool thread, and subscribed to on the interface thread: the lock makes the
    // handoff between them whole (see ProcessExited).
    private readonly Lock _exitGate = new();
    private EventHandler<int>? _processExited;
    private int? _exitCode;

    /// <summary>
    /// Opens a terminal.
    ///
    /// An empty <paramref name="shell"/> uses the user's login shell, which is
    /// what they expect from a terminal they did not configure.
    /// </summary>
    public TerminalView(string workingDirectory, string shell = "")
        : this(workingDirectory, shell, () => CreateConnection(workingDirectory, shell))
    {
    }

    /// <summary>
    /// Opens a terminal that runs the program <paramref name="connect"/> starts, rather than a shell.
    ///
    /// Everything else is the shell terminal: the same panel, the same keys, the same exit line. Only the
    /// process behind it differs, which is why the caller supplies the connection.
    /// </summary>
    public TerminalView(string workingDirectory, Func<IPtyConnection> connect)
        : this(workingDirectory, "", connect)
    {
    }

    private TerminalView(string workingDirectory, string shell, Func<IPtyConnection> connect)
    {
        WorkingDirectory = workingDirectory;
        Shell = shell;

        _scrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            Minimum = 0,
            SmallChange = 1,
            AllowAutoHide = false
        };

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        layout.Children.Add(_surface);
        layout.Children.Add(_scrollBar);
        Grid.SetColumn(_scrollBar, 1);

        Content = layout;
        Focusable = true;

        _resizeTimer = new DispatcherTimer(ResizeDelay, DispatcherPriority.Normal, (_, _) => ApplyGridSize());
        _resizeTimer.Stop();
        _holdTimer = new DispatcherTimer(DispatcherPriority.Normal);
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            RequestFrame();
        };

        BuildContextMenu();

        _screen.Changed += OnScreenChanged;
        _screen.Reply += OnScreenReply;
        _surface.GridSizeChanged += OnGridSizeChanged;
        _scrollBar.ValueChanged += OnScrollBarChanged;

        try
        {
            _pty = connect();
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException
                                       or System.ComponentModel.Win32Exception)
        {
            // Said in the panel rather than thrown from a constructor on the
            // interface thread, which took the whole IDE down.
            _pty = new UnavailablePtyConnection(ex.Message);
            _screen.Write(Localizer.Get(StringKeys.TerminalCouldNotStart, ex.Message));
        }

        _pty.OutputReceived += OnOutputReceived;
        _pty.Exited += OnExited;

        // Typing anywhere in the panel goes to the terminal.
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel);
        GotFocus += (_, _) => OnFocusChanged(true);
        LostFocus += (_, _) => OnFocusChanged(false);
        ActualThemeVariantChanged += (_, _) => ApplyTheme();

        _surface.PointerPressed += OnPointerPressed;
        _surface.PointerMoved += OnPointerMoved;
        _surface.PointerReleased += OnPointerReleased;
        _surface.PointerWheelChanged += OnPointerWheelChanged;

        InputMethod.SetIsInputMethodEnabled(this, true);
        ApplyTheme();
        RequestFrame();
    }

    public string WorkingDirectory { get; }

    /// <summary>The shell this terminal was started with, empty for the default.</summary>
    public string Shell { get; } = "";

    /// <summary>Tab caption, taken from the working directory.</summary>
    public string Title => Path.GetFileName(
        WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    /// <summary>
    /// Raised after Close Terminal has ended this terminal's shell.
    ///
    /// The view cannot remove its own tool: only the window's dock factory can,
    /// as the title bar's close does. The host (MainWindow) must subscribe and
    /// call <c>IFactory.CloseDockable</c> on the <c>TerminalTool</c> whose
    /// content is this view. The sender is the terminal.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// Raised when the process this terminal runs has exited, after the exit line is written. The exit code is
    /// the process's own. It is not raised when this terminal is disposed, because the process was then ended
    /// on purpose and the host hears of that through <see cref="Released"/>.
    /// </summary>
    /// <remarks>
    /// A process can exit before anyone subscribes: the terminal starts it when it is built, and the host may
    /// only attach afterwards. A subscriber that comes after the exit is told at once, with the exit code, so the
    /// exit cannot be missed. Each subscriber is told once.
    /// </remarks>
    public event EventHandler<int>? ProcessExited
    {
        add
        {
            int? exited;
            lock (_exitGate)
            {
                _processExited += value;
                exited = _exitCode;
            }

            if (exited is { } code) value?.Invoke(this, code);
        }
        remove
        {
            lock (_exitGate) _processExited -= value;
        }
    }

    /// <summary>
    /// Raised as the terminal is disposed, before its process is ended. The process is still alive then, so a host
    /// that runs a program can end the program's whole tree here: ending only the child the terminal holds would
    /// leave the programs it started running.
    /// </summary>
    public event EventHandler? Closing;

    /// <summary>
    /// Raised once the terminal has been disposed, which is when its tab closes. The process is already gone
    /// by then, so a host waiting on it can stop waiting.
    /// </summary>
    public event EventHandler? Released;

    /// <summary>The operating system's id for the process, or -1 when none was started.</summary>
    public int ProcessId => _pty.ProcessId;

    /// <summary>
    /// Entries the host adds to the context menu, below Paste. Asked each time the menu opens, so they can depend on
    /// what is selected then.
    /// </summary>
    public Func<IReadOnlyList<MenuAction>>? ExtraMenuActions { get; set; }

    /// <summary>The text that is selected, or null when nothing is.</summary>
    public string? SelectedText
    {
        get
        {
            if (_selectionStart is not { } start || _selectionEnd is not { } end) return null;

            var text = _screen.ExtractText(start, end);

            return text.Length == 0 ? null : text;
        }
    }

    /// <summary>
    /// Opens an address the person Ctrl- or Cmd-clicked. Only http and https addresses reach it. A test replaces it
    /// so that no browser opens.
    /// </summary>
    public Action<Uri> OpenLink { get; set; } = DefaultOpenLink;

    /// <summary>True on macOS, where Option composes characters and Cmd is the shortcut key. A test sets it to exercise the other platforms.</summary>
    internal bool IsMacOs { get; set; } = OperatingSystem.IsMacOS();

    internal ContextMenu? Menu => _surface.ContextMenu;

    /// <summary>The control that draws the cells.</summary>
    internal TerminalSurface Surface => _surface;

    /// <summary>The model behind the display, for tests.</summary>
    internal TerminalScreen Screen => _screen;

    /// <summary>The rows on view as text, one per line, as the last frame drew them. Lags the model by one dispatch.</summary>
    internal string DisplayedText
    {
        get
        {
            if (_drawn is not { } snapshot) return "";

            return string.Join('\n', Enumerable.Range(0, snapshot.Rows).Select(snapshot.RowText));
        }
    }

    /// <summary>How many frames have been drawn, which a test uses to show that output is drawn once per frame.</summary>
    internal int FramesDrawn => _framesDrawn;

    /// <summary>Lines the view is scrolled back from the newest; 0 while it follows the program.</summary>
    internal long LinesScrolledBack => _drawn is { } snapshot ? snapshot.LiveTopLine - snapshot.TopLine : 0;

    /// <summary>Lines of history above the rows on view.</summary>
    internal long HistoryLines => _drawn is { } snapshot ? snapshot.LiveTopLine - snapshot.OldestLine : 0;

    /// <summary>
    /// Builds the menu.
    ///
    /// Each entry does its work here, in the view that owns the text and the
    /// shell. Copying needs a selection; the rest always apply, since a
    /// terminal can always be cleared or closed.
    /// </summary>
    private void BuildContextMenu()
    {
        List<MenuAction> actions =
        [
            new(Localizer.Get(StringKeys.TerminalCopy), () => Guarded.Run(CopySelectionAsync, ReportFailure, "terminal copy"))
                { IsAvailable = () => SelectedText is not null },
            new(Localizer.Get(StringKeys.TerminalPaste), () => Guarded.Run(PasteAsync, ReportFailure, "terminal paste"))
        ];

        if (ExtraMenuActions?.Invoke() is { Count: > 0 } extra)
        {
            actions.Add(MenuAction.Separator);
            actions.AddRange(extra);
        }

        actions.Add(MenuAction.Separator);
        actions.Add(new(Localizer.Get(StringKeys.TerminalClear), Clear));
        actions.Add(MenuAction.Separator);
        actions.Add(new(Localizer.Get(StringKeys.TerminalCloseTerminal), RequestClose));

        _surface.ContextMenu = ContextMenus.Build(actions);
    }

    /// <summary>Rebuilds the menu just before it opens, so the host's entries reflect the moment it is opened.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e) => BuildContextMenu();

    /// <summary>
    /// Ends the shell, then asks the host to remove the terminal.
    ///
    /// The shell is ended here rather than by the host, so the process is gone
    /// even if the host does not remove the tool.
    /// </summary>
    private void RequestClose()
    {
        Dispose();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Said in the panel, where the person is looking, when a menu action fails.</summary>
    private void ReportFailure(string message) => _screen.Write($"\r\n{message}\r\n");

    public bool IsRunning => _pty.IsRunning;

    /// <summary>Text currently shown, escape sequences already interpreted.</summary>
    public string ScreenText => _screen.Text;

    /// <summary>
    /// Starts the shell.
    ///
    /// A configured shell that does not exist falls back to the default rather
    /// than failing: a typo in a setting should not leave the user without a
    /// terminal at all.
    /// </summary>
    private static IPtyConnection CreateConnection(string workingDirectory, string shell)
    {
        var chosen = shell.Length > 0 && File.Exists(shell) ? shell : DefaultShell();

        if (OperatingSystem.IsWindows())
        {
            // cmd.exe, PowerShell and pwsh do not understand "-i": on Windows
            // a console session is interactive by default, and cmd.exe treats
            // an unknown switch as the name of a file to run.
            return new WindowsPtyConnection(chosen, [], workingDirectory);
        }

        // An interactive login shell prints a prompt and reads its startup
        // files, which is what makes the panel behave like a real terminal.
        return new UnixPtyConnection(chosen, ["-i"], workingDirectory, runsShell: true);
    }

    /// <summary>The user's configured shell, falling back to a POSIX default.</summary>
    public static string DefaultShell()
    {
        if (OperatingSystem.IsWindows())
            return Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";

        var shell = Environment.GetEnvironmentVariable("SHELL");
        return string.IsNullOrWhiteSpace(shell) ? "/bin/sh" : shell;
    }

    private static void DefaultOpenLink(Uri address) =>
        System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    private void OnOutputReceived(object? sender, string text) => _screen.Write(text);

    private void OnScreenReply(object? sender, string reply) => _pty.Write(reply);

    private void OnScreenChanged(object? sender, EventArgs e) => RequestFrame();

    /// <summary>
    /// Asks for the display to be redrawn. However much output arrives before the interface thread gets to it, one
    /// frame is drawn for all of it.
    /// </summary>
    private void RequestFrame()
    {
        if (Interlocked.Exchange(ref _frameQueued, 1) == 1) return;

        Dispatcher.UIThread.Post(DrawFrame, DispatcherPriority.Render);
    }

    private void DrawFrame()
    {
        // Cleared first: output that arrives while the frame is built asks for the next one.
        Volatile.Write(ref _frameQueued, 0);

        if (_disposed) return;

        var snapshot = _screen.Snapshot(_pinnedTopLine);

        if (snapshot.IsLive) _pinnedTopLine = null;

        DropStaleSelection(snapshot);

        _drawn = snapshot;
        _framesDrawn++;
        _surface.Present(snapshot, _selectionStart, _selectionEnd, IsKeyboardFocusWithin);
        UpdateScrollBar(snapshot);

        // A held display is released by the clock, not by output, so a frame is asked for when the hold runs out.
        if (!snapshot.IsHeld) return;

        _holdTimer.Interval = _screen.SynchronizedUpdateTimeout + TimeSpan.FromMilliseconds(20);
        _holdTimer.Start();
    }

    /// <summary>A selection does not survive the lines it covers being dropped, or the screen it was made on being left.</summary>
    private void DropStaleSelection(TerminalSnapshot snapshot)
    {
        if (_selectionStart is not { } start) return;

        var left = snapshot.Modes.AlternateScreen != _selectionInAlternateScreen;

        if (left || start.Line < snapshot.OldestLine) ClearSelection();
    }

    private void UpdateScrollBar(TerminalSnapshot snapshot)
    {
        _updatingScrollBar = true;

        try
        {
            _scrollBar.Maximum = snapshot.LiveTopLine - snapshot.OldestLine;
            _scrollBar.ViewportSize = snapshot.Rows;
            _scrollBar.LargeChange = Math.Max(1, snapshot.Rows - 1);
            _scrollBar.Value = snapshot.TopLine - snapshot.OldestLine;
        }
        finally
        {
            _updatingScrollBar = false;
        }
    }

    private void OnGridSizeChanged(object? sender, EventArgs e)
    {
        if (_surface.Columns < 1 || _surface.Rows < 1) return;

        // The first size known is applied at once: the program started with a guess. After that a drag produces
        // many sizes, and only the last one is worth a resize and the redraw it makes the program do.
        if (_appliedColumns == 0)
        {
            ApplyGridSize();
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private const int MinimumColumns = 20;

    private void ApplyGridSize()
    {
        _resizeTimer.Stop();

        // Narrower than this the panel is being folded away, not used. Laying the history out in slivers would
        // push most of it past the limit on lines, for good.
        var columns = _surface.Columns < 1 ? 0 : Math.Max(MinimumColumns, _surface.Columns);
        var rows = _surface.Rows;

        if (_disposed || columns < 1 || rows < 1) return;
        if (columns == _appliedColumns && rows == _appliedRows) return;

        _appliedColumns = columns;
        _appliedRows = rows;

        // The screen first, so the program's redraw after the signal finds the grid already the new size.
        _screen.Resize(columns, rows);
        _pty.Resize(columns, rows);
        ClearSelection();
        RequestFrame();
    }

    private void ApplyTheme()
    {
        var palette = TerminalPalette.For(this);
        _surface.Palette = palette;

        _screen.SetDefaultColors(ToRgb(palette.Foreground), ToRgb(palette.Background));
        RequestFrame();
    }

    private static int ToRgb(Avalonia.Media.Color color) => (color.R << 16) | (color.G << 8) | color.B;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Theme resources are only found once the control is in the tree.
        ApplyTheme();
    }

    private void OnFocusChanged(bool focused)
    {
        if (_disposed) return;

        if (_screen.Modes.FocusReporting) _pty.Write(focused ? "\u001b[I" : "\u001b[O");

        RequestFrame();
    }

    private void OnExited(object? sender, int exitCode)
    {
        // Recorded and read under one lock with the subscriptions, so a subscriber either sees this exit as an
        // invocation or as the replay on subscription, and never both.
        EventHandler<int>? subscribers;
        lock (_exitGate)
        {
            _exitCode = exitCode;
            subscribers = _processExited;
        }

        _screen.Write($"\r\n{Localizer.Get(StringKeys.TerminalProcessExited, exitCode)}\r\n");
        subscribers?.Invoke(this, exitCode);
    }

    /// <summary>Gives the terminal keyboard focus.</summary>
    public void FocusInput() => Focus();

    public void Clear()
    {
        _screen.Clear();
        _pinnedTopLine = null;
        ClearSelection();
    }

    public void Dispose()
    {
        if (_disposed) return;

        // Before the flag is set: a host ending its program here asks the terminal whether it is still running.
        Closing?.Invoke(this, EventArgs.Empty);
        _disposed = true;

        _resizeTimer.Stop();
        _holdTimer.Stop();
        _pty.OutputReceived -= OnOutputReceived;
        _pty.Exited -= OnExited;
        _screen.Changed -= OnScreenChanged;
        _screen.Reply -= OnScreenReply;
        _pty.Dispose();

        Released?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Applies the user's settings to this terminal.
    ///
    /// The shell is not changed on a running session: the terminal the user is
    /// working in would have to be killed, which is not what changing a
    /// setting should do. New terminals pick it up.
    /// </summary>
    public void ApplySettings(Basalt.Core.Settings.IdeSettings settings)
    {
        _surface.SetFontSize(settings.Terminal.FontSize);

        // Takes effect on the lines already shown: shrinking drops the oldest.
        _screen.Scrollback = settings.Terminal.ScrollbackLines;
    }
}
