using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Designer.Toolbox;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Forms = System.Windows.Forms;

namespace Basalt.Tests;

public sealed class WinFormsDesignerTabNavigationTests
{
    internal const string Source = """
        Partial Class TabForm
            Inherits System.Windows.Forms.Form
            Private Sub InitializeComponent()
                Me.Tabs = New Global.System.Windows.Forms.TabControl()
                Me.FirstPage = New Global.System.Windows.Forms.TabPage()
                Me.SecondPage = New Global.System.Windows.Forms.TabPage()
                Me.FirstPage.Text = "First"
                Me.SecondPage.Text = "Second"
                Me.Tabs.Location = New System.Drawing.Point(20, 20)
                Me.Tabs.Size = New System.Drawing.Size(240, 160)
                Me.Tabs.Controls.Add(Me.FirstPage)
                Me.Tabs.Controls.Add(Me.SecondPage)
                Me.Controls.Add(Me.Tabs)
                Me.ClientSize = New System.Drawing.Size(300, 220)
            End Sub
            Friend WithEvents Tabs As Global.System.Windows.Forms.TabControl
            Friend WithEvents FirstPage As Global.System.Windows.Forms.TabPage
            Friend WithEvents SecondPage As Global.System.Windows.Forms.TabPage
        End Class
        """;

    [AvaloniaTheory]
    [InlineData(Forms.TabAlignment.Top, false)]
    [InlineData(Forms.TabAlignment.Bottom, false)]
    [InlineData(Forms.TabAlignment.Left, false)]
    [InlineData(Forms.TabAlignment.Right, false)]
    [InlineData(Forms.TabAlignment.Top, true)]
    [InlineData(Forms.TabAlignment.Bottom, true)]
    [InlineData(Forms.TabAlignment.Left, true)]
    [InlineData(Forms.TabAlignment.Right, true)]
    public async Task HeaderClickNavigatesWithoutEditingSourceAndToolboxAddsToThatPage(
        Forms.TabAlignment alignment, bool selectTabControl)
    {
        var directory = Directory.CreateTempSubdirectory("basalt-designer-tabs-");
        var source = new Basalt.Workspace.WinFormsDesignerDocument(Source)
            .SetProperty("Tabs", "Alignment", "System.Windows.Forms.TabAlignment." + alignment);
        var document = new EditorDocumentViewModel(Path.Combine(directory.FullName, "TabForm.Designer.vb"), source, true);
        using var view = new WinFormsDesignerView(document);
        var window = new Window { Content = view, Width = 1100, Height = 700 };
        window.Show();

        try
        {
            var surface = Assert.Single(view.GetVisualDescendants().OfType<WinFormsDesignSurface>());
            await WaitUntilAsync(() => surface.RootForm is not null);
            var tabs = Assert.IsType<Forms.TabControl>(surface.RootForm!.Controls[0]);
            var originalBounds = tabs.Bounds;
            ClickHeader(window, surface, tabs, 1);

            Assert.Equal(1, tabs.SelectedIndex);
            Assert.Same(tabs.TabPages[1], surface.SelectedControl);
            Assert.Equal(originalBounds, tabs.Bounds);
            Assert.Equal(source, document.Text);
            Assert.False(document.IsModified);

            if (selectTabControl) surface.Select(tabs);

            var toolbox = Assert.Single(view.GetVisualDescendants().OfType<ToolboxList>()).List;
            toolbox.SelectedItem = toolbox.ItemsSource!.OfType<WinFormsToolboxItem>()
                .Single(item => item.ControlType == typeof(Forms.Button));
            toolbox.RaiseEvent(new TappedEventArgs(Control.DoubleTappedEvent, null!));
            await WaitUntilAsync(() => surface.SelectedControl is Forms.Button);

            var button = Assert.IsType<Forms.Button>(surface.SelectedControl);
            Assert.Equal("SecondPage", button.Parent!.Name);
            var rebuiltTabs = Assert.IsType<Forms.TabControl>(button.Parent.Parent);
            Assert.Same(button.Parent, rebuiltTabs.SelectedTab);
            // Preview forms stay hidden; designer hit testing proves the button is exposed on its page.
            var buttonBounds = (Rect)typeof(WinFormsDesignSurface)
                .GetMethod("BoundsOnHost", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(surface, [button])!;
            var hit = typeof(WinFormsDesignSurface)
                .GetMethod("HitTest", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(surface, [buttonBounds.Center]);
            Assert.Same(button, hit);
            Assert.Contains("Me.SecondPage.Controls.Add(Me.Button1)", document.Text);
            Assert.False(File.Exists(document.FilePath));

            var session = Assert.IsType<WinFormsDesignerSession>(typeof(WinFormsDesignerView)
                .GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view));
            await session.UndoAsync();
            Assert.Equal(source, document.Text);
        }
        finally
        {
            window.Close();
            directory.Delete(recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectingNestedControlRevealsEveryContainingPage(bool multipleSelection)
    {
        using var form = new Forms.Form();
        var outerTabs = new Forms.TabControl();
        var innerTabs = new Forms.TabControl();
        var outerFirstPage = new Forms.TabPage("First");
        var outerSecondPage = new Forms.TabPage("Second");
        var innerFirstPage = new Forms.TabPage("First");
        var innerSecondPage = new Forms.TabPage("Second");
        var button = new Forms.Button();
        outerTabs.TabPages.AddRange(outerFirstPage, outerSecondPage);
        innerTabs.TabPages.AddRange(innerFirstPage, innerSecondPage);
        innerSecondPage.Controls.Add(button);
        outerSecondPage.Controls.Add(innerTabs);
        form.Controls.Add(outerTabs);
        var surface = new WinFormsDesignSurface { RootForm = form };

        Assert.Same(outerFirstPage, outerTabs.SelectedTab);
        Assert.Same(innerFirstPage, innerTabs.SelectedTab);

        if (multipleSelection)
            surface.SelectControls([button], button);
        else
            surface.Select(button);

        Assert.Same(outerSecondPage, outerTabs.SelectedTab);
        Assert.Same(innerSecondPage, innerTabs.SelectedTab);
        Assert.Same(button, surface.SelectedControl);
    }

    private static void ClickHeader(Window window, WinFormsDesignSurface surface, Forms.TabControl tabs, int index)
    {
        var bounds = (Rect)typeof(WinFormsDesignSurface)
            .GetMethod("BoundsOnHost", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(surface, [tabs])!;
        var header = tabs.GetTabRect(index);
        var point = surface.TranslatePoint(new Point(bounds.X + header.X + header.Width / 2,
            bounds.Y + header.Y + header.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }
}
