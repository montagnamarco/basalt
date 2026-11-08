using Basalt.Core.Localization;
using Basalt.Core.Services;
using Basalt.Workspace.Immediate;

namespace Basalt.Shell.ViewModels;

public sealed partial class DebugSession
{
    /// <summary>Binds a submitted Immediate line to the frame and stop currently displayed.</summary>
    public ImmediateDebugContext CaptureEvaluationContext()
    {
        var service = _service;
        var frame = CurrentFrame;
        var selectedFrame = SelectedFrame;
        var stopContext = _displayedStopContext;

        return new ImmediateDebugContext(IsRunning, service?.IsPaused == true && frame is not null,
            (text, isExpression, cancellationToken) => EvaluateCapturedReplAsync(
                service, frame, selectedFrame, stopContext, text, isExpression, cancellationToken));
    }

    private async Task<ReplEvaluation> EvaluateCapturedReplAsync(
        IDebugSessionService? service, StackFrame? frame, int selectedFrame, DebugStopContext? stopContext,
        string text, bool isExpression, CancellationToken cancellationToken)
    {
        bool IsCurrent() => service is not null
            && ReferenceEquals(_service, service)
            && ReferenceEquals(CurrentFrame, frame)
            && frame is not null
            && SelectedFrame == selectedFrame
            && service.IsPaused;

        if (!IsCurrent()) return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateStale));

        var result = stopContext is not null
            ? await service!.EvaluateReplAtStopAsync(
                text, isExpression, selectedFrame, stopContext, cancellationToken).ConfigureAwait(false)
            : await service!.EvaluateReplAsync(
                text, isExpression, selectedFrame, cancellationToken).ConfigureAwait(false);

        if (result.Succeeded && !isExpression)
        {
            OnUiThread(() =>
            {
                if (IsCurrent()) ValuesChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        return result;
    }
}
