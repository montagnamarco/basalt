using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Shell.ViewModels;
using Basalt.Core.Localization;
using Basalt.Designer;

namespace Basalt.Shell.Controls;

/// <summary>
/// A .axaml shown either as a drawing or as its markup, with a way to change
/// which.
///
/// The two used to be separate documents, chosen when the file was opened and
/// unchangeable afterwards: seeing the markup of a window meant closing it and
/// opening it again from a different menu entry. They are one file, so they
/// belong in one tab.
/// </summary>
public sealed class DesignerHost : UserControl, IDisposable
{
    private readonly ContentControl _host = new();
    private readonly Func<Control> _designer;
    private readonly Func<Control> _text;
    private readonly Func<DesignerSession, bool>? _isSessionCurrent;

    private readonly RadioButton _designerButton;
    private readonly RadioButton _textButton;

    private Control? _designerView;
    private Control? _textView;
    private bool _refreshQueued;
    private bool _disposed;

    public DesignerHost(
        EditorDocumentViewModel document, Func<Control> designer, Func<Control> text,
        bool startInDesigner = true, Func<DesignerSession, bool>? isSessionCurrent = null)
    {
        Document = document;
        _designer = designer;
        _text = text;
        _isSessionCurrent = isSessionCurrent;

        // Radio buttons for the behaviour — one of two, mutually exclusive —
        // but styled as flat tabs: the native bullet beside an icon and a
        // word reads as a form to fill in rather than a view to switch to.
        _designerButton = Choice(Localizer.Get(StringKeys.DesignerView), IconKind.DesignerFile);
        _textButton = Choice(Localizer.Get(document.FilePath.EndsWith(".Designer.vb", StringComparison.OrdinalIgnoreCase)
            ? "Designer_Code" : "Designer_Markup"), IconKind.XmlFile);

        _designerButton.IsCheckedChanged += (_, _) =>
        {
            if (_designerButton.IsChecked == true) ShowDesigner();
        };

        _textButton.IsCheckedChanged += (_, _) =>
        {
            if (_textButton.IsChecked == true) ShowText();
        };

        var bar = new Border
        {
            Padding = new Thickness(8, 4),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { _designerButton, _textButton }
            }
        };

        DockPanel.SetDock(bar, Avalonia.Controls.Dock.Top);

        Content = new DockPanel { Children = { bar, _host } };

        if (startInDesigner) _designerButton.IsChecked = true;
        else _textButton.IsChecked = true;

        Document.PropertyChanged += OnDocumentPropertyChanged;
    }

    public event EventHandler? ViewChanged;

    public Control? DesignerView => _designerView;

    public EditorDocumentViewModel Document { get; }

    /// <summary>Which half is on screen, for the tests and the shell.</summary>
    public bool ShowingDesigner => _designerButton.IsChecked == true;

    /// <summary>The text editor, once it has been asked for.</summary>
    public Control? TextView => _textView;

    /// <summary>What the markup said when the drawing was last built.</summary>
    private string? _designerBuiltFrom;

    /// <summary>Puts the drawing on screen.</summary>
    public void ShowDesigner()
    {
        if (_disposed) return;

        UpdateDesignerContent();
        _designerButton.IsChecked = true;
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(EditorDocumentViewModel.Text)) return;

        if (Dispatcher.UIThread.CheckAccess())
            QueueDesignerRefresh();
        else
            Dispatcher.UIThread.Post(QueueDesignerRefresh);
    }

    private void QueueDesignerRefresh()
    {
        if (_refreshQueued || !CanRefreshDesigner() || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible)
            return;

        // A companion save updates the buffer before completing its own notifications.
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (this.IsAttachedToVisualTree() && IsEffectivelyVisible && RefreshVisibleDesigner())
                ViewChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private bool CanRefreshDesigner() =>
        !_disposed && ShowingDesigner && _designerView is { } view && NeedsDesignerRefresh(view);

    internal bool RefreshVisibleDesigner()
    {
        if (!CanRefreshDesigner()) return false;

        UpdateDesignerContent();
        return true;
    }

    private void UpdateDesignerContent()
    {
        // Built on first use and then kept: rebuilding would throw away the
        // selection, and for the editor the caret and the undo history.
        //
        // Except when the markup was edited by hand in the other half of the
        // tab. Keeping the old drawing then showed a tree that no longer
        // matched the file, and the next thing drawn wrote that stale tree
        // back over what had been typed.
        if (_designerView is not null && NeedsDesignerRefresh(_designerView))
        {
            (_designerView as IDisposable)?.Dispose();
            _designerView = null;
        }

        if (_designerView is null)
        {
            _designerView = _designer();
            _designerBuiltFrom = Document.Text;
        }

        _host.Content = _designerView;
    }

    private bool NeedsDesignerRefresh(Control view)
    {
        if (view is WinFormsDesignerView) return false;
        if (view is DesignSurface { Session: { } session } && _isSessionCurrent is not null)
            return !_isSessionCurrent(session);

        return Document.Text != _designerBuiltFrom;
    }

    /// <summary>Puts the markup on screen.</summary>
    public void ShowText()
    {
        if (_disposed) return;
        _textView ??= _text();
        _host.Content = _textView;

        _textButton.IsChecked = true;
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Document.PropertyChanged -= OnDocumentPropertyChanged;
        _host.Content = null;
        (_designerView as IDisposable)?.Dispose();
        if (!ReferenceEquals(_designerView, _textView)) (_textView as IDisposable)?.Dispose();
        _designerView = null;
        _textView = null;
    }

    private static RadioButton Choice(string label, IconKind icon) =>
        new()
        {
            Classes = { "viewSwitch" },
            GroupName = "DesignerHostView",
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new IconView { Kind = icon, IconSize = 13 },
                    new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }
                }
            },
            Padding = new Thickness(8, 2),
            MinWidth = 0
        };
}
