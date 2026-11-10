using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;

namespace Basalt.Forms.Tests.Controls;

public sealed class TabControlPointerJourneyTests
{
    [AvaloniaTheory]
    [InlineData(TabAlignment.Top)]
    [InlineData(TabAlignment.Bottom)]
    [InlineData(TabAlignment.Left)]
    [InlineData(TabAlignment.Right)]
    public void NestedTabsSwitchThroughTheHostedPointerAndRouteClicksToTheVisiblePage(TabAlignment alignment)
    {
        using var form = new Form { ClientSize = new Size(520, 380) };
        using var outer = new TabControl { Location = new Point(15, 15), Size = new Size(420, 310), Alignment = alignment };
        using var inner = new TabControl { Location = new Point(12, 12), Size = new Size(260, 200), Alignment = alignment };
        var outerFirst = new TabPage("Outer first");
        var outerSecond = new TabPage("Outer second");
        var innerFirst = new TabPage("Inner first");
        var innerSecond = new TabPage("Inner second");
        outer.TabPages.AddRange(outerFirst, outerSecond);
        inner.TabPages.AddRange(innerFirst, innerSecond);
        outerFirst.Controls.Add(inner);
        var innerButton = new Button { Text = "Inner button", Location = new Point(30, 45), Size = new Size(100, 30) };
        var outerButton = new Button { Text = "Outer button", Location = new Point(30, 45), Size = new Size(100, 30) };
        innerSecond.Controls.Add(innerButton);
        outerSecond.Controls.Add(outerButton);
        form.Controls.Add(outer);
        var innerChanges = 0;
        var outerChanges = 0;
        var innerClicks = 0;
        var outerClicks = 0;
        inner.SelectedIndexChanged += (_, _) => innerChanges++;
        outer.SelectedIndexChanged += (_, _) => outerChanges++;
        innerButton.Click += (_, _) => innerClicks++;
        outerButton.Click += (_, _) => outerClicks++;
        form.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var cancel = true;
            inner.Selecting += (_, args) => args.Cancel = cancel;
            ClickTab(form, inner, 1);
            Assert.Equal(0, inner.SelectedIndex);
            Assert.Equal(0, innerChanges);
            Assert.True(innerFirst.Visible);
            Assert.False(innerSecond.Visible);

            cancel = false;
            ClickTab(form, inner, 1);
            Assert.Equal(1, inner.SelectedIndex);
            Assert.Equal(1, innerChanges);
            Assert.False(innerFirst.Visible);
            Assert.True(innerSecond.Visible);
            ClickControl(form, innerButton);
            Assert.Equal(1, innerClicks);

            ClickTab(form, inner, 0);
            Assert.Equal(0, inner.SelectedIndex);
            Assert.Equal(2, innerChanges);
            Assert.True(innerFirst.Visible);
            Assert.False(innerSecond.Visible);

            ClickTab(form, outer, 1);
            Assert.Equal(1, outer.SelectedIndex);
            Assert.Equal(1, outerChanges);
            Assert.False(outerFirst.Visible);
            Assert.True(outerSecond.Visible);
            ClickControl(form, outerButton);
            Assert.Equal(1, outerClicks);

            ClickTab(form, outer, 0);
            Assert.Equal(0, outer.SelectedIndex);
            Assert.Equal(2, outerChanges);
            Assert.True(outerFirst.Visible);
            Assert.False(outerSecond.Visible);
            ClickTab(form, inner, 1);
            Assert.Equal(1, inner.SelectedIndex);
            Assert.Equal(3, innerChanges);
            ClickControl(form, innerButton);
            Assert.Equal(2, innerClicks);
        }
        finally { form.Close(); }
    }

    private static void ClickTab(Form form, TabControl tabs, int index)
    {
        var rectangle = tabs.GetTabRect(index);
        var local = new Point(rectangle.Left + rectangle.Width / 2, rectangle.Top + rectangle.Height / 2);
        Click(form, tabs, local);
    }

    private static void ClickControl(Form form, Control control) =>
        Click(form, control, new Point(control.ClientSize.Width / 2, control.ClientSize.Height / 2));

    private static void Click(Form form, Control control, Point local)
    {
        var client = form.PointToClient(control.PointToScreen(local));
        var point = new Avalonia.Point(client.X, client.Y);
        form.Host!.MouseDown(point, MouseButton.Left);
        form.Host.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
