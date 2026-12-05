using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Basalt.Core.Model;
using Basalt.Designer;
using Basalt.Designer.Model;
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

    [AvaloniaFact]
    public void AvaloniaDesignerPeerExposesSelectionAndClearsItWhenTheSessionChanges()
    {
        var document = XamlDocument.Parse("""
            <Window xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <StackPanel><Button x:Name="Confirm" /><TextBlock /></StackPanel>
            </Window>
            """);
        var session = new DesignerSession(document, SourceLanguage.VisualBasic);
        var surface = new DesignSurface { Session = session };
        var peer = ControlAutomationPeer.CreatePeerForElement(surface);
        Assert.Equal("Avalonia design surface", peer.GetName());
        Assert.Contains("Shift+Tab", peer.GetHelpText());
        Assert.Contains("F4", peer.GetHelpText());
        Assert.Equal("No control selected", peer.GetItemStatus());

        var updates = new List<string>();
        peer.PropertyChanged += (_, change) =>
        {
            if (change.Property == AutomationElementIdentifiers.ItemStatusProperty)
                updates.Add(Assert.IsType<string>(change.NewValue));
        };

        var button = document.Root.Descendants().Single(element => element.Name.LocalName == "Button");
        var label = document.Root.Descendants().Single(element => element.Name.LocalName == "TextBlock");
        session.Select(button);
        Assert.Equal("Selected control: Confirm", peer.GetItemStatus());
        session.SetName("Submit");
        Assert.Equal("Selected control: Submit", peer.GetItemStatus());
        session.SetProperty("Content", "Submit now");
        Assert.Equal(new[] { "Selected control: Confirm", "Selected control: Submit" }, updates);
        session.SelectMany([button, label]);
        Assert.Equal("2 controls selected", peer.GetItemStatus());
        session.Select(label);
        Assert.Equal("Selected control: TextBlock", peer.GetItemStatus());

        surface.Session = null;
        session.Select(button);
        Assert.Equal("No control selected", peer.GetItemStatus());
    }

    [AvaloniaFact]
    public void WinFormsDesignerPeerExposesSelectionAndClearsItWhenTheFormChanges()
    {
        using var form = new System.Windows.Forms.Form();
        using var button = new System.Windows.Forms.Button { Name = "Confirm" };
        using var label = new System.Windows.Forms.Label();
        form.Controls.Add(button);
        form.Controls.Add(label);
        var surface = new WinFormsDesignSurface { RootForm = form };
        var peer = ControlAutomationPeer.CreatePeerForElement(surface);
        Assert.Equal("Windows Forms design surface", peer.GetName());
        Assert.Contains("Shift+Tab", peer.GetHelpText());
        Assert.Contains("F4", peer.GetHelpText());

        surface.Select(button);
        Assert.Equal("Selected control: Confirm", peer.GetItemStatus());
        button.Name = "Submit";
        surface.RefreshForm();
        Assert.Equal("Selected control: Submit", peer.GetItemStatus());
        surface.SelectControls([button, label]);
        Assert.Equal("2 controls selected", peer.GetItemStatus());
        surface.Select(label);
        Assert.Equal("Selected control: Label", peer.GetItemStatus());

        surface.RootForm = null;
        Assert.Equal("No control selected", peer.GetItemStatus());
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void F4MovesFocusToPropertiesWithoutASelection(bool useAvaloniaDesigner)
    {
        var properties = new Button { Content = "Properties" };
        using var form = new System.Windows.Forms.Form();
        Control surface;
        if (useAvaloniaDesigner)
        {
            var xaml = new DesignSurface
            {
                Session = new DesignerSession(XamlDocument.Parse("""
                    <Window xmlns="https://github.com/avaloniaui"><Button /></Window>
                    """), SourceLanguage.VisualBasic),
            };
            xaml.PropertiesRequested += (_, _) => properties.Focus();
            surface = xaml;
        }
        else
        {
            var forms = new WinFormsDesignSurface { RootForm = form };
            forms.PropertiesRequested += () => properties.Focus();
            surface = forms;
        }

        var window = new Window { Content = new StackPanel { Children = { surface, properties } } };
        try
        {
            window.Show();
            Assert.True(surface.Focus());
            Assert.Equal("No control selected", ControlAutomationPeer.CreatePeerForElement(surface).GetItemStatus());

            window.KeyPress(Key.F4, RawInputModifiers.Control, PhysicalKey.F4, null);
            Assert.Same(surface, window.FocusManager!.GetFocusedElement());

            window.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
            Assert.Same(properties, window.FocusManager.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task ControlTabFallsBackToPropertiesWhenTheFocusScopeHasNoOtherTabStop(
        bool useAvaloniaDesigner, bool backwards, bool handledByWindow)
    {
        var properties = new Button { Content = "Properties", IsTabStop = false };
        var surface = useAvaloniaDesigner
            ? (Control)new DesignSurface
            {
                Session = new DesignerSession(XamlDocument.Parse("""
                    <Window xmlns="https://github.com/avaloniaui"><Button Content="Preview" /></Window>
                    """), SourceLanguage.VisualBasic),
            }
            : new WinFormsDesignSurface();
        if (surface is DesignSurface xaml)
            xaml.PropertiesRequested += (_, _) => properties.Focus();
        else
            ((WinFormsDesignSurface)surface).PropertiesRequested += () => properties.Focus();

        var window = new Window { Content = new StackPanel { Children = { surface, properties } } };
        if (handledByWindow)
        {
            window.AddHandler(InputElement.KeyDownEvent, (_, key) => key.Handled = true,
                Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        try
        {
            window.Show();
            Assert.True(surface.Focus());
            var modifiers = RawInputModifiers.Control;
            if (backwards) modifiers |= RawInputModifiers.Shift;

            window.KeyPress(Key.Tab, modifiers, PhysicalKey.Tab, null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.Same(properties, window.FocusManager!.GetFocusedElement());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControlTabMovesFocusOutOfTheDesigner(bool useAvaloniaDesigner)
    {
        var previous = new Button { Content = "Previous" };
        var next = new Button { Content = "Next" };
        Control surface = useAvaloniaDesigner
            ? new DesignSurface
            {
                Session = new DesignerSession(XamlDocument.Parse("""
                    <Window xmlns="https://github.com/avaloniaui">
                      <Button Content="Designer preview" />
                    </Window>
                    """), SourceLanguage.VisualBasic),
            }
            : new WinFormsDesignSurface();
        var propertiesRequested = false;
        if (surface is DesignSurface xaml)
            xaml.PropertiesRequested += (_, _) => propertiesRequested = true;
        else
            ((WinFormsDesignSurface)surface).PropertiesRequested += () => propertiesRequested = true;

        var window = new Window { Content = new StackPanel { Children = { previous, surface, next } } };
        try
        {
            window.Show();
            Assert.True(surface.Focus());
            window.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.Tab, null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.Same(next, window.FocusManager!.GetFocusedElement());

            Assert.True(surface.Focus());
            window.KeyPress(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Tab, null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.Same(previous, window.FocusManager.GetFocusedElement());
            Assert.False(propertiesRequested);
        }
        finally
        {
            window.Close();
        }
    }
}
