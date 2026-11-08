using System.ComponentModel;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.Internal.Hosting;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace Basalt.Forms.Tests.Core;

[Collection(SharedStateCollection.Name)]
public class ApplicationExceptionCompatibilityTests
{
    [Fact]
    public void Thread_mode_does_not_change_another_threads_mode()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException, false);
        try
        {
            bool? workerHandlesExceptions = null;
            var worker = new Thread(() =>
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, true);
                workerHandlesExceptions = Application.HandlesThreadExceptions;
            });
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));

            Assert.False(workerHandlesExceptions);
            Assert.True(Application.HandlesThreadExceptions);
        }
        finally
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.Automatic, false);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void Invalid_mode_is_rejected(int mode)
    {
        Assert.Throws<InvalidEnumArgumentException>(() =>
            Application.SetUnhandledExceptionMode((UnhandledExceptionMode)mode));
    }

    [AvaloniaFact]
    public void An_unhandled_UI_exception_shows_the_default_interactive_dialog()
    {
        if (!SystemInformation.UserInteractive) return;

        ThreadExceptionDialog? shown = null;
        Dispatcher.UIThread.Post(() =>
        {
            shown = Application.OpenForms.Cast<Form>().OfType<ThreadExceptionDialog>().SingleOrDefault();
            if (shown is not null) shown.DialogResult = DialogResult.OK;
        });

        Application.OnThreadException(new InvalidOperationException("Test error"));

        Assert.NotNull(shown);
        Assert.True(shown.IsDisposed);
    }

    [AvaloniaFact]
    public void ThreadException_handler_receives_the_exception_without_recursive_reporting()
    {
        var calls = 0;
        var exception = new InvalidOperationException("Original error");
        Exception? reported = null;
        ThreadExceptionEventHandler handler = (_, arguments) =>
        {
            reported = arguments.Exception;
            calls++;
            if (calls == 1) Application.OnThreadException(new Exception("Nested error"));
        };
        Application.ThreadException += handler;
        try
        {
            Application.OnThreadException(exception);
            Assert.Equal(1, calls);
            Assert.Same(exception, reported);
        }
        finally
        {
            Application.ThreadException -= handler;
        }
    }
}
