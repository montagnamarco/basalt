using System.Drawing;
using System.Windows.Forms;

namespace Basalt.Forms.Tests.Core;

public class ControlConstraintCompatibilityTests
{
    [Fact]
    public void Raising_minimum_above_maximum_preserves_maximum_and_uses_minimum()
    {
        var control = new Control { Size = new Size(50, 50) };
        control.MaximumSize = new Size(40, 40);
        Assert.Equal(new Size(40, 40), control.Size);

        control.MinimumSize = new Size(60, 60);

        Assert.Equal(new Size(60, 60), control.Size);
        Assert.Equal(new Size(60, 60), control.MinimumSize);
        Assert.Equal(new Size(40, 40), control.MaximumSize);
    }

    [Fact]
    public void Lowering_maximum_below_minimum_preserves_minimum_and_uses_it_for_size()
    {
        var control = new Control { Size = new Size(50, 50) };
        control.MinimumSize = new Size(30, 30);

        control.MaximumSize = new Size(20, 20);

        Assert.Equal(new Size(30, 30), control.Size);
        Assert.Equal(new Size(30, 30), control.MinimumSize);
        Assert.Equal(new Size(20, 20), control.MaximumSize);
    }
}
