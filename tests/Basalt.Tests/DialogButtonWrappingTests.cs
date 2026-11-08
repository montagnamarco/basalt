using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Basalt.Shell;

namespace Basalt.Tests;

public sealed class DialogButtonWrappingTests
{
    [AvaloniaTheory]
    [InlineData(280)]
    [InlineData(640)]
    public void AllDialogActionsRemainVisibleAndCancelStaysAtTheRightEdge(int width)
    {
        var color = Color.Parse("#BB1144");
        var save = new Button { Content = "Save documents", Width = 150, Height = 34, IsDefault = true };
        var discard = new Button { Content = "Do not save", Width = 150, Height = 34 };
        var cancel = new Button { Content = "Cancel", Width = 90, Height = 34, IsCancel = true };
        var buttons = new[] { save, discard, cancel };
        foreach (var button in buttons) button.Background = new SolidColorBrush(color);

        var window = new Window
        {
            Width = width,
            Height = 220,
            Content = new Border { Padding = new Thickness(20), Child = DialogButtons.Row(buttons) }
        };
        window.Show();
        try
        {
            window.UpdateLayout();
            foreach (var button in buttons)
            {
                var point = button.TranslatePoint(default, window)!.Value;
                Assert.True(point.X >= 19 && point.X + button.Bounds.Width <= window.ClientSize.Width - 19,
                    "A translated or enlarged dialog action is clipped horizontally.");
                Assert.True(point.Y >= 0 && point.Y + button.Bounds.Height <= window.ClientSize.Height);
            }

            var right = cancel.TranslatePoint(default, window)!.Value.X + cancel.Bounds.Width;
            Assert.InRange(right, window.ClientSize.Width - 21, window.ClientSize.Width - 19);
            var raster = Raster.Of(window);
            foreach (var button in buttons)
            {
                var point = button.TranslatePoint(new Point(6, 6), window)!.Value;
                Assert.True(raster.Contains(new PixelRect((int)point.X, (int)point.Y, 3, 3), color));
            }
        }
        finally
        {
            window.Close();
        }
    }
}
