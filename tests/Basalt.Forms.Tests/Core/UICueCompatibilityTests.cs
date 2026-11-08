using System.Windows.Forms;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;

namespace Basalt.Forms.Tests.Core;

public class UICueCompatibilityTests
{
    [Fact]
    public void UI_state_messages_update_descendants_and_announce_changes()
    {
        using var parent = new CueControl();
        using var child = new CueControl();
        parent.Controls.Add(child);
        parent.CreateControl();
        var changes = new List<UICuesEventArgs>();
        child.ChangeUICues += (_, arguments) => changes.Add(arguments);

        parent.SetHiddenCues();

        Assert.False(child.FocusCuesShown);
        Assert.False(child.KeyboardCuesShown);
        Assert.Equal(3, parent.QueryCues());
        changes.Clear();
        parent.ClearHiddenCues();

        Assert.True(child.FocusCuesShown);
        Assert.True(child.KeyboardCuesShown);
        Assert.Equal(0, parent.QueryCues());
        var change = Assert.Single(changes);
        Assert.Equal(UICues.Changed, change.Changed);
        Assert.True(change.ShowFocus);
        Assert.True(change.ShowKeyboard);
    }

    [Fact]
    public void Reparented_controls_and_descendants_inherit_the_new_window_cues()
    {
        using var hiddenParent = new CueControl();
        using var shownParent = new CueControl();
        using var child = new CueControl();
        using var grandchild = new CueControl();
        child.Controls.Add(grandchild);
        hiddenParent.Controls.Add(child);
        hiddenParent.CreateControl();
        shownParent.CreateControl();
        hiddenParent.SetHiddenCues();
        shownParent.ClearHiddenCues();
        Assert.False(child.FocusCuesShown);
        Assert.False(grandchild.KeyboardCuesShown);

        shownParent.Controls.Add(child);

        Assert.True(child.FocusCuesShown);
        Assert.True(child.KeyboardCuesShown);
        Assert.True(grandchild.FocusCuesShown);
        Assert.True(grandchild.KeyboardCuesShown);
    }

    [AvaloniaFact]
    public void Tab_and_Alt_reveal_the_corresponding_keyboard_cues()
    {
        using var form = new Form();
        var child = new CueControl { TabStop = true };
        form.Controls.Add(child);
        form.Show();
        child.SetHiddenCues();

        form.Host!.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        form.Host.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);

        Assert.True(child.FocusCuesShown);
        Assert.False(child.KeyboardCuesShown);
        form.Host.KeyPressQwerty(PhysicalKey.AltLeft, RawInputModifiers.Alt);
        form.Host.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);

        Assert.True(child.KeyboardCuesShown);
    }

    [AvaloniaFact]
    public void Selecting_a_direct_child_split_container_activates_it_in_its_parent()
    {
        using var form = new Form();
        using var split = new SplitContainer();
        form.Controls.Add(split);

        form.Show();
        Assert.True(form.SelectNextControl(null, true, true, true, false));

        Assert.Same(split, form.ActiveControl);
        Assert.True(split.Focused);
    }

    private sealed class CueControl : Control
    {
        internal bool FocusCuesShown => ShowFocusCues;
        internal bool KeyboardCuesShown => ShowKeyboardCues;

        internal void SetHiddenCues() => UpdateCues(1);
        internal void ClearHiddenCues() => UpdateCues(2);

        private void UpdateCues(int action)
        {
            var message = Message.Create(Handle, 0x127, (IntPtr)(action | 3 << 16), IntPtr.Zero);
            WndProc(ref message);
        }

        internal int QueryCues()
        {
            var message = Message.Create(Handle, 0x129, IntPtr.Zero, IntPtr.Zero);
            WndProc(ref message);
            return (int)message.Result;
        }
    }
}
