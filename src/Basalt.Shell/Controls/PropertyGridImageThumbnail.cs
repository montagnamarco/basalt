using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Basalt.Shell.Controls;

/// <summary>A row-owned thumbnail that can survive visual-tree reparenting.</summary>
internal sealed class PropertyGridImageThumbnail : Image
{
    private readonly byte[] _encodedImage;
    private Bitmap? _bitmap;

    public PropertyGridImageThumbnail(byte[] encodedImage)
    {
        _encodedImage = encodedImage.ToArray();
        Name = "PropertyGridThumbnail";
        Width = 16;
        Height = 16;
        Stretch = Stretch.Uniform;
        Margin = new Thickness(2, 0, 2, 0);
        VerticalAlignment = VerticalAlignment.Center;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        if (_bitmap is not null) return;
        try
        {
            using var stream = new MemoryStream(_encodedImage);
            _bitmap = new Bitmap(stream);
            Source = _bitmap;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An invalid component image has a value but cannot have a preview.
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        base.OnDetachedFromVisualTree(args);
    }
}
