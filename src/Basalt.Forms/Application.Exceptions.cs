using System.ComponentModel;
using System.Threading;

namespace System.Windows.Forms;

public sealed partial class Application
{
    private static int s_applicationExceptionMode;

    [ThreadStatic]
    private static UnhandledExceptionMode t_exceptionMode;

    [ThreadStatic]
    private static ThreadExceptionEventHandler? t_threadException;

    [ThreadStatic]
    private static bool t_reportingException;

    /// <summary>Exceptions reported by the message loop on the subscribing thread.</summary>
    public static event ThreadExceptionEventHandler? ThreadException
    {
        add => t_threadException += value;
        remove => t_threadException -= value;
    }

    internal static bool HandlesThreadExceptions
    {
        get
        {
            var mode = t_exceptionMode;
            if (mode == UnhandledExceptionMode.Automatic)
            {
                mode = (UnhandledExceptionMode)Volatile.Read(ref s_applicationExceptionMode);
            }

            return mode != UnhandledExceptionMode.ThrowException;
        }
    }

    public static void SetUnhandledExceptionMode(UnhandledExceptionMode mode) => SetUnhandledExceptionMode(mode, true);

    public static void SetUnhandledExceptionMode(UnhandledExceptionMode mode, bool threadScope)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new InvalidEnumArgumentException(nameof(mode), (int)mode, typeof(UnhandledExceptionMode));
        }

        if (threadScope)
        {
            t_exceptionMode = mode;
            return;
        }

        Volatile.Write(ref s_applicationExceptionMode, (int)mode);
    }

    /// <summary>Reports an exception once to the current thread's handler or interactive dialog.</summary>
    public static void OnThreadException(Exception t)
    {
        if (t_reportingException) return;

        t_reportingException = true;
        try
        {
            if (t_threadException is { } handler)
            {
                handler(Thread.CurrentThread, new ThreadExceptionEventArgs(t));
                return;
            }

            if (SystemInformation.UserInteractive)
            {
                using var dialog = new ThreadExceptionDialog(t);
                dialog.ShowDialog();
            }
        }
        finally
        {
            t_reportingException = false;
        }
    }
}
