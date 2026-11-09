using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Shell;

namespace Basalt.Tests;

public sealed class BreakpointConditionPreviewTests
{
    [AvaloniaFact]
    public async Task AnOlderTranslationCannotOverwriteTheLatestPreview()
    {
        var dialog = new BreakpointConditionDialog(new Breakpoint("Program.vb", 1));
        var translated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.PreviewTranslatedForTests = async result =>
        {
            if (result != "i == 4")
                return;

            translated.TrySetResult();
            await release.Task;
        };

        dialog.ConditionText = "i = 4";
        var oldPreview = dialog.PreviewRefreshForTests;
        try
        {
            await translated.Task.WaitAsync(TimeSpan.FromSeconds(20));
            dialog.ConditionText = "i = 5";
            await dialog.PreviewRefreshForTests.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("i == 5", dialog.PreviewText);

            release.TrySetResult();
            await oldPreview.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("i == 5", dialog.PreviewText);
        }
        finally
        {
            release.TrySetResult();
            await oldPreview.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    [AvaloniaFact]
    public async Task ClosingTheDialogRejectsAResultThatFinishesLater()
    {
        var dialog = new BreakpointConditionDialog(new Breakpoint("Program.vb", 1));
        dialog.Show();
        var translated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.PreviewTranslatedForTests = async _ =>
        {
            translated.TrySetResult();
            await release.Task;
        };

        dialog.ConditionText = "i = 4";
        var pendingPreview = dialog.PreviewRefreshForTests;
        try
        {
            await translated.Task.WaitAsync(TimeSpan.FromSeconds(20));
            dialog.Close();
            var textOnClose = dialog.PreviewText;
            release.TrySetResult();
            await pendingPreview.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal("", textOnClose);
            Assert.Equal(textOnClose, dialog.PreviewText);
        }
        finally
        {
            release.TrySetResult();
            await pendingPreview.WaitAsync(TimeSpan.FromSeconds(20));
            if (dialog.IsVisible)
                dialog.Close();
        }
    }

    [AvaloniaFact]
    public async Task DuplicateTextNotificationsDoNotTranslateTheSameConditionTwice()
    {
        var dialog = new BreakpointConditionDialog(new Breakpoint("Program.vb", 1));
        var translationCount = 0;
        dialog.PreviewTranslatedForTests = _ =>
        {
            Interlocked.Increment(ref translationCount);
            return Task.CompletedTask;
        };

        dialog.ConditionText = " i = 4 ";
        Dispatcher.UIThread.RunJobs();
        await dialog.PreviewRefreshForTests.WaitAsync(TimeSpan.FromSeconds(20));
        dialog.ConditionText = "i = 4";
        Dispatcher.UIThread.RunJobs();
        await dialog.PreviewRefreshForTests.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, Volatile.Read(ref translationCount));
        Assert.Contains("i == 4", dialog.PreviewText);
    }

    [AvaloniaFact]
    public async Task TranslationFailuresAreObservedAndReportedLocally()
    {
        var dialog = new BreakpointConditionDialog(new Breakpoint("Program.vb", 1));
        dialog.PreviewTranslatedForTests = _ => throw new InvalidOperationException("probe");

        dialog.ConditionText = "i = 4";
        await dialog.PreviewRefreshForTests.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(Localizer.Get(StringKeys.BreakpointConditionPreviewFailed), dialog.PreviewText);
    }

    [AvaloniaFact]
    public async Task VisualBasicRazorConditionsShowTheTranslatedPreview()
    {
        var dialog = new BreakpointConditionDialog(new Breakpoint("Component.vbrazor", 1));

        dialog.ConditionText = "i = 4";
        await dialog.PreviewRefreshForTests.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("i == 4", dialog.PreviewText);
    }
}
