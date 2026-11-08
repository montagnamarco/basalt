using System.Drawing;
using System.Windows.Forms;

namespace Basalt.Forms.Tests.Core;

public sealed class ControlClientAreaCompatibilityTests
{
    private sealed class BorderAndScrollControl : Control
    {
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.Style |= 0x00800000 | 0x00200000;
                parameters.ExStyle |= 0x00000200;

                return parameters;
            }
        }
    }

    [Fact]
    public void Size_before_handle_creation_does_not_subtract_the_scrollbar_from_ClientSize()
    {
        using var control = new BorderAndScrollControl { Size = new Size(100, 50) };

        Assert.False(control.IsHandleCreated);
        Assert.Equal(new Size(94, 44), control.ClientSize);
    }

    [Fact]
    public void Creating_the_handle_applies_the_classic_scrollbar_metric_to_ClientSize()
    {
        using var control = new BorderAndScrollControl { Size = new Size(100, 50) };

        control.CreateControl();

        Assert.True(control.IsHandleCreated);
        Assert.Equal(17, SystemInformation.VerticalScrollBarWidth);
        Assert.Equal(new Size(77, 44), control.ClientSize);
    }
}
