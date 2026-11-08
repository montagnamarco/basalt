using SkiaSharp;

namespace System.Drawing.Drawing2D;

/// <summary>A brush that fills with a repeating 8x8 two-colour bitmap pattern.</summary>
public sealed class HatchBrush : Brush
{
    private readonly HatchStyle _hatchStyle;
    private readonly Color _foreColor;
    private readonly Color _backColor;

    public HatchBrush(HatchStyle hatchStyle, Color foreColor)
        : this(hatchStyle, foreColor, Color.Black)
    {
    }

    public HatchBrush(HatchStyle hatchStyle, Color foreColor, Color backColor)
    {
        _hatchStyle = hatchStyle;
        _foreColor = foreColor;
        _backColor = backColor;
    }

    public HatchStyle HatchStyle => _hatchStyle;

    public Color ForegroundColor => _foreColor;

    public Color BackgroundColor => _backColor;

    public override object Clone() => new HatchBrush(_hatchStyle, _foreColor, _backColor);

    /// <summary>
    /// Tiles from local coordinate (0, 0), the same corner the caller's own
    /// path coordinates start from, rather than from the shape being filled:
    /// two overlapping hatch-filled shapes line up exactly as GDI+'s do.
    /// </summary>
    internal override void ApplyTo(SKPaint paint)
    {
        var rows = HatchPatterns.Rows(_hatchStyle);
        using var bitmap = new SKBitmap(8, 8, SKColorType.Bgra8888, SKAlphaType.Unpremul);

        for (var row = 0; row < 8; row++)
        {
            for (var column = 0; column < 8; column++)
            {
                var coverage = GetCoverage(rows, row, column);
                bitmap.SetPixel(column, row, BlendColors(coverage));
            }
        }

        // SKImage.FromBitmap takes its own copy of the pixels, so the shader
        // it hands out keeps working after the local bitmap is disposed here.
        bitmap.SetImmutable();
        using var image = SKImage.FromBitmap(bitmap);

        // The image is copied into the shader; SKPaint.Color must be left at
        // full white so it does not tint the pattern's own colours.
        paint.Color = SKColors.White;
        paint.Shader = image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat);
    }

    private int GetCoverage(byte[] rows, int row, int column)
    {
        var isForeground = (rows[row] & (0x80 >> column)) != 0;
        if (_hatchStyle is not (HatchStyle.ForwardDiagonal
            or HatchStyle.BackwardDiagonal
            or HatchStyle.DiagonalCross))
            return isForeground ? 255 : 0;

        // Windows GDI+ softens only these classic diagonals: its black-on-white
        // raster has values 21 on the line and 191 on each neighbouring pixel.
        if (isForeground)
            return 234;

        var left = (column + 7) % 8;
        var right = (column + 1) % 8;
        var neighbours = (0x80 >> left) | (0x80 >> right);
        return (rows[row] & neighbours) != 0 ? 64 : 0;
    }

    private SKColor BlendColors(int coverage)
    {
        var backgroundCoverage = 255 - coverage;
        var alpha = (_foreColor.A * coverage + _backColor.A * backgroundCoverage + 127) / 255;
        if (alpha == 0)
            return SKColors.Transparent;

        var foregroundWeight = _foreColor.A * coverage;
        var backgroundWeight = _backColor.A * backgroundCoverage;
        var totalWeight = foregroundWeight + backgroundWeight;
        var red = (_foreColor.R * foregroundWeight + _backColor.R * backgroundWeight + totalWeight / 2) / totalWeight;
        var green = (_foreColor.G * foregroundWeight + _backColor.G * backgroundWeight + totalWeight / 2) / totalWeight;
        var blue = (_foreColor.B * foregroundWeight + _backColor.B * backgroundWeight + totalWeight / 2) / totalWeight;
        return new SKColor((byte)red, (byte)green, (byte)blue, (byte)alpha);
    }
}
