using System.Runtime.ExceptionServices;
using SkiaSharp;

namespace System.Drawing.Imaging;

internal static class PngWriter
{
    private const int FractionBits = 16;
    private static readonly uint[] AlphaReciprocals = CreateAlphaReciprocals();

    internal static void Write(Stream stream, SKBitmap pixels, int quality)
    {
        using var pixmap = pixels.PeekPixels();
        if (pixels.ColorType != SKColorType.Bgra8888 || pixels.AlphaType != SKAlphaType.Premul || pixmap.ComputeIsOpaque())
        {
            Encode(stream, pixels, quality);
            return;
        }

        var straightInfo = new SKImageInfo(pixels.Width, pixels.Height, pixels.ColorType, SKAlphaType.Unpremul, pixels.ColorSpace);
        using var straight = new SKBitmap(straightInfo);
        var source = pixels.GetPixelSpan();
        var destination = straight.GetPixelSpan();
        var widthInBytes = pixels.Width * 4;

        for (var row = 0; row < pixels.Height; row++)
        {
            var sourceRow = source.Slice(row * pixels.RowBytes, widthInBytes);
            var destinationRow = destination.Slice(row * straight.RowBytes, widthInBytes);
            ConvertRow(sourceRow, destinationRow);
        }

        Encode(stream, straight, quality);
    }

    private static void ConvertRow(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (var offset = 0; offset < source.Length; offset += 4)
        {
            var alpha = source[offset + 3];
            var reciprocal = AlphaReciprocals[alpha];
            destination[offset] = StraightChannel(source[offset], reciprocal);
            destination[offset + 1] = StraightChannel(source[offset + 1], reciprocal);
            destination[offset + 2] = StraightChannel(source[offset + 2], reciprocal);
            destination[offset + 3] = alpha;
        }
    }

    // The Windows PNG reference rasters agree with a truncated reciprocal
    // instead of the rounding Skia applies when encoding premultiplied input.
    private static byte StraightChannel(byte channel, uint reciprocal) =>
        (byte)Math.Min(255u, (channel * reciprocal) >> FractionBits);

    private static uint[] CreateAlphaReciprocals()
    {
        var reciprocals = new uint[256];
        for (var alpha = 1u; alpha < reciprocals.Length; alpha++)
            reciprocals[alpha] = (255u << FractionBits) / alpha;

        return reciprocals;
    }

    private static void Encode(Stream stream, SKBitmap pixels, int quality)
    {
        using var output = new EncoderStream(stream);
        var encoded = pixels.Encode(output, SKEncodedImageFormat.Png, quality);
        output.ThrowIfWriteFailed();
        if (!encoded)
            throw new IOException("The bitmap could not be encoded as PNG.");
    }

    private sealed class EncoderStream(Stream destination) : SKAbstractManagedWStream
    {
        private ExceptionDispatchInfo? _writeFailure;
        private nint _bytesWritten;

        protected override unsafe bool OnWrite(IntPtr buffer, IntPtr size)
        {
            if (_writeFailure is not null) return false;

            try
            {
                destination.Write(new ReadOnlySpan<byte>((void*)buffer, checked((int)size)));
                _bytesWritten += size;
                return true;
            }
            catch (Exception exception)
            {
                // Crossing Skia's native write callback with an exception would abort the process.
                _writeFailure = ExceptionDispatchInfo.Capture(exception);
                return false;
            }
        }

        protected override IntPtr OnBytesWritten() => _bytesWritten;

        protected override void OnFlush()
        {
            // The caller owns the stream and decides when to flush it.
        }

        internal void ThrowIfWriteFailed() => _writeFailure?.Throw();
    }
}
