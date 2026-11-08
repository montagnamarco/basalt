using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Windows.Forms.Internal.Rendering;
using System.Windows.Forms.Layout;

namespace System.Windows.Forms;

/// <summary>
/// A frame with a caption that groups related controls: the classic etched
/// border, cut at the top left for the caption to sit over.
/// </summary>
[DefaultEvent("Enter")]
[DefaultProperty("Text")]
public partial class GroupBox : Control
{
    /// <summary>How far the caption starts from the frame's left edge, the value WinForms draws it at.</summary>
    private const int CaptionOffset = 8;

    private FlatStyle _flatStyle = FlatStyle.Standard;
    private bool _useCompatibleTextRendering;

    public GroupBox()
    {
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.ContainerControl, true);
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer,
            true);
        base.TabStop = false;
    }

    protected override Size DefaultSize => new(200, 100);

    /// <summary>The default thickness of the frame on every side; the top one is replaced by the font's height when drawing.</summary>
    protected override Padding DefaultPadding => new(3);

    [Localizable(true)]
    [AllowNull]
    public override string Text
    {
        get => base.Text;
        set => base.Text = value;
    }

    [Browsable(true)]
    [EditorBrowsable(EditorBrowsableState.Always)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
    public override bool AutoSize
    {
        get => base.AutoSize;
        set => base.AutoSize = value;
    }

    [DefaultValue(AutoSizeMode.GrowOnly)]
    [Localizable(true)]
    public AutoSizeMode AutoSizeMode
    {
        get => GetAutoSizeMode();
        set
        {
            if (!Enum.IsDefined(value)) throw new InvalidEnumArgumentException(nameof(value), (int)value, typeof(AutoSizeMode));

            SetAutoSizeMode(value);
        }
    }

    [DefaultValue(FlatStyle.Standard)]
    public FlatStyle FlatStyle
    {
        get => _flatStyle;
        set
        {
            if (!Enum.IsDefined(value)) throw new InvalidEnumArgumentException(nameof(value), (int)value, typeof(FlatStyle));

            if (value == _flatStyle) return;

            _flatStyle = value;
            Invalidate();
        }
    }

    [Browsable(false)]
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public new bool TabStop
    {
        get => base.TabStop;
        set => base.TabStop = value;
    }

    /// <summary>Kept for source compatibility; the one skin this renders in never needed GDI+ text measuring.</summary>
    [DefaultValue(false)]
    public bool UseCompatibleTextRendering
    {
        get => _useCompatibleTextRendering;
        set
        {
            if (value == _useCompatibleTextRendering) return;

            _useCompatibleTextRendering = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The area children are arranged in: inset 3 pixels on the left, right
    /// and bottom, and by the caption's line height on top, as WinForms'
    /// GroupBox measures it.
    /// </summary>
    public override Rectangle DisplayRectangle
    {
        get
        {
            var padding = Padding;
            var client = ClientRectangle;
            var top = Math.Max(FontHeight, padding.Top);

            return new Rectangle(
                client.X + padding.Left,
                client.Y + top,
                Math.Max(client.Width - padding.Horizontal, 0),
                Math.Max(client.Height - top - padding.Bottom, 0));
        }
    }

    /// <summary>
    /// What an auto-sized GroupBox needs to show its children: the same
    /// extent the default layout would give a panel, corrected for the
    /// caption's line height replacing the stored top padding.
    /// </summary>
    internal override Size GetPreferredSizeCore(Size proposedSize)
    {
        var preferred = DefaultLayout.PreferredSize(this, proposedSize);
        var extraTop = Math.Max(FontHeight - Padding.Top, 0);

        return new Size(preferred.Width, preferred.Height + extraTop);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);

        // The caption's line height moves the frame and so the children: the parent must measure this control again too.
        if (AutoSize) Parent?.DoLayout(this, PropertyNames.Font);
    }

    /// <summary>A GroupBox cannot take the focus itself; its mnemonic selects the first control after it instead.</summary>
    protected internal override bool ProcessMnemonic(char charCode)
    {
        if (!CanSelectForMnemonic() || !IsMnemonic(charCode, Text)) return false;

        return SelectNextControl(null, true, true, true, false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        var text = Text;
        var textSize = string.IsNullOrEmpty(text) ? Size.Empty : TextRenderer.MeasureText(text, Font);

        // The etched frame starts low enough that the caption's text sits astride its top edge.
        var captionHeight = string.IsNullOrEmpty(text) ? FontHeight : textSize.Height;
        var frameTop = captionHeight / 2;
        var frame = new Rectangle(0, frameTop, ClientSize.Width, Math.Max(ClientSize.Height - frameTop, 0));

        var portable = PortableVisualStylesEnabled
            && _flatStyle is not (FlatStyle.Flat or FlatStyle.Popup)
            && !HasExplicitAppearanceBackColor;
        var palette = portable ? PortableVisualStyles.Palette(PortableVisualStylePlatform) : null;

        if (palette is null)
        {
            if (string.IsNullOrEmpty(text)) PaintClassicFrame(graphics, frameTop);
            else ControlPaint.DrawBorder3D(graphics, frame, Border3DStyle.Etched);
        }
        else if (frame.Width > 0 && frame.Height > 0)
        {
            using var border = new Pen(Enabled ? palette.Border : palette.DisabledText);
            graphics.DrawRectangle(border, frame.X, frame.Y, frame.Width - 1, frame.Height - 1);
        }

        if (!string.IsNullOrEmpty(text))
        {
            var textBounds = new Rectangle(CaptionOffset, 0, textSize.Width, textSize.Height);

            // The border line drawn under the caption is covered by the control's own background before the text is drawn over it.
            using var backBrush = new SolidBrush(BackColor.A == 255 ? BackColor : SystemColors.Control);
            graphics.FillRectangle(backBrush, textBounds);

            var color = !Enabled ? palette?.DisabledText ?? SystemColors.GrayText
                : palette is not null && !HasExplicitAppearanceForeColor ? palette.Text : ForeColor;
            TextRenderer.DrawText(graphics, text, Font, textBounds, color, TextFormatFlags.Default);
        }

        base.OnPaint(e);
    }

    private void PaintClassicFrame(Graphics graphics, int frameTop)
    {
        if (ClientSize.Width < 2 || ClientSize.Height <= frameTop) return;

        var frameColors = ClassicGroupBoxFrameColors.From(GetClassicFrameBackColor());

        // The classic group box offsets the light outline down and right from the dark one.
        using var light = new Pen(frameColors.Light);
        using var dark = new Pen(frameColors.Dark);
        graphics.DrawRectangle(light, 1, frameTop, ClientSize.Width - 2, ClientSize.Height - frameTop - 1);
        graphics.DrawRectangle(dark, 0, frameTop - 1, ClientSize.Width - 2, ClientSize.Height - frameTop - 1);
        using var corner = new SolidBrush(frameColors.Light);
        graphics.FillRectangle(corner, ClientSize.Width - 1, frameTop - 1, 1, 1);
        graphics.FillRectangle(corner, 0, ClientSize.Height - 1, 1, 1);
    }

    private Color GetClassicFrameBackColor()
    {
        var color = BackColor;
        var ancestor = Parent;

        while (color.A < 255 && ancestor is not null)
        {
            color = ancestor.BackColor;
            ancestor = ancestor.Parent;
        }

        return color.A == 255 ? color : SystemColors.Control;
    }

    public override string ToString() => $"{base.ToString()}, Text: {Text}";
}
