using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.VisualTree;

namespace System.Windows.Forms.Internal.Hosting;

/// <summary>Exposes the drawn controls through Avalonia's platform accessibility bridge.</summary>
internal sealed class FormsAutomationPeer : ControlAutomationPeer, IInvokeProvider, IValueProvider, IToggleProvider, IEmbeddedRootProvider
{
    private readonly FormsCanvas _canvas;
    private readonly FormsAutomationPeer _rootPeer;
    private readonly AccessibleObject _accessible;
    private readonly ConditionalWeakTable<AccessibleObject, FormsAutomationPeer> _peers;
    private readonly List<FormsAutomationPeer> _children = [];
    private readonly Avalonia.Controls.Control? _visualOwner;
    private readonly ControlEventHandler _treeChanged;
    private readonly EventHandler _visibilityChanged;
    private readonly EventHandler _textChanged;
    private readonly EventHandler _childVisibilityChanged;
    private readonly EventHandler _checkStateChanged;
    private readonly EventHandler _focusChanged;
    private readonly Control? _focusWindow;
    private readonly Action<AccessibleEvents, int> _notification;
    private readonly HashSet<Control> _observedChildren = [];
    private bool _disposed;

    public event EventHandler? FocusChanged;

    internal FormsAutomationPeer(FormsCanvas canvas)
        : this(canvas, canvas.Root.AccessibilityObject, new(), canvas, null)
    {
    }

    private FormsAutomationPeer(FormsCanvas canvas, AccessibleObject accessible,
        ConditionalWeakTable<AccessibleObject, FormsAutomationPeer> peers, Avalonia.Controls.Control owner,
        FormsAutomationPeer? rootPeer) : base(owner)
    {
        _canvas = canvas;
        _rootPeer = rootPeer ?? this;
        _accessible = accessible;
        _peers = peers;
        _visualOwner = owner == canvas ? null : owner;
        _treeChanged = (_, _) =>
        {
            SynchronizeChildren();
            InvalidateChildren();
        };
        _visibilityChanged = (_, _) =>
        {
            SynchronizeChildren();
            InvalidateChildren();
            if (GetParent() is FormsAutomationPeer parent)
            {
                parent.SynchronizeChildren();
                parent.InvalidateChildren();
            }
        };
        _textChanged = (_, _) =>
        {
            RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, GetName());
            if (GetProvider<IValueProvider>() is { } value)
                RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, null, value.Value);
        };
        _checkStateChanged = (_, _) => NotifyPropertyChange(AccessibleEvents.StateChange);
        _focusChanged = (_, _) => NotifyFocus();
        _notification = NotifyClients;
        _childVisibilityChanged = (_, _) =>
        {
            SynchronizeChildren();
            InvalidateChildren();
        };
        if (accessible.OwnerControl is { } control)
        {
            control.ControlAdded += _treeChanged;
            control.ControlRemoved += _treeChanged;
            control.VisibleChanged += _visibilityChanged;
            control.TextChanged += _textChanged;
            control.AccessibilityNotification += _notification;
            if (control is CheckBox checkBox) checkBox.CheckStateChanged += _checkStateChanged;
        }

        if (_visualOwner is null)
        {
            _focusWindow = canvas.Root.TopLevelControl;
            if (_focusWindow is not null) _focusWindow.AccessibilityFocusChanged += _focusChanged;
            canvas.DetachedFromVisualTree += (_, _) => Detach();
        }
    }

    protected override IReadOnlyList<AutomationPeer>? GetChildrenCore()
    {
        SynchronizeChildren();
        return _children.Cast<AutomationPeer>().ToArray();
    }

    private void SynchronizeChildren()
    {
        if (_disposed) return;
        if (_accessible.OwnerControl is { } control)
        {
            var current = control.Controls.Cast<Control>().ToHashSet();
            foreach (var removed in _observedChildren.Except(current).ToArray())
            {
                removed.VisibleChanged -= _childVisibilityChanged;
                _observedChildren.Remove(removed);
            }

            foreach (var added in current.Except(_observedChildren))
            {
                added.VisibleChanged += _childVisibilityChanged;
                _observedChildren.Add(added);
            }
        }

        var children = new List<FormsAutomationPeer>();
        for (var index = 0; index < _accessible.GetChildCount(); index++)
        {
            var child = _accessible.GetChild(index);
            children.Add(_peers.GetValue(child, accessible =>
            {
                var owner = new AutomationOwner { IsHitTestVisible = false };
                var peer = new FormsAutomationPeer(_canvas, accessible, _peers, owner, _rootPeer);
                owner.Peer = peer;
                _canvas.AttachAutomationOwner(owner);
                return peer;
            }));
        }

        foreach (var removed in _children.Except(children).ToArray())
        {
            removed.Detach();
            _peers.Remove(removed._accessible);
        }

        _children.Clear();
        _children.AddRange(children);
    }

    private void Detach()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var child in _children) child.Detach();
        _children.Clear();
        _peers.Remove(_accessible);
        foreach (var child in _observedChildren) child.VisibleChanged -= _childVisibilityChanged;
        _observedChildren.Clear();
        if (_accessible.OwnerControl is { } control)
        {
            control.ControlAdded -= _treeChanged;
            control.ControlRemoved -= _treeChanged;
            control.VisibleChanged -= _visibilityChanged;
            control.TextChanged -= _textChanged;
            control.AccessibilityNotification -= _notification;
            if (control is CheckBox checkBox) checkBox.CheckStateChanged -= _checkStateChanged;
        }

        if (_focusWindow is not null) _focusWindow.AccessibilityFocusChanged -= _focusChanged;
        if (_visualOwner is not null) _canvas.DetachAutomationOwner(_visualOwner);
    }

    private void NotifyClients(AccessibleEvents accessibleEvent, int childId)
    {
        if (_disposed) return;
        if (childId == 0)
        {
            NotifyPropertyChange(accessibleEvent);
            return;
        }

        SynchronizeChildren();
        if (childId <= _children.Count) _children[childId - 1].NotifyPropertyChange(accessibleEvent);
    }

    private void NotifyPropertyChange(AccessibleEvents accessibleEvent)
    {
        switch (accessibleEvent)
        {
            case AccessibleEvents.Focus:
                NotifyFocus();
                break;
            case AccessibleEvents.NameChange:
                RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, GetName());
                break;
            case AccessibleEvents.DescriptionChange:
            case AccessibleEvents.HelpChange:
                RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, null, GetHelpText());
                break;
            case AccessibleEvents.ValueChange:
                var value = GetProvider<IValueProvider>();
                if (value is not null)
                    RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, null, value.Value);
                break;
            case AccessibleEvents.StateChange:
                var toggle = GetProvider<IToggleProvider>();
                if (toggle is not null)
                    RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty, null, toggle.ToggleState);
                break;
            case AccessibleEvents.LocationChange:
                RaisePropertyChangedEvent(AutomationElementIdentifiers.BoundingRectangleProperty, null, GetBoundingRectangle());
                break;
            case AccessibleEvents.Reorder:
            case AccessibleEvents.Create:
            case AccessibleEvents.Destroy:
            case AccessibleEvents.Show:
            case AccessibleEvents.Hide:
                SynchronizeChildren();
                InvalidateChildren();
                break;
        }
    }

    private void NotifyFocus()
    {
        if (_disposed || _rootPeer._disposed) return;

        _rootPeer.FocusChanged?.Invoke(_rootPeer, EventArgs.Empty);
    }

    public AutomationPeer? GetFocus()
    {
        if (_disposed) return null;
        return FindFocusedPeer();
    }

    private FormsAutomationPeer? FindFocusedPeer()
    {
        if (_accessible.State.HasFlag(AccessibleStates.Focused)) return this;

        SynchronizeChildren();
        foreach (var child in _children)
        {
            var focused = child.FindFocusedPeer();
            if (focused is not null) return focused;
        }

        return null;
    }

    public AutomationPeer? GetPeerFromPoint(Point point)
    {
        if (_disposed) return null;
        if (Avalonia.Controls.TopLevel.GetTopLevel(_canvas) is null) return null;

        return FindPeerAtPoint(point);
    }

    private FormsAutomationPeer? FindPeerAtPoint(Point point)
    {
        if (!GetBoundingRectangle().Contains(point)) return null;

        SynchronizeChildren();
        foreach (var child in _children)
        {
            var hit = child.FindPeerAtPoint(point);
            if (hit is not null) return hit;
        }

        return this;
    }

    protected override string? GetNameCore() => _accessible.Name;
    protected override string? GetHelpTextCore() => _accessible.Help ?? _accessible.Description;
    protected override string? GetAccessKeyCore() => _accessible.KeyboardShortcut;
    protected override string? GetAutomationIdCore() => _accessible.OwnerControl?.Name;
    protected override string GetClassNameCore() => _accessible.OwnerControl?.GetType().Name ?? _accessible.GetType().Name;
    protected override bool IsEnabledCore() => !_accessible.State.HasFlag(AccessibleStates.Unavailable);
    protected override bool IsKeyboardFocusableCore() => _accessible.State.HasFlag(AccessibleStates.Focusable);
    protected override bool HasKeyboardFocusCore() => _accessible.State.HasFlag(AccessibleStates.Focused);
    protected override bool IsOffscreenCore() => _accessible.State.HasFlag(AccessibleStates.Invisible)
        || _accessible.State.HasFlag(AccessibleStates.Offscreen);

    protected override Rect GetBoundingRectangleCore()
    {
        var bounds = _accessible.Bounds;
        var rootLocation = _canvas.Root.PointToScreen(Drawing.Point.Empty);
        var canvasPoint = new Point(bounds.X - rootLocation.X, bounds.Y - rootLocation.Y);
        var topLevel = Avalonia.Controls.TopLevel.GetTopLevel(_canvas);
        var topLevelPoint = topLevel is null ? null : _canvas.TranslatePoint(canvasPoint, topLevel);

        return new Rect(topLevelPoint ?? canvasPoint, new Size(bounds.Width, bounds.Height));
    }

    protected override void SetFocusCore() => _accessible.OwnerControl?.Focus();

    protected override AutomationControlType GetAutomationControlTypeCore() => _accessible.Role switch
    {
        AccessibleRole.PushButton => AutomationControlType.Button,
        AccessibleRole.CheckButton => AutomationControlType.CheckBox,
        AccessibleRole.RadioButton => AutomationControlType.RadioButton,
        AccessibleRole.Text => AutomationControlType.Edit,
        AccessibleRole.StaticText => AutomationControlType.Text,
        AccessibleRole.ComboBox => AutomationControlType.ComboBox,
        AccessibleRole.List => AutomationControlType.List,
        AccessibleRole.ListItem => AutomationControlType.ListItem,
        AccessibleRole.Outline => AutomationControlType.Tree,
        AccessibleRole.OutlineItem => AutomationControlType.TreeItem,
        AccessibleRole.Table => AutomationControlType.DataGrid,
        AccessibleRole.PageTab => AutomationControlType.TabItem,
        AccessibleRole.PageTabList => AutomationControlType.Tab,
        AccessibleRole.ProgressBar => AutomationControlType.ProgressBar,
        AccessibleRole.Slider => AutomationControlType.Slider,
        _ => _accessible.OwnerControl switch
        {
            Button => AutomationControlType.Button,
            CheckBox => AutomationControlType.CheckBox,
            RadioButton => AutomationControlType.RadioButton,
            TextBoxBase => AutomationControlType.Edit,
            Label => AutomationControlType.Text,
            Form => AutomationControlType.Window,
            _ => AutomationControlType.Pane,
        },
    };

    public void Invoke()
    {
        if (!IsEnabled()) throw new InvalidOperationException("The control is disabled.");
        _accessible.DoDefaultAction();
    }

    bool IValueProvider.IsReadOnly => _accessible.OwnerControl is not TextBoxBase text || text.ReadOnly;

    string? IValueProvider.Value => _accessible.OwnerControl?.Text;

    void IValueProvider.SetValue(string? value)
    {
        if (!IsEnabled()) throw new InvalidOperationException("The control is disabled.");
        if (_accessible.OwnerControl is not TextBoxBase text || text.ReadOnly)
            throw new InvalidOperationException("The control is read-only.");
        text.Text = value ?? string.Empty;
    }

    Avalonia.Automation.Provider.ToggleState IToggleProvider.ToggleState => _accessible.OwnerControl is CheckBox checkBox
        ? checkBox.CheckState switch
        {
            CheckState.Checked => Avalonia.Automation.Provider.ToggleState.On,
            CheckState.Indeterminate => Avalonia.Automation.Provider.ToggleState.Indeterminate,
            _ => Avalonia.Automation.Provider.ToggleState.Off,
        }
        : Avalonia.Automation.Provider.ToggleState.Off;

    void IToggleProvider.Toggle() => Invoke();

    protected override object? GetProviderCore(Type providerType)
    {
        if (providerType == typeof(IEmbeddedRootProvider)) return _visualOwner is null ? this : null;
        if (providerType == typeof(IInvokeProvider))
        {
            return _accessible.OwnerControl is ButtonBase ? this : null;
        }

        if (providerType == typeof(IToggleProvider)) return _accessible.OwnerControl is CheckBox ? this : null;
        if (providerType == typeof(IValueProvider))
        {
            if (_accessible.OwnerControl is TextBox { UseSystemPasswordChar: true } or TextBox { PasswordChar: not '\0' })
                return null;
            return _accessible.OwnerControl is TextBoxBase ? this : null;
        }

        return base.GetProviderCore(providerType);
    }

    private sealed class AutomationOwner : Avalonia.Controls.Control
    {
        internal FormsAutomationPeer? Peer { get; set; }

        protected override AutomationPeer OnCreateAutomationPeer() => Peer!;
    }
}
