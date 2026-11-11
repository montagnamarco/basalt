using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Shell.Controls;
using Forms = System.Windows.Forms;

namespace Basalt.Tests;

public sealed class WinFormsInlineClipboardRoutingTests
{
    public static IEnumerable<object[]> ClipboardCases()
    {
        foreach (var stripKind in new[] { "MenuStrip", "ToolStrip", "StatusStrip" })
        foreach (var key in new[] { Key.C, Key.X, Key.V })
        foreach (var modifiers in new[] { KeyModifiers.Control, KeyModifiers.Meta })
            yield return [stripKind, key, modifiers];
    }

    [AvaloniaTheory]
    [MemberData(nameof(ClipboardCases))]
    public void InlineTextReceivesClipboardShortcutsWithoutEditingDesignerControls(
        string stripKind, Key key, KeyModifiers modifiers)
    {
        var (window, surface, form, input) = Open(stripKind);
        using (form)
        {
            try
            {
                var designerCommands = 0;
                surface.CopyRequested += () => designerCommands++;
                surface.CutRequested += () => designerCommands++;
                surface.PasteRequested += () => designerCommands++;
                surface.CanPasteControls = () => true;
                input.Text = "Save customer";
                input.SelectAll();
                var reachedTextInput = false;

                // Stop at the text input so the test neither reads nor writes any system clipboard.
                input.AddHandler(InputElement.KeyDownEvent, (_, args) =>
                {
                    reachedTextInput = true;
                    args.Handled = true;
                }, RoutingStrategies.Tunnel);
                input.RaiseEvent(ClipboardKey(key, modifiers));

                Assert.True(reachedTextInput);
                Assert.Equal(0, designerCommands);
                Assert.Single(form.Controls);
                Assert.Equal("Save customer", input.Text);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(Key.C, KeyModifiers.Control)]
    [InlineData(Key.X, KeyModifiers.Control)]
    [InlineData(Key.V, KeyModifiers.Control)]
    [InlineData(Key.C, KeyModifiers.Meta)]
    [InlineData(Key.X, KeyModifiers.Meta)]
    [InlineData(Key.V, KeyModifiers.Meta)]
    public void SurfaceClipboardShortcutsStillActOnTheSelectedControl(Key key, KeyModifiers modifiers)
    {
        var (window, surface, form, _) = Open("MenuStrip");
        using (form)
        {
            try
            {
                var requested = new List<Key>();
                surface.CopyRequested += () => requested.Add(Key.C);
                surface.CutRequested += () => requested.Add(Key.X);
                surface.PasteRequested += () => requested.Add(Key.V);
                surface.CanPasteControls = () => true;
                var args = ClipboardKey(key, modifiers);

                surface.RaiseEvent(args);

                Assert.True(args.Handled);
                Assert.Equal([key], requested);
            }
            finally
            {
                window.Close();
            }
        }
    }

    private static (Window Window, WinFormsDesignSurface Surface, Forms.Form Form, TextBox Input) Open(string stripKind)
    {
        var form = new Forms.Form { ClientSize = new System.Drawing.Size(500, 300) };
        Forms.ToolStrip strip = stripKind switch
        {
            "MenuStrip" => new Forms.MenuStrip(),
            "StatusStrip" => new Forms.StatusStrip(),
            _ => new Forms.ToolStrip(),
        };
        form.Controls.Add(strip);
        var surface = new WinFormsDesignSurface { RootForm = form };
        surface.Select(strip);

        if (strip is Forms.MenuStrip)
        {
            var editor = new WinFormsMenuDesignEditor();
            editor.Show("MenuStrip1", [], 400);
            surface.ShowInlineMenuEditor(editor, strip);
        }
        else
        {
            var editor = new WinFormsToolStripDesignEditor();
            editor.Show("Strip1", [], strip is Forms.StatusStrip, 400);
            surface.ShowInlineToolStripEditor(editor, strip);
        }

        var window = new Window { Content = surface, Width = 700, Height = 500 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var input = Assert.Single(surface.GetVisualDescendants().OfType<TextBox>());
        return (window, surface, form, input);
    }

    private static KeyEventArgs ClipboardKey(Key key, KeyModifiers modifiers) => new()
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = key,
        KeyModifiers = modifiers,
    };
}
