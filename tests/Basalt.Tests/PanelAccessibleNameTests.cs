using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Basalt.Shell.Controls;

namespace Basalt.Tests;

public sealed class PanelAccessibleNameTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void DockPanelContentHasTheSameAccessibleNameAsItsTitle(bool hasTools)
    {
        var content = new ListBox();
        var tools = hasTools ? new Button { Content = "Refresh" } : null;
        var panel = new PanelHeader("Call Stack", content, tools);

        Assert.Equal(panel.Title, AutomationProperties.GetName(panel));
        Assert.False(panel.Focusable);
    }
}
