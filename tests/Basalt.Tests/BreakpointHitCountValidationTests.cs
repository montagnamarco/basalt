using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Basalt.Core.Services;
using Basalt.Shell;

namespace Basalt.Tests;

public sealed class BreakpointHitCountValidationTests
{
    [AvaloniaTheory]
    [InlineData("lots")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("1.5")]
    public void InvalidHitCountsKeepTheDialogOpenUntilCorrected(string text)
    {
        var breakpoint = new Breakpoint("Program.vb", 12, HitCount: 3);
        var dialog = new BreakpointConditionDialog(breakpoint);
        dialog.Show();
        try
        {
            dialog.HitCountText = text;
            dialog.Accept(breakpoint);
            Dispatcher.UIThread.RunJobs();

            Assert.Null(dialog.Result);
            Assert.True(dialog.IsVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBox>(),
                box => DataValidationErrors.GetHasErrors(box));

            dialog.HitCountText = "5";
            dialog.Accept(breakpoint);

            Assert.Equal(5, dialog.Result!.HitCount);
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            dialog.Close();
        }
    }
}
