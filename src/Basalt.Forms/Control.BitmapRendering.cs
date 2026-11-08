using System.Drawing;
using SkiaSharp;

namespace System.Windows.Forms;

public partial class Control
{
    [ThreadStatic]
    private static int t_bitmapDrawingDepth;

    internal static bool IsDrawingToBitmap => t_bitmapDrawingDepth > 0;

    private void PaintBitmapClient(SKCanvas canvas)
    {
        var depth = canvas.SaveCount;
        canvas.Save();
        try
        {
            using var graphics = Graphics.FromCanvas(canvas);
            using var arguments = new PaintEventArgs(graphics, ClientRectangle);
            OnPrint(arguments);
        }
        catch (Exception exception) when (IsAncestorSiteInDesignMode)
        {
            canvas.RestoreToCount(depth);
            DesignTimeErrorFrame.Draw(canvas, ToSkia(ClientRectangle), exception);
            NotifyDesignTimePaintFailed(exception);
        }
        finally
        {
            canvas.RestoreToCount(depth);
        }
    }
}
