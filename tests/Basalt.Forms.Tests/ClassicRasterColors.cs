using System.Drawing;

namespace Basalt.Forms.Tests;

internal static class ClassicRasterColors
{
    internal static int Face => Expected(SystemColors.Control, 240);
    internal static int Dark => Expected(SystemColors.ControlDark, 160);
    internal static int DarkDark => Expected(SystemColors.ControlDarkDark, 105);
    internal static int Light => Expected(SystemColors.ControlLight, 227);

    private static int Expected(Color windowsColor, int portableLevel) =>
        (OperatingSystem.IsWindows() ? windowsColor : Color.FromArgb(portableLevel, portableLevel, portableLevel)).ToArgb();
}
