using Basalt.Core.Services;

namespace Basalt.Shell.ViewModels;

public sealed partial class DebugSession
{
    internal sealed class RunToHereLease(string filePath)
    {
        internal string FilePath { get; set; } = filePath;
        internal Breakpoint? OwnedBreakpoint { get; set; }
        internal IDebugSessionService? Service { get; set; }
        internal DebugStopContext? InitialStop { get; set; }
        internal bool Completed { get; set; }
    }

    private RunToHereLease? _runToHere;
    private int _runToHereGeneration;

    internal bool IsCurrentRunToHere(RunToHereLease? lease) =>
        lease is null || ReferenceEquals(_runToHere, lease);

    internal bool RunToHereCompletedOnCurrentService(RunToHereLease? lease) =>
        lease is { Completed: true, Service: not null } && ReferenceEquals(_service, lease.Service);

    internal async Task RunToHereAsync(string filePath, int line, Func<RunToHereLease, Task> startOrContinue)
    {
        var generation = ++_runToHereGeneration;
        if (_runToHere is { } previous) RetireRunToHere(previous, completed: false);
        if (generation != _runToHereGeneration) return;

        var service = _service is { IsRunning: true } running ? running : null;
        var lease = new RunToHereLease(filePath)
        {
            Service = service,
            InitialStop = service?.CurrentStopContext
        };
        _runToHere = lease;
        try
        {
            if (!_breakpoints.TryGetValue(filePath, out var list))
            {
                list = [];
                _breakpoints[filePath] = list;
            }
            if (!list.Any(breakpoint => breakpoint.Line == line))
            {
                lease.OwnedBreakpoint = new Breakpoint(filePath, line);
                list.Add(lease.OwnedBreakpoint);
                await PushAsync(filePath, CancellationToken.None).ConfigureAwait(true);
            }
            if (!IsCurrentRunToHere(lease)) return;
            await startOrContinue(lease).ConfigureAwait(true);
            if (IsCurrentRunToHere(lease) && !IsRunning) RetireRunToHere(lease, completed: false);
        }
        catch
        {
            RetireRunToHere(lease, completed: false);
            throw;
        }
    }

    private void RetireRunToHere(RunToHereLease lease, bool completed)
    {
        if (!ReferenceEquals(_runToHere, lease)) return;
        _runToHere = null;
        lease.Completed = completed;
        var service = lease.Service;
        if (lease.OwnedBreakpoint is not { } owned || !_breakpoints.TryGetValue(lease.FilePath, out var list)) return;
        var index = list.FindIndex(breakpoint => ReferenceEquals(breakpoint, owned));
        if (index < 0) return;
        list.RemoveAt(index);
        BreakpointsChanged?.Invoke(this, lease.FilePath);
        _ = PushRetiredBreakpointAsync(lease.FilePath, service);
    }

    private async Task PushRetiredBreakpointAsync(string filePath, IDebugSessionService? service)
    {
        if (service is null || !ReferenceEquals(_service, service)) return;
        try
        {
            await service.SetBreakpointsAsync(filePath, BreakpointsIn(filePath).ToArray()).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (ReferenceEquals(_service, service) && exception is not OperationCanceledException)
                Failed?.Invoke(this, exception.Message);
        }
    }

    private void RetireRunToHereForService(IDebugSessionService service, bool completed = false, DebugStopContext? stop = null)
    {
        if (_runToHere is not { } lease || !ReferenceEquals(lease.Service, service)) return;
        if (completed && stop is not null && ReferenceEquals(stop, lease.InitialStop)) return;
        RetireRunToHere(lease, completed);
    }
}
