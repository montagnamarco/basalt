using System.Windows.Forms;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using System.Runtime.CompilerServices;

namespace Basalt.Forms.Tests.Accessibility;

public class AccessibilityNotificationCompatibilityTests
{
    [AvaloniaFact]
    public void Notifications_reach_the_target_peer_and_reject_non_client_objects()
    {
        using var form = new Form();
        var parent = new NotificationControl();
        var child = new Button { Text = "Child" };
        parent.Controls.Add(child);
        form.Controls.Add(parent);
        form.Show();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas!)!;
        var parentPeer = Assert.Single(rootPeer.GetChildren());
        var childPeer = Assert.Single(parentPeer.GetChildren());
        var parentChanges = new List<AutomationProperty>();
        var childChanges = new List<AutomationProperty>();
        parentPeer.PropertyChanged += (_, args) => parentChanges.Add(args.Property);
        childPeer.PropertyChanged += (_, args) => childChanges.Add(args.Property);

        parent.Notify(AccessibleEvents.NameChange, -1);
        parent.Notify(AccessibleEvents.DescriptionChange, -4, 0);
        parent.Notify(AccessibleEvents.NameChange, -5, -1);
        parent.Notify(AccessibleEvents.NameChange, -4, -2);
        parent.Notify(AccessibleEvents.NameChange, -4, 1);
        ((Control.ControlAccessibleObject)parent.AccessibilityObject).NotifyClients(AccessibleEvents.NameChange);

        Assert.Equal([AutomationElementIdentifiers.NameProperty], parentChanges);
        Assert.Equal([AutomationElementIdentifiers.HelpTextProperty, AutomationElementIdentifiers.NameProperty], childChanges);

        parent.ReleaseHandle();
        parent.Notify(AccessibleEvents.NameChange, -1);
        Assert.Single(parentChanges);
    }

    [AvaloniaFact]
    public void Text_and_check_state_changes_raise_pattern_property_events()
    {
        using var form = new Form();
        var text = new NotificationTextBox();
        var checkBox = new CheckBox();
        form.Controls.Add(text);
        form.Controls.Add(checkBox);
        form.Show();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas!)!;
        var children = rootPeer.GetChildren();
        var textPeer = children.Single(peer => peer.GetClassName() == nameof(NotificationTextBox));
        var checkPeer = children.Single(peer => peer.GetClassName() == nameof(CheckBox));
        var textChanges = new List<AutomationPropertyChangedEventArgs>();
        var checkChanges = new List<AutomationPropertyChangedEventArgs>();
        textPeer.PropertyChanged += (_, args) => textChanges.Add(args);
        checkPeer.PropertyChanged += (_, args) => checkChanges.Add(args);

        text.Text = "Updated";
        checkBox.Checked = true;

        Assert.Contains(textChanges, change => change.Property == ValuePatternIdentifiers.ValueProperty
            && Equals(change.NewValue, "Updated"));
        Assert.Contains(checkChanges, change => change.Property == TogglePatternIdentifiers.ToggleStateProperty
            && Equals(change.NewValue, ToggleState.On));

        textChanges.Clear();
        text.NotifyValueChanged();
        var explicitChange = Assert.Single(textChanges);
        Assert.Equal(ValuePatternIdentifiers.ValueProperty, explicitChange.Property);
        Assert.Equal("Updated", explicitChange.NewValue);
    }

    [AvaloniaFact]
    public void Removed_control_does_not_retain_its_peer_through_notifications()
    {
        using var form = new Form();
        using var child = new NotificationControl();
        form.Show();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas!)!;
        var reference = RemoveChild(form, child, rootPeer);
        Dispatcher.UIThread.RunJobs();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(reference.IsAlive);
        child.Notify(AccessibleEvents.NameChange, 0);
        GC.KeepAlive(rootPeer);
        GC.KeepAlive(child);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RemoveChild(Form form, NotificationControl child, AutomationPeer rootPeer)
    {
        form.Controls.Add(child);
        var childPeer = Assert.Single(rootPeer.GetChildren());
        var reference = new WeakReference(childPeer);
        form.Controls.Remove(child);
        Assert.Empty(rootPeer.GetChildren());
        return reference;
    }

    private sealed class NotificationTextBox : TextBox
    {
        internal void NotifyValueChanged() => AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
    }

    private sealed class NotificationControl : Control
    {
        internal void ReleaseHandle() => DestroyHandle();

        internal void Notify(AccessibleEvents accessibleEvent, int childId) =>
            AccessibilityNotifyClients(accessibleEvent, childId);

        internal void Notify(AccessibleEvents accessibleEvent, int objectId, int childId) =>
            AccessibilityNotifyClients(accessibleEvent, objectId, childId);
    }
}
