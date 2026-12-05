using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms.Internal.Rendering;

namespace System.Windows.Forms;

/// <summary>A sunken bar that fills with SystemColors.Highlight to show how much of a task is done.</summary>
[DefaultProperty("Value")]
[DefaultBindingProperty("Value")]
public partial class ProgressBar : Control
{
    private static readonly Color s_defaultForeColor = SystemColors.Highlight;

    private int _minimum;
    private int _maximum = 100;
    private int _value;
    private int _step = 10;
    private ProgressBarStyle _style = ProgressBarStyle.Blocks;
    private int _marqueeAnimationSpeed = 100;
    private Timer? _marqueeTimer;
    private int _marqueeOffset;

    /// <summary>The pixel gap between segments in the classic Blocks style.</summary>
    private const int BlockGap = 2;

    /// <summary>The sliding block of the Marquee style is this fraction of the bar's width.</summary>
    private const int MarqueeBlockFraction = 3;

    /// <summary>How far the marquee block moves on each tick.</summary>
    private const int MarqueeStep = 4;

    public ProgressBar()
    {
        // ProgressBar is native in WinForms: it paints through Control's
        // default-procedure hook, not OnPaint, and takes no input of its own.
        SetStyle(ControlStyles.UserPaint, false);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        ForeColor = s_defaultForeColor;
    }

    protected override Size DefaultSize => new(100, 23);

    [DefaultValue(0)]
    [RefreshProperties(RefreshProperties.Repaint)]
    public int Minimum
    {
        get => _minimum;
        set
        {
            if (_minimum == value) return;

            _minimum = value;
            if (_maximum < _minimum) _maximum = _minimum;

            if (_value < _minimum) SetValueCore(_minimum);
            else if (_value > _maximum) SetValueCore(_maximum);

            Invalidate();
        }
    }

    [DefaultValue(100)]
    [RefreshProperties(RefreshProperties.Repaint)]
    public int Maximum
    {
        get => _maximum;
        set
        {
            if (_maximum == value) return;

            _maximum = value;
            if (_minimum > _maximum) _minimum = _maximum;

            if (_value > _maximum) SetValueCore(_maximum);

            Invalidate();
        }
    }

    [DefaultValue(0)]
    [Bindable(true)]
    public int Value
    {
        get => _value;
        set
        {
            if (value < _minimum || value > _maximum)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"'{value}' is not a valid value for 'Value'. 'Value' should be between 'Minimum' and 'Maximum'.");
            }

            SetValueCore(value);
        }
    }

    [DefaultValue(10)]
    public int Step
    {
        get => _step;
        set => _step = value;
    }

    [Browsable(true)]
    [EditorBrowsable(EditorBrowsableState.Always)]
    [DefaultValue(ProgressBarStyle.Blocks)]
    public ProgressBarStyle Style
    {
        get => _style;
        set
        {
            if (!Enum.IsDefined(value)) throw new InvalidEnumArgumentException(nameof(value), (int)value, typeof(ProgressBarStyle));
            if (_style == value) return;

            _style = value;
            UpdateMarqueeTimer();
            Invalidate();
        }
    }

    [DefaultValue(100)]
    public int MarqueeAnimationSpeed
    {
        get => _marqueeAnimationSpeed;
        set
        {
            if (_marqueeAnimationSpeed == value) return;

            _marqueeAnimationSpeed = value;
            UpdateMarqueeTimer();
        }
    }

    /// <summary>Advances Value by Step, never past Maximum.</summary>
    public void PerformStep() => Increment(_step);

    /// <summary>Advances Value by an arbitrary amount, clamped to stay within Minimum and Maximum.</summary>
    public void Increment(int value)
    {
        var target = (int)Math.Clamp((long)_value + value, _minimum, _maximum);
        SetValueCore(target);
    }

    private void SetValueCore(int value)
    {
        if (_value == value) return;

        _value = value;
        if (_style != ProgressBarStyle.Marquee) Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateMarqueeTimer();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _marqueeTimer?.Dispose();
        _marqueeTimer = null;
        base.OnHandleDestroyed(e);
    }

    /// <summary>Starts or stops the sliding block: it animates only while the bar is a created Marquee.</summary>
    private void UpdateMarqueeTimer()
    {
        var shouldAnimate = _style == ProgressBarStyle.Marquee && IsHandleCreated && _marqueeAnimationSpeed > 0;

        if (shouldAnimate)
        {
            _marqueeTimer ??= CreateMarqueeTimer();
            _marqueeTimer.Interval = _marqueeAnimationSpeed;
            _marqueeTimer.Start();
        }
        else
        {
            _marqueeTimer?.Stop();
        }
    }

    private Timer CreateMarqueeTimer()
    {
        var timer = new Timer();
        timer.Tick += (_, _) =>
        {
            _marqueeOffset += MarqueeStep;
            Invalidate();
        };

        return timer;
    }

    /// <summary>How far through the range Value sits, 0 to 1.</summary>
    private double Fraction()
    {
        var range = _maximum - _minimum;
        if (range <= 0) return 0;

        return Math.Clamp((_value - _minimum) / (double)range, 0, 1);
    }

    internal override void DefaultPaint(PaintEventArgs e)
    {
        if (PortableVisualStylesEnabled)
        {
            PaintPortableProgress(e.Graphics);
            return;
        }

        var graphics = e.Graphics;
        var bounds = ClientRectangle;
        PaintFrame(graphics, bounds);

        var interior = Rectangle.Inflate(bounds, -2, -2);

        switch (_style)
        {
            case ProgressBarStyle.Marquee:
                PaintMarquee(graphics, interior);
                break;

            case ProgressBarStyle.Continuous:
                PaintContinuous(graphics, interior);
                break;

            default:
                PaintBlocks(graphics, interior);
                break;
        }
    }

    private static void PaintFrame(Graphics graphics, Rectangle bounds)
    {
        using var face = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.Control));
        graphics.FillRectangle(face, bounds);

        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        using var shadow = new SolidBrush(ClassicControlPalette.Resolve(SystemColors.ControlDark));
        using var highlight = new SolidBrush(SystemColors.ControlLightLight);

        // The native classic control has one dark top and left pixel, then one light right and bottom pixel.
        graphics.FillRectangle(shadow, bounds.Left, bounds.Top, bounds.Width, 1);
        graphics.FillRectangle(shadow, bounds.Left, bounds.Top, 1, bounds.Height);
        graphics.FillRectangle(highlight, bounds.Right - 1, bounds.Top, 1, bounds.Height);
        graphics.FillRectangle(highlight, bounds.Left, bounds.Bottom - 1, bounds.Width, 1);
    }

    private void PaintContinuous(Graphics graphics, Rectangle interior)
    {
        var width = (int)(interior.Width * Fraction());
        if (width <= 0) return;

        using var brush = new SolidBrush(ForeColor);
        graphics.FillRectangle(brush, interior.Left, interior.Top, width, interior.Height);
    }

    private void PaintBlocks(Graphics graphics, Rectangle interior)
    {
        var fillBounds = new Rectangle(interior.Left, interior.Top, Math.Max(interior.Width - 1, 0), interior.Height);
        if (fillBounds.Width <= 0 || fillBounds.Height <= 0) return;

        var filledWidth = (int)(fillBounds.Width * Fraction());
        if (filledWidth <= 0) return;

        var chunkWidth = Math.Max(interior.Height * 2 / 3, 1);
        var chunkStep = chunkWidth + BlockGap;
        using var brush = new SolidBrush(ForeColor);

        var x = fillBounds.Left;
        var fillEnd = fillBounds.Left + filledWidth;
        while (x < fillEnd && x < fillBounds.Right)
        {
            var blockWidth = Math.Min(chunkWidth, fillBounds.Right - x);
            graphics.FillRectangle(brush, x, fillBounds.Top, blockWidth, fillBounds.Height);
            x += chunkStep;
        }
    }

    private void PaintMarquee(Graphics graphics, Rectangle interior)
    {
        if (interior.Width <= 0 || interior.Height <= 0) return;

        var blockWidth = Math.Max(interior.Width / MarqueeBlockFraction, 1);
        var travel = interior.Width + blockWidth;
        var x = interior.Left - blockWidth + _marqueeOffset % travel;

        using var brush = new SolidBrush(ForeColor);
        var clipped = Rectangle.Intersect(interior, new Rectangle(x, interior.Top, blockWidth, interior.Height));
        if (!clipped.IsEmpty) graphics.FillRectangle(brush, clipped);
    }

    public override string ToString() => $"{base.ToString()}, Minimum: {Minimum}, Maximum: {Maximum}, Value: {Value}";
}
