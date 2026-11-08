using System.Runtime.CompilerServices;
using System.Windows.Forms;
using System.Windows.Forms.Internal.Hosting;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Basalt.Forms.Tests.Accessibility;

public class AccessibilityFocusCompatibilityTests
{
    [AvaloniaFact]
    public void Focus_changes_and_explicit_notifications_report_the_target_peer_without_moving_canvas_focus()
    {
        using var form = new Form();
        var parent = new NotificationPanel { Bounds = new System.Drawing.Rectangle(10, 10, 200, 100) };
        var button = new Button { Bounds = new System.Drawing.Rectangle(15, 20, 80, 30) };
        parent.Controls.Add(button);
        form.Controls.Add(parent);
        form.Show();
        form.Canvas!.Focus();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas)!;
        var parentPeer = Assert.Single(rootPeer.GetChildren());
        var buttonPeer = Assert.Single(parentPeer.GetChildren());
        var embedded = rootPeer.GetProvider<IEmbeddedRootProvider>();
        Assert.NotNull(embedded);
        var focusEvents = new List<AutomationPeer?>();
        embedded.FocusChanged += (_, _) => focusEvents.Add(embedded.GetFocus());

        Assert.True(button.Focus());
        Assert.Same(buttonPeer, embedded.GetFocus());
        Assert.Contains(buttonPeer, focusEvents);
        Assert.True(form.Canvas.IsFocused);
        var topLevel = Avalonia.Controls.TopLevel.GetTopLevel(form.Canvas)!;
        var windowPeer = ControlAutomationPeer.CreatePeerForElement(topLevel)!;
        var windowRoot = windowPeer.GetProvider<IRootProvider>();
        Assert.NotNull(windowRoot);
        Assert.Same(buttonPeer, windowRoot.GetFocus());
        var bounds = buttonPeer.GetBoundingRectangle();
        var point = new Point(bounds.X + 1, bounds.Y + 1);
        Assert.Same(buttonPeer, embedded.GetPeerFromPoint(point));

        focusEvents.Clear();
        parent.NotifyFocus(0);
        Assert.Equal([buttonPeer], focusEvents);
        Assert.True(form.Canvas.IsFocused);
    }

    [AvaloniaFact]
    public void Focus_query_finds_a_new_nested_child_without_prior_peer_materialization()
    {
        using var form = new Form();
        var first = new Button { Name = "first" };
        form.Controls.Add(first);
        form.Show();
        form.Canvas!.Focus();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas)!;
        var firstPeer = Assert.Single(rootPeer.GetChildren());
        var embedded = rootPeer.GetProvider<IEmbeddedRootProvider>()!;
        Assert.True(first.Focus());
        Assert.Same(firstPeer, embedded.GetFocus());

        var panel = new Panel();
        var second = new Button { Name = "second" };
        panel.Controls.Add(second);
        form.Controls.Add(panel);
        var focusEvents = new List<string?>();
        var gotFocusRaised = false;
        second.GotFocus += (_, _) => gotFocusRaised = true;
        embedded.FocusChanged += (_, _) =>
        {
            Assert.True(gotFocusRaised);
            focusEvents.Add(embedded.GetFocus()?.GetAutomationId());
        };
        Assert.True(second.Focus());

        Assert.Equal(["second"], focusEvents);
        Assert.Equal("second", embedded.GetFocus()?.GetAutomationId());
        var topLevel = Avalonia.Controls.TopLevel.GetTopLevel(form.Canvas)!;
        var windowPeer = ControlAutomationPeer.CreatePeerForElement(topLevel)!;
        var windowRoot = windowPeer.GetProvider<IRootProvider>()!;
        Assert.Equal("second", windowRoot.GetFocus()?.GetAutomationId());
    }

    [AvaloniaFact]
    public void Focus_notification_follows_validation_and_got_focus()
    {
        using var form = new Form();
        var first = new Control();
        var second = new Control();
        form.Controls.Add(first);
        form.Controls.Add(second);
        form.Show();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas!)!;
        var embedded = rootPeer.GetProvider<IEmbeddedRootProvider>()!;
        Assert.True(first.Focus());
        var events = new List<string>();
        first.Validating += (_, _) => events.Add("Validating");
        first.Validated += (_, _) => events.Add("Validated");
        second.Enter += (_, _) => events.Add("Enter");
        second.GotFocus += (_, _) => events.Add("GotFocus");
        embedded.FocusChanged += (_, _) => events.Add("AccessibilityFocusChanged");

        Assert.True(second.Focus());

        Assert.Equal(["Validating", "Validated", "Enter", "GotFocus", "AccessibilityFocusChanged"], events);
    }

    [AvaloniaFact]
    public void Offset_canvas_exposes_top_level_bounds_and_frontmost_hit()
    {
        using var form = new PreviewForm { Size = new System.Drawing.Size(200, 120) };
        var front = new Button { Name = "front", Bounds = new System.Drawing.Rectangle(20, 25, 80, 30) };
        var back = new Button { Name = "back", Bounds = new System.Drawing.Rectangle(20, 25, 80, 30) };
        form.Controls.Add(front);
        form.Controls.Add(back);
        form.Show();
        var canvas = new FormsCanvas(form) { Width = 200, Height = 120 };
        form.AttachDesignerCanvas(canvas);
        var layout = new Avalonia.Controls.Canvas();
        Avalonia.Controls.Canvas.SetLeft(canvas, 35);
        Avalonia.Controls.Canvas.SetTop(canvas, 45);
        layout.Children.Add(canvas);
        var window = new Avalonia.Controls.Window { Width = 350, Height = 250, Content = layout };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var rootPeer = ControlAutomationPeer.CreatePeerForElement(canvas)!;
            var children = rootPeer.GetChildren();
            var frontPeer = children.Single(peer => peer.GetAutomationId() == "front");
            var rootBounds = rootPeer.GetBoundingRectangle();
            var childBounds = frontPeer.GetBoundingRectangle();
            var canvasOrigin = canvas.TranslatePoint(default, window);
            Assert.NotNull(canvasOrigin);
            Assert.Equal(canvasOrigin.Value.X, rootBounds.X, 3);
            Assert.Equal(canvasOrigin.Value.Y, rootBounds.Y, 3);
            Assert.Equal(canvasOrigin.Value.X + 20, childBounds.X, 3);
            Assert.Equal(canvasOrigin.Value.Y + 25, childBounds.Y, 3);
            var screen = frontPeer.ToScreen(childBounds);
            Assert.NotNull(screen);
            var expectedScreen = front.PointToScreen(System.Drawing.Point.Empty);
            Assert.Equal(expectedScreen.X * window.RenderScaling, screen.Value.X, 0);
            Assert.Equal(expectedScreen.Y * window.RenderScaling, screen.Value.Y, 0);
            var embedded = rootPeer.GetProvider<IEmbeddedRootProvider>()!;
            Assert.Same(frontPeer, embedded.GetPeerFromPoint(new Point(childBounds.X + 1, childBounds.Y + 1)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Removed_focused_child_peer_is_collectible_and_stops_notifying()
    {
        using var form = new Form();
        using var button = new Button();
        form.Show();
        var rootPeer = ControlAutomationPeer.CreatePeerForElement(form.Canvas!)!;
        var embedded = rootPeer.GetProvider<IEmbeddedRootProvider>();
        Assert.NotNull(embedded);
        var focusEvents = 0;
        embedded.FocusChanged += (_, _) => focusEvents++;
        var reference = FocusAndRemove(form, button, rootPeer);
        var eventsAfterRemoval = focusEvents;
        Dispatcher.UIThread.RunJobs();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(reference.IsAlive);
        Assert.Null(embedded.GetFocus());
        button.Focus();
        Assert.Equal(eventsAfterRemoval, focusEvents);
        GC.KeepAlive(button);
        GC.KeepAlive(rootPeer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FocusAndRemove(Form form, Button button, AutomationPeer rootPeer)
    {
        form.Controls.Add(button);
        var childPeer = Assert.Single(rootPeer.GetChildren());
        Assert.True(button.Focus());
        var reference = new WeakReference(childPeer);
        form.Controls.Remove(button);
        Assert.Empty(rootPeer.GetChildren());
        return reference;
    }

    private sealed class PreviewForm : Form
    {
        private FormsCanvas? _designerCanvas;

        internal override FormsCanvas? Canvas => _designerCanvas ?? base.Canvas;

        internal void AttachDesignerCanvas(FormsCanvas canvas) => _designerCanvas = canvas;
    }

    private sealed class NotificationPanel : Panel
    {
        internal void NotifyFocus(int childId) => AccessibilityNotifyClients(AccessibleEvents.Focus, childId);
    }
}
