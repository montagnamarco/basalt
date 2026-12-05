using Basalt.Core.Services;
using Basalt.Shell.Controls;

namespace Basalt.Shell;

public partial class MainWindow
{
    private int _debugValueSelectionGeneration;
    private bool _changingDebugThread;

    private async Task OnCallStackThreadSelectedAsync(int threadId)
    {
        if (_changingDebugThread) return;

        _changingDebugThread = true;
        var panel = _callStack;
        if (panel is not null) panel.CanSelectThread = false;
        try
        {
            if (await _debug.SelectStoppedThreadAsync(threadId) is { } frame)
                await OnDebuggerPausedAsync(frame, reportException: false);
            else if (_debug.CurrentFrame is { } current)
                await RefreshCallStackThreadsAsync(current);
        }
        finally
        {
            _changingDebugThread = false;
            if (panel is not null) panel.CanSelectThread = true;
        }
    }

    private async Task RefreshCallStackThreadsAsync(StackFrame stop)
    {
        if (_callStack is null || stop.StopContext is not { } context) return;

        var threads = await _debug.GetStoppedThreadsAsync(context);
        if (_debug.IsPaused && ReferenceEquals(_debug.CurrentFrame, stop))
            _callStack.ShowThreads(threads, context.ThreadId);
    }

    private async Task RefreshDebugValuesAfterAssignmentAsync()
    {
        var stop = _debug.CurrentFrame;
        if (stop is null || !_debug.IsPaused) return;

        var selectedFrame = _debug.SelectedFrame;
        var generation = BeginDebugValueSelection();
        _variables?.Clear();
        _watch?.ClearValues();
        await RefreshDebugValuesAsync(stop, selectedFrame, generation);
    }

    private async Task OnCallStackFrameSelectedAsync(int selectedFrame)
    {
        if (_debug.SelectedFrame == selectedFrame) return;

        var selectionGeneration = ++_debugValueSelectionGeneration;
        var stop = _debug.CurrentFrame;

        // The old frame's values are misleading as soon as another frame is
        // selected, even while the selected frame's source is still opening.
        _debug.SelectedFrame = selectedFrame;
        _variables?.Clear();
        _watch?.ClearValues();

        if (stop is null || !_debug.IsPaused) return;

        var frames = await _debug.GetCallStackAsync().ConfigureAwait(true);
        if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return;
        if (selectedFrame < 0 || selectedFrame >= frames.Count) return;

        await ShowFrameAsync(frames[selectedFrame],
            () => IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration));

        if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return;

        await RefreshDebugValuesAsync(stop, selectedFrame, selectionGeneration);
    }

    private int BeginDebugValueSelection() => ++_debugValueSelectionGeneration;

    private bool IsCurrentDebugStop(StackFrame stop, int selectionGeneration) =>
        _debugValueSelectionGeneration == selectionGeneration
        && _debug.IsPaused
        && ReferenceEquals(_debug.CurrentFrame, stop);

    private bool IsCurrentDebugValueSelection(StackFrame stop, int selectedFrame, int selectionGeneration) =>
        IsCurrentDebugStop(stop, selectionGeneration)
        && _debug.SelectedFrame == selectedFrame;

    private async Task RefreshDebugValuesAsync(StackFrame stop, int selectedFrame, int selectionGeneration)
    {
        if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return;

        if (_variables is not null)
        {
            var locals = await _debug.GetLocalsAsync().ConfigureAwait(true);
            if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return;

            _variables.Show([.. locals.Select(value => ToNode(value, stop, selectedFrame, selectionGeneration))]);
        }

        await RefreshWatchAsync(stop, selectedFrame, selectionGeneration);
    }

    /// <summary>
    /// Wraps a variable so its children are fetched only when opened.
    ///
    /// Walking an object graph eagerly would mean fetching the reachable heap
    /// to show one frame.
    /// </summary>
    private VariableNode ToNode(VariableValue value, StackFrame stop, int selectedFrame, int selectionGeneration) =>
        new(value, value.Reference, async node =>
        {
            if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return [];

            var children = await _debug.ExpandAsync(node.Reference).ConfigureAwait(true);
            if (!IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return [];

            return (IReadOnlyList<VariableNode>)[..
                children.Select(child => ToNode(child, stop, selectedFrame, selectionGeneration))];
        });

    private Task RefreshWatchAsync()
    {
        if (_watch is null) return Task.CompletedTask;

        var stop = _debug.CurrentFrame;
        var selectedFrame = _debug.SelectedFrame;
        var selectionGeneration = _debugValueSelectionGeneration;

        if (stop is null || !IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration))
        {
            _watch.ClearValues();
            return Task.CompletedTask;
        }

        return RefreshWatchAsync(stop, selectedFrame, selectionGeneration);
    }

    private async Task RefreshWatchAsync(StackFrame stop, int selectedFrame, int selectionGeneration)
    {
        if (_watch is null || !IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration)) return;

        await _watch.RefreshForFrameAsync(
            expression => _debug.EvaluateAsync(expression),
            () => IsCurrentDebugValueSelection(stop, selectedFrame, selectionGeneration));
    }

    /// <summary>Clears everything that only means something while stopped.</summary>
    private void OnDebuggerResumed()
    {
        ++_debugValueSelectionGeneration;
        _callStack?.Clear();
        _variables?.Clear();
        _watch?.ClearValues();

        foreach (var margin in _margins.Values) margin.ShowCurrentLine(0);
    }
}
