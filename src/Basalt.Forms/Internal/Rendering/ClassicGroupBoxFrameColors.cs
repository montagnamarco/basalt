using System.Drawing;

namespace System.Windows.Forms.Internal.Rendering;

internal readonly record struct ClassicGroupBoxFrameColors(Color Light, Color Dark)
{
    internal static ClassicGroupBoxFrameColors From(Color backColor)
    {
        if (backColor.ToKnownColor() == SystemColors.Control.ToKnownColor())
        {
            return new ClassicGroupBoxFrameColors(SystemColors.ControlLightLight, SystemColors.ControlDark);
        }

        var hls = HlsColor.From(backColor);
        return new ClassicGroupBoxFrameColors(hls.Lighter(), hls.Darker());
    }

    private readonly record struct HlsColor(int Hue, int Lightness, int Saturation)
    {
        private const int HueRange = 240;
        private const int RgbRange = 255;

        internal static HlsColor From(Color color)
        {
            var red = color.R;
            var green = color.G;
            var blue = color.B;
            var maximum = Math.Max(red, Math.Max(green, blue));
            var minimum = Math.Min(red, Math.Min(green, blue));
            var sum = maximum + minimum;
            var difference = maximum - minimum;
            var lightness = (sum * HueRange + RgbRange) / (2 * RgbRange);

            if (difference == 0)
            {
                return new HlsColor(0, lightness, 0);
            }

            var saturation = lightness <= HueRange / 2
                ? (difference * HueRange + sum / 2) / sum
                : (difference * HueRange + (2 * RgbRange - sum) / 2) / (2 * RgbRange - sum);
            var redDelta = (((maximum - red) * (HueRange / 6)) + difference / 2) / difference;
            var greenDelta = (((maximum - green) * (HueRange / 6)) + difference / 2) / difference;
            var blueDelta = (((maximum - blue) * (HueRange / 6)) + difference / 2) / difference;
            int hue;
            if (maximum == red)
            {
                hue = blueDelta - greenDelta;
            }
            else if (maximum == green)
            {
                hue = HueRange / 3 + redDelta - blueDelta;
            }
            else
            {
                hue = 2 * HueRange / 3 + greenDelta - redDelta;
            }

            if (hue < 0) hue += HueRange;
            if (hue > HueRange) hue -= HueRange;

            return new HlsColor(hue, lightness, saturation);
        }

        internal Color Lighter()
        {
            var lightness = (Lightness * 500 + (HueRange + 1) * 500) / 1000;
            return ToColor(lightness);
        }

        internal Color Darker()
        {
            var lightness = Lightness * 667 / 1000;
            return ToColor(lightness);
        }

        private Color ToColor(int lightness)
        {
            if (Saturation == 0)
            {
                var component = lightness * RgbRange / HueRange;
                return Color.FromArgb(component, component, component);
            }

            int magic2;
            if (lightness <= HueRange / 2)
            {
                magic2 = (lightness * (HueRange + Saturation) + HueRange / 2) / HueRange;
            }
            else
            {
                magic2 = lightness + Saturation - (lightness * Saturation + HueRange / 2) / HueRange;
            }

            var magic1 = 2 * lightness - magic2;
            var red = HueToRgb(magic1, magic2, Hue + HueRange / 3);
            var green = HueToRgb(magic1, magic2, Hue);
            var blue = HueToRgb(magic1, magic2, Hue - HueRange / 3);

            return Color.FromArgb(red, green, blue);
        }

        private static int HueToRgb(int magic1, int magic2, int hue)
        {
            if (hue < 0) hue += HueRange;
            if (hue > HueRange) hue -= HueRange;

            int component;
            if (hue < HueRange / 6)
            {
                component = magic1 + ((magic2 - magic1) * hue + HueRange / 12) / (HueRange / 6);
            }
            else if (hue < HueRange / 2)
            {
                component = magic2;
            }
            else if (hue < 2 * HueRange / 3)
            {
                component = magic1
                    + ((magic2 - magic1) * (2 * HueRange / 3 - hue) + HueRange / 12) / (HueRange / 6);
            }
            else
            {
                component = magic1;
            }

            return (component * RgbRange + HueRange / 2) / HueRange;
        }
    }
}
