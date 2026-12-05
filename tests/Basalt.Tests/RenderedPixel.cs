using Avalonia;
using Avalonia.Media.Imaging;
using Drawing = System.Drawing;

namespace Basalt.Tests;

internal static class RenderedPixel
{
    internal static Drawing.Color Read(Visual visual, PixelSize size, int column, int row)
    {
        using var target = new RenderTargetBitmap(size);
        target.Render(visual);
        // PNG decoding supplies named channels regardless of the native framebuffer order.
        using var stream = new MemoryStream();
        target.Save(stream);
        stream.Position = 0;
        using var bitmap = new Drawing.Bitmap(stream);
        return bitmap.GetPixel(column, row);
    }
}
