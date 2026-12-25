using System.Runtime.InteropServices;

namespace Basalt.Workspace.Terminal;

/// <summary>
/// Native entry points for pseudo-terminals on Unix-like systems.
///
/// On macOS and Linux both symbols live in libc, so no extra native package is
/// required. Windows uses a different mechanism entirely (ConPTY) and is
/// handled by <see cref="ConPtyInterop"/>.
/// </summary>
internal static partial class UnixPty
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize
    {
        public ushort Rows;
        public ushort Cols;
        public ushort XPixel;
        public ushort YPixel;
    }

    /// <summary>Allocates a pseudo-terminal pair and returns 0 on success.</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int openpty(
        out int master, out int worker, IntPtr name, IntPtr termios, ref WinSize winsize);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial nint read(int fd, byte[] buffer, nint count);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial nint write(int fd, byte[] buffer, nint count);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int kill(int pid, int signal);

    /// <summary>
    /// Puts the process into its own process group, so the whole group can be
    /// signalled at once. Without it a terminal cannot reliably terminate the
    /// shell it started: the launcher process sits between the two and the
    /// signal never reaches the shell.
    /// </summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int setpgid(int pid, int pgid);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int getpgid(int pid);

    /// <summary>The terminal's foreground process group, or -1 when it is no session's controlling terminal.</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int tcgetpgrp(int fd);

    /// <summary>
    /// Plain declaration of ioctl for the platforms whose variadic calls pass the first extra argument the way a
    /// fixed argument is passed: x86-64 and Linux on arm64.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlWithRegisters(int fd, nuint request, ref WinSize size);

    /// <summary>
    /// ioctl for macOS on arm64, where every variadic argument is passed on the stack. A fixed declaration puts
    /// the size in a register, so the call reported success while the kernel read garbage (measured with
    /// <c>stty size</c>). The six filler arguments fill the remaining argument registers, which pushes the pointer
    /// to the first stack slot: exactly where the callee looks for its first variadic argument.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlWithStack(
        int fd, nuint request, nint filler2, nint filler3, nint filler4, nint filler5, nint filler6, nint filler7,
        ref WinSize size);

    /// <summary>TIOCSWINSZ: the request that sets a terminal's window size.</summary>
    private static nuint TiocSwinsz => OperatingSystem.IsMacOS() ? 0x80087467 : 0x5414;

    /// <summary>Tells the terminal behind <paramref name="master"/> its new size, which signals its foreground group.</summary>
    internal static bool SetWindowSize(int master, int columns, int rows)
    {
        var size = new WinSize { Cols = (ushort)columns, Rows = (ushort)rows };

        var result = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? IoctlWithStack(master, TiocSwinsz, 0, 0, 0, 0, 0, 0, ref size)
            : IoctlWithRegisters(master, TiocSwinsz, ref size);

        return result == 0;
    }

    internal const int SIGHUP = 1;
    internal const int SIGINT = 2;
    internal const int SIGKILL = 9;
}
