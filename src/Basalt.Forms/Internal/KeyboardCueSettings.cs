using System.Runtime.InteropServices;

namespace System.Windows.Forms.Internal;

internal static class KeyboardCueSettings
{
    internal static bool AlwaysShow
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;

            var succeeded = SystemParametersInfo(0x100a, 0, out var enabled, 0);
            return succeeded && enabled != 0;
        }
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
}
