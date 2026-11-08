using System.Windows.Forms;

namespace Basalt.Forms.Tests.Core;

public class ControlVisibilityCompatibilityTests
{
    [Fact]
    public void Hiding_parent_does_not_notify_descendants_but_showing_parent_notifies_direct_child()
    {
        var parent = new Control();
        var child = new Control { Parent = parent };
        var grandchild = new Control { Parent = child };
        var childChanges = 0;
        var grandchildChanges = 0;
        child.VisibleChanged += (_, _) => childChanges++;
        grandchild.VisibleChanged += (_, _) => grandchildChanges++;

        parent.Visible = false;
        Assert.False(child.Visible);
        Assert.False(grandchild.Visible);
        Assert.Equal(0, childChanges);
        Assert.Equal(0, grandchildChanges);

        parent.Visible = true;
        Assert.True(child.Visible);
        Assert.True(grandchild.Visible);

        child.Visible = false;
        Assert.False(grandchild.Visible);
        Assert.Equal(2, childChanges);
        Assert.Equal(1, grandchildChanges);
    }
}
