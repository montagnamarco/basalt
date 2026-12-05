using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;

namespace Basalt.Shell.Controls;

/// <summary>
/// Where execution currently is, innermost call first.
///
/// Picking a frame is how the user looks at the state of a caller, so the
/// chosen index is what the variables panel reads from.
/// </summary>
public sealed class CallStackPanel : UserControl
{
    private readonly ListBox _list;
    private readonly EmptyState _empty;
    private readonly ComboBox _threads = new();
    private readonly DockPanel _stack = new();
    private bool _updatingThreads;
    private IReadOnlyList<StackFrame> _frames = [];
    private bool _updatingFrames;

    public CallStackPanel()
    {
        _empty = new EmptyState(Localizer.Get(StringKeys.CallStackEmpty), IconKind.Debug);

        _list = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<StackFrame>((frame, _) => new TextBlock
            {
                Text = Describe(frame),
                FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
                FontSize = PanelMetrics.FontSize
            })
        };

        _list.SelectionChanged += (_, _) =>
        {
            if (!_updatingFrames && _list.SelectedIndex >= 0 && _list.SelectedIndex < _frames.Count)
                FrameSelected?.Invoke(this, _list.SelectedIndex);
        };

        _threads.IsVisible = false;
        _threads.ItemTemplate = new FuncDataTemplate<NetCoreDebugService.StoppedThread>((thread, _) =>
            new TextBlock { Text = thread is null ? "" : $"{thread.Name} ({thread.Id})" });
        Avalonia.Automation.AutomationProperties.SetName(_threads, Localizer.Get(StringKeys.CallStackThread));
        _threads.SelectionChanged += (_, _) =>
        {
            if (!_updatingThreads && _threads.SelectedItem is NetCoreDebugService.StoppedThread thread)
                ThreadSelected?.Invoke(this, thread.Id);
        };
        DockPanel.SetDock(_threads, Avalonia.Controls.Dock.Top);
        _stack.Children.Add(_threads);
        _stack.Children.Add(_list);
        Content = _empty;
    }

    /// <summary>Raised when the user looks at a different frame.</summary>
    public event EventHandler<int>? FrameSelected;

    public event EventHandler<int>? ThreadSelected;

    internal bool CanSelectThread
    {
        set => _threads.IsEnabled = value;
    }

    public void ShowThreads(IReadOnlyList<NetCoreDebugService.StoppedThread> threads, int? selectedThread)
    {
        _updatingThreads = true;
        try
        {
            _threads.ItemsSource = threads;
            _threads.SelectedItem = threads.FirstOrDefault(thread => thread.Id == selectedThread);
            _threads.IsVisible = threads.Count > 1;
        }
        finally
        {
            _updatingThreads = false;
        }
    }

    internal IReadOnlyList<StackFrame> Frames => _frames;

    /// <summary>Which frame the user is looking at; -1 when none.</summary>
    public int SelectedFrame => _list.SelectedIndex;

    private static string Describe(StackFrame? frame)
    {
        if (frame is null) return "";

        return frame.FilePath is null
            ? frame.Method
            : $"{frame.Method}  —  {Path.GetFileName(frame.FilePath)}:{frame.Line}";
    }

    /// <param name="selected">
    /// The frame to put the user in: the innermost, or the first of the program's own when the innermost has
    /// no source. Selected directly, so no other frame's values are read for this stop.
    /// </param>
    public void Show(IReadOnlyList<StackFrame> frames, int selected = 0)
    {
        _frames = frames;
        // Replacing ItemsSource can change selection before the new stop's
        // requested frame is selected. Neither change comes from the user.
        _updatingFrames = true;
        try
        {
            ShowFrames(frames, selected);
        }
        finally
        {
            _updatingFrames = false;
        }
    }

    private void ShowFrames(IReadOnlyList<StackFrame> frames, int selected)
    {
        if (frames.Count == 0)
        {
            _list.SelectedIndex = -1;
            _list.ItemsSource = null;
            Content = _empty;
            return;
        }

        _list.ItemsSource = frames;
        Content = _stack;

        _list.SelectedIndex = selected >= 0 && selected < frames.Count ? selected : 0;
    }

    public void Clear()
    {
        ShowThreads([], null);
        Show([]);
    }

    internal void SelectForTests(int index) => _list.SelectedIndex = index;
}

/// <summary>A variable as the tree shows it, with children fetched on demand.</summary>
public sealed class VariableNode
{
    private readonly Func<VariableNode, Task<IReadOnlyList<VariableNode>>>? _expand;
    private bool _loaded;
    private Task<IReadOnlyList<VariableNode>>? _loadingTask;
    private readonly List<VariableNode> _children = [];

    public VariableNode(
        VariableValue value,
        int reference = 0,
        Func<VariableNode, Task<IReadOnlyList<VariableNode>>>? expand = null)
    {
        Value = value;
        Reference = reference;
        _expand = expand;

        // A tree shows an expander only for an item that has children, and
        // these are fetched when it opens: a placeholder stands in until then.
        if (value.HasChildren && expand is not null) Shown.Add(Placeholder);
    }

    private static readonly VariableNode Placeholder = new(new VariableValue("…", "", "", false));

    public VariableValue Value { get; }

    /// <summary>The debugger's handle for this variable's children.</summary>
    public int Reference { get; }

    public string Display => Value.Type.Length == 0
        ? $"{Value.Name} = {Value.Value}"
        : $"{Value.Name} = {Value.Value}   ({Value.Type})";

    /// <summary>
    /// The children, empty until they are loaded.
    ///
    /// An object's fields are not fetched until it is opened: a deep object
    /// graph would otherwise mean fetching the whole heap to show one frame.
    /// </summary>
    public IReadOnlyList<VariableNode> Children => _children;

    /// <summary>What the tree shows under this node: the children, or a placeholder until they are fetched.</summary>
    internal System.Collections.ObjectModel.ObservableCollection<VariableNode> Shown { get; } = [];

    public bool HasChildren => Value.HasChildren;

    public async Task<IReadOnlyList<VariableNode>> LoadChildrenAsync()
    {
        if (_loaded || _expand is null) return Children;

        // Expansion events can overlap while the adapter is answering. Share
        // that request so reopening an object does not fetch its fields twice.
        var loadingTask = _loadingTask ??= FetchChildrenAsync();

        try
        {
            return await loadingTask.ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_loadingTask, loadingTask))
                _loadingTask = null;
        }
    }

    private async Task<IReadOnlyList<VariableNode>> FetchChildrenAsync()
    {
        // A failed request leaves the placeholder and allows a later retry.
        var children = await _expand!(this).ConfigureAwait(true);
        _children.AddRange(children);
        _loaded = true;

        Shown.Clear();
        foreach (var child in _children)
            Shown.Add(child);

        return Children;
    }
}

/// <summary>The variables of the frame the user is looking at.</summary>
public sealed class VariablesPanel : UserControl
{
    private readonly TreeView _tree;
    private readonly EmptyState _empty;
    private IReadOnlyList<VariableNode> _nodes = [];

    public VariablesPanel()
    {
        _empty = new EmptyState(Localizer.Get(StringKeys.VariablesEmpty), IconKind.Properties);

        _tree = new TreeView
        {
            ItemTemplate = new FuncTreeDataTemplate<VariableNode>(
                (node, _) => new TextBlock
                {
                    Text = node?.Display,
                    FontFamily = new FontFamily("Menlo,Consolas,DejaVu Sans Mono,monospace"),
                    FontSize = PanelMetrics.FontSize
                },
                node => node?.Shown ?? [])
        };

        // Opening a variable is what fetches its fields or elements. Nothing
        // asked for them before, so an array or an object never opened.
        _tree.AddHandler(TreeViewItem.ExpandedEvent, (_, e) =>
        {
            if (e.Source is TreeViewItem { DataContext: VariableNode node })
                Guarded.Run(() => node.LoadChildrenAsync(), _ => { }, "debug");
        });

        Content = _empty;
    }

    internal IReadOnlyList<VariableNode> Nodes => _nodes;

    public void Show(IReadOnlyList<VariableNode> nodes)
    {
        _nodes = nodes;

        if (nodes.Count == 0)
        {
            _tree.ItemsSource = null;
            Content = _empty;
            return;
        }

        _tree.ItemsSource = nodes;
        Content = _tree;
    }

    public void Clear() => Show([]);
}

/// <summary>Every breakpoint in the solution, with a switch for each.</summary>
public sealed class BreakpointsPanel : UserControl
{
    private readonly ItemsControl _list;
    private readonly EmptyState _empty;
    private readonly List<Breakpoint> _breakpoints = [];

    public BreakpointsPanel()
    {
        _empty = new EmptyState(Localizer.Get(StringKeys.BreakpointsEmpty), IconKind.Breakpoint);

        _list = new ItemsControl
        {
            ItemTemplate = new FuncDataTemplate<Breakpoint>((breakpoint, _) => BuildRow(breakpoint))
        };

        Content = _empty;
    }

    /// <summary>Raised when a breakpoint is switched on or off.</summary>
    public event EventHandler<Breakpoint>? Toggled;

    /// <summary>Raised when the user asks to open where a breakpoint is.</summary>
    public event EventHandler<Breakpoint>? Activated;

    /// <summary>Raised when the user asks to change a breakpoint's condition.</summary>
    public event EventHandler<Breakpoint>? ConditionRequested;

    /// <summary>Raised when the user asks to remove a breakpoint.</summary>
    public event EventHandler<Breakpoint>? RemoveRequested;

    internal IReadOnlyList<Breakpoint> Breakpoints => _breakpoints;

    private Control BuildRow(Breakpoint? breakpoint)
    {
        if (breakpoint is null) return new TextBlock();

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = Spacing.Small,
            Margin = new Thickness(Spacing.Small, 2)
        };

        var enabled = new CheckBox { IsChecked = breakpoint.Enabled, VerticalAlignment = VerticalAlignment.Center };
        enabled.IsCheckedChanged += (_, _) => Toggle(breakpoint, enabled.IsChecked == true);

        var label = new TextBlock
        {
            Text = Describe(breakpoint),
            FontSize = PanelMetrics.FontSize,
            VerticalAlignment = VerticalAlignment.Center
        };

        label.DoubleTapped += (_, _) => Activated?.Invoke(this, breakpoint);

        // A condition can be read in the row but not changed there, so the
        // menu is where it is changed: showing one with no way to edit it is
        // the gap this closes.
        var menu = new ContextMenu();

        var edit = new MenuItem
        {
            Header = breakpoint.Condition is { Length: > 0 }
                ? Localizer.Get(StringKeys.BreakpointEditCondition)
                : Localizer.Get(StringKeys.BreakpointAddCondition)
        };

        edit.Click += (_, _) => ConditionRequested?.Invoke(this, breakpoint);

        var goTo = new MenuItem { Header = Localizer.Get(StringKeys.BreakpointGoTo) };
        goTo.Click += (_, _) => Activated?.Invoke(this, breakpoint);

        var remove = new MenuItem { Header = Localizer.Get(StringKeys.BreakpointRemove) };
        remove.Click += (_, _) => RemoveRequested?.Invoke(this, breakpoint);

        menu.ItemsSource = new Control[] { goTo, edit, new Separator(), remove };

        row.ContextMenu = menu;

        row.Children.Add(enabled);
        row.Children.Add(label);

        return row;
    }

    /// <summary>Builds one row, for tests.</summary>
    internal Control BuildRowForTests(Breakpoint breakpoint) => BuildRow(breakpoint);

    /// <summary>Asks for a breakpoint's condition to be edited, for tests.</summary>
    internal void RequestConditionForTests(Breakpoint breakpoint) =>
        ConditionRequested?.Invoke(this, breakpoint);

    /// <summary>Asks for a breakpoint to be removed, for tests.</summary>
    internal void RequestRemoveForTests(Breakpoint breakpoint) =>
        RemoveRequested?.Invoke(this, breakpoint);

    private static string Describe(Breakpoint breakpoint)
    {
        var where = $"{Path.GetFileName(breakpoint.FilePath)}:{breakpoint.Line}";

        return breakpoint.Condition is { Length: > 0 } condition
            ? $"{where}   {string.Format(Localizer.Get(StringKeys.BreakpointWhen), condition)}"
            : where;
    }

    private void Toggle(Breakpoint breakpoint, bool enabled)
    {
        var index = _breakpoints.FindIndex(
            b => b.FilePath == breakpoint.FilePath && b.Line == breakpoint.Line);

        if (index < 0 || _breakpoints[index].Enabled == enabled) return;

        var updated = _breakpoints[index] with { Enabled = enabled };
        _breakpoints[index] = updated;

        Toggled?.Invoke(this, updated);
    }

    public void Show(IReadOnlyList<Breakpoint> breakpoints)
    {
        _breakpoints.Clear();
        _breakpoints.AddRange(breakpoints);

        if (_breakpoints.Count == 0)
        {
            _list.ItemsSource = null;
            Content = _empty;
            return;
        }

        _list.ItemsSource = _breakpoints.ToList();
        Content = _list;
    }

    public void Clear() => Show([]);

    internal void ToggleForTests(Breakpoint breakpoint, bool enabled) => Toggle(breakpoint, enabled);
}
