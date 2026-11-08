using System.ComponentModel;

namespace System.Windows.Forms;

/// <summary>Focus rectangles and mnemonic underlines, inherited and updated through UI-state messages.</summary>
public partial class Control
{
    private const int ChangeUiStateMessage = 0x127;
    private const int UpdateUiStateMessage = 0x128;
    private const int QueryUiStateMessage = 0x129;
    private static readonly object s_changeUICuesEvent = new();
    private UICues? _shownUiCues;

    protected virtual bool ShowFocusCues => !IsHandleCreated || (CurrentUiCues & UICues.ShowFocus) != 0;

    protected virtual bool ShowKeyboardCues => !IsHandleCreated || IsAncestorSiteInDesignMode || (CurrentUiCues & UICues.ShowKeyboard) != 0;

    internal bool KeyboardCuesVisible => ShowKeyboardCues;

    private UICues CurrentUiCues => _shownUiCues ??= _parent?.CurrentUiCues ?? InitialUiCues;

    private static UICues InitialUiCues => SystemInformation.MenuAccessKeysUnderlined ? UICues.Shown : UICues.None;

    [Category("Behavior")]
    public event UICuesEventHandler? ChangeUICues
    {
        add => Events.AddHandler(s_changeUICuesEvent, value);
        remove => Events.RemoveHandler(s_changeUICuesEvent, value);
    }

    protected virtual void OnChangeUICues(UICuesEventArgs e) => ((UICuesEventHandler?)Events[s_changeUICuesEvent])?.Invoke(this, e);

    internal void RevealKeyboardUiCues(Keys key)
    {
        var cues = key switch
        {
            Keys.Menu or Keys.F10 => UICues.ShowKeyboard,
            Keys.Tab => UICues.ShowFocus,
            _ => UICues.None,
        };
        if (cues == UICues.None) return;

        UiCueRoot.UpdateUiCues(action: 2, cues);
    }

    private void ResetInheritedUiCues()
    {
        _shownUiCues = null;
        Invalidate();

        foreach (var child in ChildrenSnapshot()) child.ResetInheritedUiCues();
    }

    private Control UiCueRoot
    {
        get
        {
            var root = this;
            while (root._parent is not null) root = root._parent;
            return root;
        }
    }

    private bool ProcessUiCueMessage(ref Message message)
    {
        if (message.Msg == QueryUiStateMessage)
        {
            message.Result = (IntPtr)((int)(UICues.Shown & ~CurrentUiCues));
            return true;
        }

        if (message.Msg is not (ChangeUiStateMessage or UpdateUiStateMessage)) return false;

        var parameter = (long)message.WParam;
        var action = (int)(parameter & 0xffff);
        var cues = (UICues)((parameter >> 16) & (int)UICues.Shown);
        var target = message.Msg == ChangeUiStateMessage ? UiCueRoot : this;
        target.UpdateUiCues(action, cues);
        message.Result = IntPtr.Zero;
        return true;
    }

    private void UpdateUiCues(int action, UICues cues)
    {
        if (action is < 1 or > 3) return;

        var updates = new List<UiCueUpdate>();
        CollectUiCueUpdates(updates, action, cues);
        foreach (var update in updates)
        {
            update.Control._shownUiCues = update.Shown;
        }

        foreach (var update in updates)
        {
            if (update.Changed == UICues.None) continue;

            update.Control.OnChangeUICues(new UICuesEventArgs(update.Shown | update.Changed));
            update.Control.Invalidate();
        }
    }

    private void CollectUiCueUpdates(List<UiCueUpdate> updates, int action, UICues cues)
    {
        var previous = CurrentUiCues;
        var shown = action switch
        {
            1 => previous & ~cues,
            2 => previous | cues,
            _ => InitialUiCues,
        };
        var changed = UICues.None;
        if ((previous & UICues.ShowFocus) != (shown & UICues.ShowFocus)) changed |= UICues.ChangeFocus;
        if ((previous & UICues.ShowKeyboard) != (shown & UICues.ShowKeyboard)) changed |= UICues.ChangeKeyboard;
        updates.Add(new UiCueUpdate(this, shown, changed));

        foreach (var child in ChildrenSnapshot()) child.CollectUiCueUpdates(updates, action, cues);
    }

    private readonly record struct UiCueUpdate(Control Control, UICues Shown, UICues Changed);
}
