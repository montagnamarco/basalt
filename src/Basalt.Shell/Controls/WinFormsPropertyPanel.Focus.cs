using Avalonia;

namespace Basalt.Shell.Controls;

public sealed partial class WinFormsPropertyPanel
{
    private bool _propertyFocusRequested;

    internal void RequestSelectedPropertyFocus()
    {
        if (!_propertyFocusRequested)
        {
            _propertyFocusRequested = true;
            LayoutUpdated += OnPropertyFocusLayout;
        }
        TryFocusSelectedProperty();
    }

    private void OnPropertyFocusLayout(object? sender, EventArgs args) => TryFocusSelectedProperty();

    private void TryFocusSelectedProperty()
    {
        // Dock can recreate a closed pane over several layout passes. An empty
        // grid still has an object selector that can receive focus.
        if (!_propertyFocusRequested) return;

        var focused = _rootProperties.Count == 0 ? _objects.Focus() : _grid.FocusSelectedProperty();
        if (focused)
            CancelSelectedPropertyFocusRequest();
    }

    internal void CancelSelectedPropertyFocusRequest()
    {
        _propertyFocusRequested = false;
        LayoutUpdated -= OnPropertyFocusLayout;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        CancelSelectedPropertyFocusRequest();
        CancelViewStateRestore();
        _focusAfterEdit = false;
        _expectedEditedIdentity = null;
        base.OnDetachedFromVisualTree(args);
    }
}
