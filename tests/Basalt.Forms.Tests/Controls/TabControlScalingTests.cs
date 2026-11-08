using System.Drawing;
using System.Windows.Forms;

namespace Basalt.Forms.Tests.Controls;

public class TabControlScalingTests
{
    [Fact]
    public void Scaling_a_parent_scales_tab_metrics_and_repositions_the_page()
    {
        using var parent = new Control { Size = new Size(400, 200) };
        using var tabs = CreateTabs();
        parent.Controls.Add(tabs);

        parent.Scale(new SizeF(2, 3));

        AssertScaledMetrics(tabs);
        Assert.Equal(tabs.DisplayRectangle, tabs.TabPages[0].Bounds);
    }

    [Fact]
    public void The_legacy_scaling_entry_point_scales_tab_metrics_once()
    {
        using var tabs = CreateTabs();

        tabs.ScaleLegacy(2, 3);

        AssertScaledMetrics(tabs);
        Assert.Equal(tabs.DisplayRectangle, tabs.TabPages[0].Bounds);
    }

    private static ScalingTabControl CreateTabs()
    {
        var tabs = new ScalingTabControl
        {
            Size = new Size(200, 100),
            SizeMode = TabSizeMode.Fixed,
            ItemSize = new Size(60, 20),
            Padding = new Point(6, 3)
        };
        tabs.TabPages.Add(new TabPage("First"));

        return tabs;
    }

    private static void AssertScaledMetrics(TabControl tabs)
    {
        Assert.Equal(new Point(12, 9), tabs.Padding);
        Assert.Equal(new Size(120, 60), tabs.ItemSize);
        Assert.Equal(new Size(120, 60), tabs.GetTabRect(0).Size);
    }

    private sealed class ScalingTabControl : TabControl
    {
        internal void ScaleLegacy(float horizontalFactor, float verticalFactor)
        {
            ScaleCore(horizontalFactor, verticalFactor);
        }
    }
}
