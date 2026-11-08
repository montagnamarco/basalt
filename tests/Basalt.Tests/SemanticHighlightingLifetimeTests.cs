using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AvaloniaEdit;
using Basalt.Shell.Controls;

namespace Basalt.Tests;

public sealed class SemanticHighlightingLifetimeTests
{
    [AvaloniaFact]
    public async Task APreviousBufferCannotReplaceTheNewBuffersNames()
    {
        var editor = new TextEditor { Text = "FirstName" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<IReadOnlyList<(int Start, int Length, string Kind)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var highlighting = new VisualBasicSemanticHighlighting(editor, (source, _) =>
        {
            if (source == "FirstName")
            {
                started.TrySetResult();
                return answer.Task;
            }

            return Task.FromResult<IReadOnlyList<(int Start, int Length, string Kind)>>([(0, source.Length, "method name")]);
        }, () => false);
        var window = new Window { Content = editor, Width = 300, Height = 200 };
        window.Show();
        try
        {
            var oldRefresh = highlighting.PendingRefresh;
            await started.Task;
            editor.Text = "SecondName";
            await highlighting.PendingRefresh;
            answer.SetResult([(0, 9, "class name")]);
            await oldRefresh;

            Assert.Equal("method name", Assert.Single(highlighting.Names).Kind);
            Assert.Equal(10, highlighting.Names[0].Length);
        }
        finally
        {
            answer.TrySetResult([]);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClosingTheEditorDiscardsPendingNamesAndClassificationRunsOffTheUiThread()
    {
        var editor = new TextEditor { Text = "Counter" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<IReadOnlyList<(int Start, int Length, string Kind)>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var ranOnUiThread = true;
        using var highlighting = new VisualBasicSemanticHighlighting(editor, (_, _) =>
        {
            ranOnUiThread = Dispatcher.UIThread.CheckAccess();
            started.TrySetResult();
            return answer.Task;
        }, () => true);
        var window = new Window { Content = editor, Width = 300, Height = 200 };
        window.Show();
        var refresh = highlighting.PendingRefresh;
        try
        {
            await started.Task;
            window.Close();
            answer.SetResult([(0, 7, "class name")]);
            await refresh;

            Assert.False(ranOnUiThread);
            Assert.Empty(highlighting.Names);
        }
        finally
        {
            answer.TrySetResult([]);
            window.Close();
        }
    }
}
