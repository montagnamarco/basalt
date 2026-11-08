using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace System.Windows.Forms;

/// <summary>A slider: a thumb the user drags or steps with the keyboard along a channel of ticks.</summary>
[DefaultProperty("Value")]
[DefaultEvent("Scroll")]
[DefaultBindingProperty("Value")]
public partial class TrackBar : Control, ISupportInitialize
{
    private int _minimum;
    private int _maximum = 10;
    private int _value;
    private int _smallChange = 1;
    private int _largeChange = 5;
    private int _tickFrequency = 1;
    private TickStyle _tickStyle = TickStyle.BottomRight;
    private Orientation _orientation;
    private bool _dragging;
    private int? _requestedHorizontalLength;
    private int? _requestedVerticalLength;

    /// <summary>The thumb's length along the axis it travels.</summary>
    private const int ThumbLength = 10;

    /// <summary>The strip reserved for tick marks on a side TickStyle asks for.</summary>
    private const int TickBand = 8;

    public TrackBar()
    {
        // TrackBar is native in WinForms: it paints and handles its mouse
        // through Control's default-procedure hooks, not OnPaint/OnMouseDown.
        SetStyle(ControlStyles.UserPaint, false);
        AutoSize = true;
    }

    protected override Size DefaultSize => _orientation == Orientation.Horizontal ? new Size(104, 45) : new Size(45, 104);

    [Browsable(true)]
    [EditorBrowsable(EditorBrowsableState.Always)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
    public override bool AutoSize
    {
        get => base.AutoSize;
        set
        {
            if (value == base.AutoSize) return;

            base.AutoSize = value;
            AdjustSize();
        }
    }

    [DefaultValue(Orientation.Horizontal)]
    public Orientation Orientation
    {
        get => _orientation;
        set
        {
            if (!Enum.IsDefined(value)) throw new InvalidEnumArgumentException(nameof(value), (int)value, typeof(Orientation));
            if (_orientation == value) return;

            _orientation = value;
            var requestedLength = value == Orientation.Horizontal ? _requestedHorizontalLength : _requestedVerticalLength;
            if (requestedLength.HasValue)
            {
                Size = value == Orientation.Horizontal
                    ? new Size(requestedLength.Value, Height)
                    : new Size(Width, requestedLength.Value);
            }
            AdjustSize();
            Invalidate();
        }
    }

    [DefaultValue(0)]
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

    [DefaultValue(10)]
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

    public void SetRange(int minValue, int maxValue)
    {
        if (maxValue < minValue) maxValue = minValue;

        Minimum = minValue;
        Maximum = maxValue;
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

    [DefaultValue(1)]
    public int SmallChange
    {
        get => _smallChange;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _smallChange = value;
        }
    }

    [DefaultValue(5)]
    public int LargeChange
    {
        get => _largeChange;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _largeChange = value;
        }
    }

    [DefaultValue(1)]
    public int TickFrequency
    {
        get => _tickFrequency;
        set
        {
            if (_tickFrequency == value) return;

            _tickFrequency = value;
            Invalidate();
        }
    }

    [DefaultValue(TickStyle.BottomRight)]
    public TickStyle TickStyle
    {
        get => _tickStyle;
        set
        {
            if (!Enum.IsDefined(value)) throw new InvalidEnumArgumentException(nameof(value), (int)value, typeof(TickStyle));
            if (_tickStyle == value) return;

            _tickStyle = value;
            Invalidate();
        }
    }

    public event EventHandler? Scroll;

    protected virtual void OnScroll(EventArgs e) => Scroll?.Invoke(this, e);

    public event EventHandler? ValueChanged;

    protected virtual void OnValueChanged(EventArgs e) => ValueChanged?.Invoke(this, e);

    private void SetValueCore(int value)
    {
        if (_value == value) return;

        _value = value;
        Invalidate();
        OnValueChanged(EventArgs.Empty);
    }

    /// <summary>A keyboard or mouse gesture: the value changes (raising ValueChanged), then Scroll says the user did it.</summary>
    private void UserSetValue(int target)
    {
        target = Math.Clamp(target, _minimum, _maximum);
        SetValueCore(target);
        OnScroll(EventArgs.Empty);
    }

    public void BeginInit()
    {
    }

    public void EndInit()
    {
    }

    private void AdjustSize()
    {
        if (!AutoSize) return;

        var preferred = GetPreferredSize(Size.Empty);
        if (preferred != Size) Size = preferred;
    }

    internal override Size GetPreferredSizeCore(Size proposedSize)
    {
        return _orientation == Orientation.Horizontal ? new Size(Width, 45) : new Size(45, Height);
    }

    protected override bool IsInputKey(Keys keyData)
    {
        return keyData switch
        {
            Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End => true,
            _ => base.IsInputKey(keyData),
        };
    }

    /// <summary>A key its KeyDown handlers left unhandled: the native track bar steps itself.</summary>
    internal override void DefaultKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Left:
            case Keys.Up:
                UserSetValue(_value - _smallChange);
                e.Handled = true;
                break;

            case Keys.Right:
            case Keys.Down:
                UserSetValue(_value + _smallChange);
                e.Handled = true;
                break;

            case Keys.PageUp:
                UserSetValue(_value - _largeChange);
                e.Handled = true;
                break;

            case Keys.PageDown:
                UserSetValue(_value + _largeChange);
                e.Handled = true;
                break;

            case Keys.Home:
                UserSetValue(_minimum);
                e.Handled = true;
                break;

            case Keys.End:
                UserSetValue(_maximum);
                e.Handled = true;
                break;
        }
    }

    /// <summary>A mouse press on the native track bar, before OnMouseDown: it jumps the thumb to the click and starts dragging.</summary>
    internal override void DefaultMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (CanSelect) Focus();

        _dragging = true;
        UserSetValue(ValueFromPoint(e.Location));
    }

    internal override void DefaultMouseMove(MouseEventArgs e)
    {
        if (_dragging && Capture) UserSetValue(ValueFromPoint(e.Location));
    }

    internal override void DefaultMouseUp(MouseEventArgs e)
    {
        _dragging = false;
    }

    /// <summary>The area left for the channel and thumb, once TickStyle's bands are taken out of the client area.</summary>
    private Rectangle TrackArea()
    {
        var client = ClientRectangle;
        var leading = _tickStyle is TickStyle.TopLeft or TickStyle.Both ? TickBand : 0;
        var trailing = _tickStyle is TickStyle.BottomRight or TickStyle.Both ? TickBand : 0;

        return _orientation == Orientation.Horizontal
            ? Rectangle.FromLTRB(client.Left, client.Top + leading, client.Right, client.Bottom - trailing)
            : Rectangle.FromLTRB(client.Left + leading, client.Top, client.Right - trailing, client.Bottom);
    }

    /// <summary>The line the thumb's centre travels along, inset by half the thumb's length at each end.</summary>
    private Rectangle ChannelBounds()
    {
        var area = TrackArea();
        if (!PortableVisualStylesEnabled)
        {
            var axisLength = _orientation == Orientation.Horizontal ? Width : Height;
            var start = Math.Min(13, Math.Max(axisLength / 2, 0));
            var end = Math.Max(start, axisLength - 14);
            return _orientation == Orientation.Horizontal
                ? Rectangle.FromLTRB(start, area.Top, end, area.Bottom)
                : Rectangle.FromLTRB(area.Left, start, area.Right, end);
        }
        if (!UsePortableRoundThumb)
        {
            return _orientation == Orientation.Horizontal
                ? Rectangle.FromLTRB(area.Left + ThumbLength / 2, area.Top,
                    area.Right - ThumbLength / 2, area.Bottom)
                : Rectangle.FromLTRB(area.Left, area.Top + ThumbLength / 2,
                    area.Right, area.Bottom - ThumbLength / 2);
        }

        var diameter = RoundThumbDiameter(area);
        var horizontalInset = Math.Min(diameter / 2, Math.Max(area.Width / 2, 0));
        var verticalInset = Math.Min(diameter / 2, Math.Max(area.Height / 2, 0));

        return _orientation == Orientation.Horizontal
            ? Rectangle.FromLTRB(area.Left + horizontalInset, area.Top,
                area.Right - horizontalInset, area.Bottom)
            : Rectangle.FromLTRB(area.Left, area.Top + verticalInset,
                area.Right, area.Bottom - verticalInset);
    }

    private double FractionOf(int value)
    {
        var range = (long)_maximum - _minimum;
        var fraction = range <= 0 ? 0 : ((long)value - _minimum) / (double)range;

        // A vertical track bar reads like a volume slider: up is more, as Windows draws it.
        return _orientation == Orientation.Vertical ? 1 - fraction : fraction;
    }

    private Rectangle ThumbBounds()
    {
        var area = TrackArea();
        var channel = ChannelBounds();
        var fraction = FractionOf(_value);

        if (!PortableVisualStylesEnabled)
        {
            var axisPosition = (_orientation == Orientation.Horizontal ? channel.Left : channel.Top)
                + (int)Math.Floor(fraction * (_orientation == Orientation.Horizontal ? channel.Width : channel.Height) + 0.5);
            var crossPosition = ClassicCrossPosition();
            if (_orientation == Orientation.Vertical && _tickStyle == TickStyle.Both) crossPosition--;

            return _orientation == Orientation.Horizontal
                ? new Rectangle(axisPosition - 5, crossPosition, 11, 22)
                : new Rectangle(crossPosition, axisPosition - 5, 22, 11);
        }

        if (UsePortableRoundThumb)
        {
            var diameter = RoundThumbDiameter(area);
            if (diameter <= 0) return Rectangle.Empty;

            if (_orientation == Orientation.Horizontal)
            {
                var roundCenter = channel.Left + (int)Math.Round(fraction * channel.Width);
                return new Rectangle(roundCenter - diameter / 2,
                    area.Top + (area.Height - diameter) / 2, diameter, diameter);
            }

            var roundCenterY = channel.Top + (int)Math.Round(fraction * channel.Height);
            return new Rectangle(area.Left + (area.Width - diameter) / 2,
                roundCenterY - diameter / 2, diameter, diameter);
        }

        if (_orientation == Orientation.Horizontal)
        {
            var center = channel.Left + (int)Math.Round(fraction * channel.Width);
            return new Rectangle(center - ThumbLength / 2, area.Top, ThumbLength, area.Height);
        }

        var centerY = channel.Top + (int)Math.Round(fraction * channel.Height);
        return new Rectangle(area.Left, centerY - ThumbLength / 2, area.Width, ThumbLength);
    }

    private int ValueFromPoint(Point location)
    {
        var channel = ChannelBounds();
        var range = _maximum - _minimum;
        if (range <= 0) return _minimum;

        if (_orientation == Orientation.Horizontal)
        {
            if (channel.Width <= 0) return _value;

            var position = Math.Clamp(location.X - channel.Left, 0, channel.Width);
            return _minimum + (int)Math.Round(position / (double)channel.Width * range);
        }

        if (channel.Height <= 0) return _value;

        var positionY = Math.Clamp(location.Y - channel.Top, 0, channel.Height);
        var fraction = 1 - positionY / (double)channel.Height;

        return _minimum + (int)Math.Round(fraction * range);
    }

    internal override void DefaultPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        if (!PortableVisualStylesEnabled)
        {
            DrawClassicTrackBar(graphics);
            return;
        }

        var area = TrackArea();
        var channel = ChannelBounds();

        DrawGroove(graphics, channel);
        DrawTicks(graphics, area, channel);
        DrawThumb(graphics, ThumbBounds());
    }

    private int ClassicCrossPosition()
    {
        var crossLength = _orientation == Orientation.Horizontal ? Height : Width;
        if (_tickStyle == TickStyle.Both) return (crossLength - 22) / 2;
        return _tickStyle == TickStyle.TopLeft ? 10 : 2;
    }

    private void DrawClassicTrackBar(Graphics graphics)
    {
        using var background = new SolidBrush(BackColor);
        graphics.FillRectangle(background, ClientRectangle);

        var channel = ChannelBounds();
        var crossPosition = ClassicCrossPosition();
        var axisLength = _orientation == Orientation.Horizontal ? Width : Height;
        var grooveLength = Math.Max(0, axisLength - 16);
        var groove = _orientation == Orientation.Horizontal
            ? new Rectangle(8, crossPosition + (_tickStyle == TickStyle.TopLeft ? 10 : 8), grooveLength, 4)
            : new Rectangle(crossPosition + 8, 8, 4, grooveLength);
        ControlPaint.DrawBorder3D(graphics, groove, Border3DStyle.Sunken);

        DrawClassicTicks(graphics, channel, crossPosition);
        var thumb = ThumbBounds();
        var state = Enabled ? VisualStyles.TrackBarThumbState.Normal : VisualStyles.TrackBarThumbState.Disabled;
        if (_tickStyle == TickStyle.Both)
        {
            if (_orientation == Orientation.Horizontal) TrackBarRenderer.DrawHorizontalThumb(graphics, thumb, state);
            else TrackBarRenderer.DrawVerticalThumb(graphics, thumb, state);
        }
        else if (_orientation == Orientation.Horizontal)
        {
            if (_tickStyle == TickStyle.TopLeft) TrackBarRenderer.DrawTopPointingThumb(graphics, thumb, state);
            else TrackBarRenderer.DrawBottomPointingThumb(graphics, thumb, state);
        }
        else
        {
            if (_tickStyle == TickStyle.TopLeft) TrackBarRenderer.DrawLeftPointingThumb(graphics, thumb, state);
            else TrackBarRenderer.DrawRightPointingThumb(graphics, thumb, state);
        }

        if (Focused && ShowFocusCues)
        {
            var focusColor = Color.FromArgb(255 - BackColor.R, 255 - BackColor.G, 255 - BackColor.B);
            using var focus = new SolidBrush(focusColor);
            for (var x = 0; x < Width; x++)
            {
                if (x % 2 != 0) graphics.FillRectangle(focus, x, 0, 1, 1);
                if ((x + Height - 1) % 2 != 0) graphics.FillRectangle(focus, x, Height - 1, 1, 1);
            }
            for (var y = 0; y < Height; y++)
            {
                if (y % 2 != 0) graphics.FillRectangle(focus, 0, y, 1, 1);
                if ((Width - 1 + y) % 2 != 0) graphics.FillRectangle(focus, Width - 1, y, 1, 1);
            }
        }
    }

    private void DrawClassicTicks(Graphics graphics, Rectangle channel, int crossPosition)
    {
        if (_tickStyle == TickStyle.None || _tickFrequency <= 0 || _maximum <= _minimum) return;

        using var tick = new SolidBrush(Color.Black);
        var axisStart = _orientation == Orientation.Horizontal ? channel.Left : channel.Top;
        var axisLength = _orientation == Orientation.Horizontal ? channel.Width : channel.Height;
        var reversed = _orientation == Orientation.Vertical;

        foreach (var (offset, isEndpoint) in ClassicTickPositions(_minimum, _maximum, _tickFrequency, axisLength, reversed))
        {
            var axisPosition = axisStart + offset;
            var tickLength = isEndpoint ? 4 : 3;
            if (_tickStyle is TickStyle.TopLeft or TickStyle.Both)
            {
                var leading = crossPosition - (_orientation == Orientation.Horizontal ? 1 : 2) - tickLength;
                if (_orientation == Orientation.Horizontal) graphics.FillRectangle(tick, axisPosition, leading, 1, tickLength);
                else graphics.FillRectangle(tick, leading, axisPosition, tickLength, 1);
            }
            if (_tickStyle is TickStyle.BottomRight or TickStyle.Both)
            {
                var trailing = crossPosition + (_orientation == Orientation.Horizontal ? 23 : 22);
                if (_orientation == Orientation.Horizontal) graphics.FillRectangle(tick, axisPosition, trailing, 1, tickLength);
                else graphics.FillRectangle(tick, trailing, axisPosition, tickLength, 1);
            }
        }
    }

    internal static IEnumerable<(int Offset, bool IsEndpoint)> ClassicTickPositions(
        int minimum, int maximum, int frequency, int axisLength, bool reversed)
    {
        if (maximum <= minimum || frequency <= 0 || axisLength < 0) yield break;

        var range = (long)maximum - minimum;
        var lastTickIndex = range / frequency;
        if (axisLength == 0)
        {
            yield return (0, true);
            yield break;
        }

        // At most one candidate per visible pixel is needed even for the full Int32 range.
        for (long pixel = 0; pixel <= axisLength; pixel++)
        {
            var offset = (int)pixel;
            var fraction = reversed ? 1 - offset / (double)axisLength : offset / (double)axisLength;
            var tickIndex = (long)Math.Floor(fraction * range / frequency + 0.5);
            tickIndex = Math.Clamp(tickIndex, 0, lastTickIndex);
            var tickValueOffset = tickIndex * frequency;
            var tickFraction = tickValueOffset / (double)range;
            if (reversed) tickFraction = 1 - tickFraction;

            var tickOffset = (int)Math.Floor(tickFraction * axisLength + 0.5);
            if (tickOffset != offset) continue;

            var isEndpoint = tickIndex == 0 || tickValueOffset == range;
            if (offset == (reversed ? axisLength : 0)) isEndpoint = true;
            if (range % frequency == 0 && offset == (reversed ? 0 : axisLength)) isEndpoint = true;
            yield return (offset, isEndpoint);
        }
    }

    private void DrawGroove(Graphics graphics, Rectangle channel)
    {
        var groove = _orientation == Orientation.Horizontal
            ? new Rectangle(channel.Left, channel.Top + channel.Height / 2 - 2, channel.Width, 4)
            : new Rectangle(channel.Left + channel.Width / 2 - 2, channel.Top, 4, channel.Height);

        if (PortableVisualStylesEnabled)
        {
            PaintPortableTrack(graphics, groove);
        }
        else
        {
            ControlPaint.DrawBorder3D(graphics, groove, Border3DStyle.Sunken);
        }
    }

    private void DrawTicks(Graphics graphics, Rectangle area, Rectangle channel)
    {
        if (_tickStyle == TickStyle.None || _tickFrequency <= 0) return;

        var range = _maximum - _minimum;
        if (range <= 0) return;

        using var pen = new Pen(PortableVisualStylesEnabled
            ? Internal.Rendering.PortableVisualStyles.Palette(PortableVisualStylePlatform).Border : SystemColors.ControlDark);

        for (var tickValue = _minimum; tickValue <= _maximum; tickValue += _tickFrequency)
        {
            var fraction = FractionOf(tickValue);

            if (_orientation == Orientation.Horizontal)
            {
                var x = channel.Left + (int)Math.Round(fraction * channel.Width);

                if (_tickStyle is TickStyle.TopLeft or TickStyle.Both) graphics.DrawLine(pen, x, area.Top, x, area.Top - TickBand / 2);
                if (_tickStyle is TickStyle.BottomRight or TickStyle.Both) graphics.DrawLine(pen, x, area.Bottom, x, area.Bottom + TickBand / 2);
            }
            else
            {
                var y = channel.Top + (int)Math.Round(fraction * channel.Height);

                if (_tickStyle is TickStyle.TopLeft or TickStyle.Both) graphics.DrawLine(pen, area.Left, y, area.Left - TickBand / 2, y);
                if (_tickStyle is TickStyle.BottomRight or TickStyle.Both) graphics.DrawLine(pen, area.Right, y, area.Right + TickBand / 2, y);
            }
        }
    }

    private void DrawThumb(Graphics graphics, Rectangle thumb)
    {
        if (PortableVisualStylesEnabled)
        {
            PaintPortableThumb(graphics, thumb);
        }
        else
        {
            ControlPaint.DrawButton(graphics, thumb, Enabled ? ButtonState.Normal : ButtonState.Inactive);
        }
    }

    public override string ToString() => $"{base.ToString()}, Minimum: {Minimum}, Maximum: {Maximum}, Value: {Value}";
}
