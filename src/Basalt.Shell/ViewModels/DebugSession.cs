using Avalonia.Threading;
using Basalt.Core.Services;
using Basalt.Workspace.Debugging;
using Basalt.Workspace.Immediate;
using Basalt.Core.Localization;

namespace Basalt.Shell.ViewModels;

/// <summary>
/// Holds a debugging session together.
///
/// The breakpoints belong here rather than to the editor, because they outlive
/// any one open file: setting one, closing the file and starting a debug run
/// must still stop there. The panels read from this; the editor margin reports
/// into it.
/// </summary>
public sealed partial class DebugSession : IDisposable, IImmediateDebugger
{
    private readonly Dictionary<string, List<Breakpoint>> _breakpoints =
        new(StringComparer.Ordinal);

    private IDebugSessionService? _service;
    private DebugStopContext? _displayedStopContext;

    /// <summary>Which exceptions stop the program; null until the window says, so a session nobody configured sends nothing.</summary>
    private ExceptionBreaks? _exceptionBreaks;

    /// <summary>Whether a program is being debugged.</summary>
    public bool IsRunning => _service is { IsRunning: true };

    /// <summary>Whether the program is stopped.</summary>
    public bool IsPaused => _service?.IsPaused == true;

    /// <summary>Where execution is stopped, or null when it is running.</summary>
    public StackFrame? CurrentFrame { get; private set; }

    /// <summary>The exception the program is stopped on, "Type: message", or null when the stop is not one.</summary>
    public string? StoppedException => IsPaused ? _service?.StoppedException : null;

    /// <summary>
    /// Whether the stop is on an exception that was thrown (and may yet be caught), as opposed to one nothing
    /// handled. Only meaningful while <see cref="StoppedException"/> is not null.
    /// </summary>
    public bool StoppedOnThrow => IsPaused && _service?.StoppedOnThrow == true;

    /// <summary>
    /// Whether stopping the session lets the program go on running: true for a process the user attached to,
    /// which the debugger detaches from, false for a program the IDE launched, which ends with the session.
    /// </summary>
    public bool DetachesOnStop => _service is { DetachesOnStop: true };

    /// <summary>The frame the user is looking at, which may not be the innermost.</summary>
    public int SelectedFrame { get; set; }

    public event EventHandler<StackFrame>? Paused;
    public event EventHandler? Resumed;
    /// <summary>A confirmed assignment changed values in the currently displayed stop.</summary>
    public event EventHandler? ValuesChanged;
    public event EventHandler<int>? Exited;
    public event EventHandler<string>? OutputReceived;

    /// <summary>
    /// What the program wrote through Debug and Trace, raised on the
    /// interface thread like the other events. The Immediate window listens
    /// here; <see cref="OutputReceived"/> still carries it as well.
    /// </summary>
    public event EventHandler<string>? DebugOutputReceived;

    /// <summary>The program is running, whether or not it will ever stop.</summary>
    public event EventHandler? Started;

    /// <summary>Raised when the breakpoints of a file change.</summary>
    public event EventHandler<string>? BreakpointsChanged;

    /// <summary>Raised when something failed, with a message worth showing.</summary>
    public event EventHandler<string>? Failed;

    /// <summary>Every breakpoint, across all files.</summary>
    public IReadOnlyList<Breakpoint> AllBreakpoints =>
        _breakpoints.Values.SelectMany(list => list).ToList();

    public IReadOnlyList<Breakpoint> BreakpointsIn(string filePath) =>
        _breakpoints.TryGetValue(filePath, out var list) ? list : [];

    /// <summary>
    /// Moves a file's breakpoints to a new path after Solution Explorer
    /// renames or moves it.
    ///
    /// Without this a breakpoint set before the rename keeps answering to a
    /// path that no longer exists, so it quietly stops working rather than
    /// following the file the way it does everywhere else in the IDE.
    /// </summary>
    public void RetargetBreakpoints(string oldPath, string newPath)
    {
        if (!_breakpoints.Remove(oldPath, out var list)) return;

        for (var i = 0; i < list.Count; i++)
        {
            var previous = list[i];
            list[i] = previous with { FilePath = newPath };
            if (_runToHere is { } lease && ReferenceEquals(lease.OwnedBreakpoint, previous))
            {
                lease.FilePath = newPath;
                lease.OwnedBreakpoint = list[i];
            }
        }

        _breakpoints[newPath] = list;

        BreakpointsChanged?.Invoke(this, oldPath);
        BreakpointsChanged?.Invoke(this, newPath);
    }

    /// <summary>Sets or clears a breakpoint, reporting which it did.</summary>
    public async Task ToggleBreakpointAsync(
        string filePath, int line, CancellationToken ct = default)
    {
        if (!_breakpoints.TryGetValue(filePath, out var list))
        {
            list = [];
            _breakpoints[filePath] = list;
        }

        var existing = list.FindIndex(b => b.Line == line);

        if (existing >= 0) list.RemoveAt(existing);
        else list.Add(new Breakpoint(filePath, line));

        await PushAsync(filePath, ct).ConfigureAwait(true);
    }

    /// <summary>Switches a breakpoint on or off without removing it.</summary>
    public async Task SetBreakpointEnabledAsync(
        string filePath, int line, bool enabled, CancellationToken ct = default)
    {
        if (!_breakpoints.TryGetValue(filePath, out var list)) return;

        var index = list.FindIndex(b => b.Line == line);
        if (index < 0) return;

        list[index] = list[index] with { Enabled = enabled };

        await PushAsync(filePath, ct).ConfigureAwait(true);
    }

    /// <summary>Attaches a condition to a breakpoint, or removes one with null.</summary>
    public async Task SetBreakpointConditionAsync(
        string filePath, int line, string? condition, CancellationToken ct = default)
    {
        if (!_breakpoints.TryGetValue(filePath, out var list)) return;

        var index = list.FindIndex(b => b.Line == line);
        if (index < 0) return;

        list[index] = list[index] with { Condition = condition };

        await PushAsync(filePath, ct).ConfigureAwait(true);
    }

    /// <summary>Sets how many passes a breakpoint waits for, or none.</summary>
    public async Task SetBreakpointHitCountAsync(
        string filePath, int line, int? hitCount, CancellationToken ct = default)
    {
        if (!_breakpoints.TryGetValue(filePath, out var list)) return;

        var index = list.FindIndex(b => b.Line == line);
        if (index < 0) return;

        list[index] = list[index] with { HitCount = hitCount };

        await PushAsync(filePath, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// Chooses which exceptions stop the program, now if a session is running and for every session after.
    /// Called on the interface thread; the service sends it on the adapter's connection under its own guard.
    /// </summary>
    public async Task SetExceptionBreaksAsync(ExceptionBreaks breaks, CancellationToken ct = default)
    {
        _exceptionBreaks = breaks;

        // Read once: the session can end on another thread between the check and the call.
        var service = _service;

        if (service is null) return;

        try
        {
            await service.SetExceptionBreaksAsync(breaks, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            // The session ended meanwhile, or the adapter refused: the choice is kept for the next session.
            if (ex is not OperationCanceledException) Failed?.Invoke(this, ex.Message);
        }
    }

    private async Task PushAsync(string filePath, CancellationToken ct)
    {
        BreakpointsChanged?.Invoke(this, filePath);

        if (_service is null) return;

        try
        {
            await _service
                .SetBreakpointsAsync(filePath, BreakpointsIn(filePath), ct)
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Failed?.Invoke(this, ex.Message);
        }
    }

    /// <summary>
    /// Starts debugging.
    ///
    /// A .NET assembly is debugged with netcoredbg.
    ///
    /// Fails with a message rather than an exception when the debugger is not
    /// installed, since that is a setup problem the user can act on.
    /// </summary>
    public Task StartAsync(
        string assemblyPath, string? workingDirectory = null, CancellationToken ct = default) =>
        StartAsync(assemblyPath, LaunchOptions.In(workingDirectory), ct);

    /// <summary>Starts debugging with the arguments and environment of the project's launch profile.</summary>
    public Task StartAsync(
        string assemblyPath, LaunchOptions options, CancellationToken ct = default) =>
        StartAsync(assemblyPath, options, lease: null, ct);

    internal async Task StartAsync(
        string assemblyPath, LaunchOptions options, RunToHereLease? lease, CancellationToken ct = default)
    {
        if (!IsCurrentRunToHere(lease)) return;
        var generation = _runToHereGeneration + (lease is null ? 1 : 0);
        await StopForStartAsync(lease, ct).ConfigureAwait(true);
        if (generation != _runToHereGeneration || !IsCurrentRunToHere(lease) || _service is not null) return;

        var adapter = DebugAdapterLocator.Find();

        if (adapter is null)
        {
            // Naming only what is missing leaves the user with a name and
            // nowhere to go. The three places that are looked in are the
            // three places a copy can be put, so they are the answer.
            Failed?.Invoke(this,
                Localizer.Get(StringKeys.DebugAdapterNotFound,
                Path.Combine("~", ".basalt", "debugger", DebugAdapterLocator.RuntimeIdentifier)));
            return;
        }

        var service = new NetCoreDebugService(adapter);
        await StartWithAsync(service, (debugger, token) => debugger.LaunchAsync(assemblyPath, options, token), ct, lease)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Debugs a program already running, started by the IDE in its terminal so it can be typed to, and
    /// holding at its start until the debugger is attached (see DebuggerWaitHook).
    /// </summary>
    /// <param name="programPath">The program's assembly, for reporting its paths as the IDE spells them; null when it is not known.</param>
    /// <param name="detachOnStop">
    /// True for a process the user chose to attach to: stopping the session then lets it go on running. False for a
    /// program the IDE started and ends itself.
    /// </param>
    public Task AttachAsync(int processId, string? programPath, bool detachOnStop = false, CancellationToken ct = default) =>
        AttachAsync(processId, programPath, detachOnStop, lease: null, ct);

    internal async Task AttachAsync(int processId, string? programPath, bool detachOnStop, RunToHereLease? lease, CancellationToken ct = default)
    {
        if (!IsCurrentRunToHere(lease)) return;
        var generation = _runToHereGeneration + (lease is null ? 1 : 0);
        await StopForStartAsync(lease, ct).ConfigureAwait(true);
        if (generation != _runToHereGeneration || !IsCurrentRunToHere(lease) || _service is not null) return;

        var adapter = DebugAdapterLocator.Find();

        if (adapter is null)
        {
            Failed?.Invoke(this,
                Localizer.Get(StringKeys.DebugAdapterNotFound,
                Path.Combine("~", ".basalt", "debugger", DebugAdapterLocator.RuntimeIdentifier)));
            return;
        }

        var service = new NetCoreDebugService(adapter);

        await StartWithAsync(service, (s, token) => ((NetCoreDebugService)s).AttachAsync(processId, programPath, detachOnStop, token), ct, lease)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Connects a service to the session's events and launches the program with it.
    ///
    /// Apart from <see cref="StartAsync"/> so that a stand-in for the debug
    /// adapter can be run through the same wiring the real one gets.
    /// </summary>
    internal Task StartWithAsync(
        IDebugSessionService service, string assemblyPath, string? workingDirectory, CancellationToken ct = default) =>
        StartWithOptionsAsync(service, assemblyPath, LaunchOptions.In(workingDirectory), ct);

    /// <summary>As <see cref="StartWithAsync(IDebugSessionService, string, string?, CancellationToken)"/> with the launch profile's arguments and environment.</summary>
    internal Task StartWithOptionsAsync(
        IDebugSessionService service, string assemblyPath, LaunchOptions options, CancellationToken ct = default) =>
        StartWithAsync(service, (s, token) => s.LaunchAsync(assemblyPath, options, token), ct);

    /// <summary>Connects a service to the session's events, sends the breakpoints and starts it the given way.</summary>
    private async Task StartWithAsync(
        IDebugSessionService service, Func<IDebugSessionService, CancellationToken, Task> start, CancellationToken ct,
        RunToHereLease? lease = null)
    {
        var previousService = _service;
        if (lease is null)
        {
            var generation = ++_runToHereGeneration;
            if (_runToHere is { } pending) RetireRunToHere(pending, completed: false);
            if (generation != _runToHereGeneration || !ReferenceEquals(_service, previousService))
            {
                service.Dispose();
                return;
            }
        }
        if (!IsCurrentRunToHere(lease))
        {
            service.Dispose();
            return;
        }
        _service = service;
        if (lease is not null) lease.Service = service;

        // Every one of these arrives on the reader thread that pumps the
        // debug adapter, and every subscriber is a control. Touching Avalonia
        // from there does nothing visible on macOS rather than failing
        // loudly, which is how a breakpoint could be hit — the debugger
        // reported it correctly — while the window sat on "starting".
        //
        // Marshalled once here rather than in each subscriber: this is the
        // edge where the background thread ends, and a handler added later
        // would otherwise have to remember on its own.
        // Stops and resumes of a session that has been stopped or replaced are dropped: they arrive late, from the
        // reader thread, and would set the frame of a session that is over (or of the one that took its place).
        //
        // Started, Faulted and Exited are dropped only when another session has taken its place: while the field is
        // empty (the session was just stopped) the end of a service that raises Exited as it is disposed is still how the
        // window learns the session is over, but a late Exited must not end
        // the layout of the session that replaced it.
        _service.Paused += (_, frame) =>
        {
            var stopContext = frame.StopContext ?? service.CurrentStopContext;
            OnUiThread(() =>
            {
                if (!ReferenceEquals(_service, service) || !service.IsPaused) return;
                if (stopContext is not null && !ReferenceEquals(service.CurrentStopContext, stopContext)) return;

                RetireRunToHereForService(service, completed: true, stopContext);
                if (!ReferenceEquals(_service, service) || !service.IsPaused) return;
                if (stopContext is not null && !ReferenceEquals(service.CurrentStopContext, stopContext)) return;
                _displayedStopContext = stopContext;
                OnPaused(this, frame);
            });
        };
        _service.Resumed += (_, _) => OnUiThread(() =>
        {
            if (ReferenceEquals(_service, service) && !service.IsPaused)
                OnResumed(this, EventArgs.Empty);
        });
        _service.Exited += (_, code) => OnUiThread(() =>
        {
            RetireRunToHereForService(service);
            if (IsCurrentOrNone(service)) OnExited(this, code);
        });
        _service.OutputReceived += (_, text) => OnUiThread(() => OutputReceived?.Invoke(this, text));
        _service.Started += (_, _) => OnUiThread(() => { if (IsCurrentOrNone(service)) Started?.Invoke(this, EventArgs.Empty); });

        if (_service is NetCoreDebugService netCore)
            netCore.DebugOutputReceived += (_, text) => OnUiThread(() => DebugOutputReceived?.Invoke(this, text));
        _service.Faulted += (_, ex) => OnUiThread(() =>
        {
            if (!IsCurrentOrNone(service)) return;
            if (!service.IsRunning)
            {
                RetireRunToHereForService(service);
                if (!IsCurrentOrNone(service)) return;
                CurrentFrame = null;
                _displayedStopContext = null;
            }

            Failed?.Invoke(this, ex.Message);
        });

        foreach (var (file, list) in _breakpoints.ToArray())
        {
            if (!ReferenceEquals(_service, service) || !IsCurrentRunToHere(lease)) return;
            await service.SetBreakpointsAsync(file, list.ToArray(), ct).ConfigureAwait(true);
        }
        if (!ReferenceEquals(_service, service) || !IsCurrentRunToHere(lease)) return;
        if (_exceptionBreaks is { } exceptionBreaks)
        {
            await service.SetExceptionBreaksAsync(exceptionBreaks, ct).ConfigureAwait(true);
            if (!ReferenceEquals(_service, service) || !IsCurrentRunToHere(lease)) return;
        }

        try
        {
            await start(service, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            if (!ReferenceEquals(_service, service)) return;
            Failed?.Invoke(this, ex.Message);
            if (ReferenceEquals(_service, service)) await StopAsync(ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Runs something on the interface thread, where there is one.
    ///
    /// Posted rather than invoked and waited for: the reader thread has to
    /// get back to the adapter, and blocking it while the interface works
    /// would stall the very messages the interface is about to ask for.
    ///
    /// Where no interface is running the work is done on the spot. Posting
    /// it would queue it against a dispatcher that nothing is pumping, and
    /// the event would simply never arrive — which is the same silence this
    /// method exists to cure, only moved.
    /// </summary>
    private void OnUiThread(Action work)
    {
        if (MarshalToInterface && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(work);
        else
            work();
    }

    /// <summary>
    /// Whether events should be handed to the interface thread.
    /// </summary>
    /// <remarks>
    /// Set by the window that owns the session, rather than guessed from the
    /// thread that built it. Guessing was wrong twice over: a dispatcher
    /// exists in the tests too but nothing pumps it, so posted work is never
    /// run, and whether the constructing thread happens to be the interface
    /// one depends on what ran before.
    ///
    /// Off by default, which is the case that always works — the events are
    /// raised where they arrive. The window turns it on because only there
    /// is a dispatcher actually running.
    /// </remarks>
    public bool MarshalToInterface { get; set; }

    private void OnPaused(object? sender, StackFrame frame)
    {
        CurrentFrame = frame;
        SelectedFrame = 0;
        Paused?.Invoke(this, frame);
    }

    private void OnResumed(object? sender, EventArgs e)
    {
        _displayedStopContext = null;
        CurrentFrame = null;
        Resumed?.Invoke(this, EventArgs.Empty);
    }

    private void OnExited(object? sender, int code)
    {
        _displayedStopContext = null;
        CurrentFrame = null;
        Exited?.Invoke(this, code);
    }

    public Task ContinueAsync(CancellationToken ct = default)
    {
        // Said before the program runs on: what the user talks to next is the program, not the panels.
        if (_service is not null) Continuing?.Invoke(this, EventArgs.Empty);

        return _service?.ContinueAsync(ct) ?? Task.CompletedTask;
    }

    /// <summary>The user asked the program to run on (Continue), as opposed to a step that stops again at once.</summary>
    public event EventHandler? Continuing;

    /// <summary>
    /// Breaks into a running program.
    ///
    /// <see cref="CanPause"/> says whether it can be done, so the button is
    /// greyed rather than doing nothing.
    /// </summary>
    public Task PauseAsync(CancellationToken ct = default) =>
        CanPause ? _service!.PauseAsync(ct) : Task.CompletedTask;

    /// <summary>Whether a running program can be broken into.</summary>
    public bool CanPause =>
        _service is NetCoreDebugService && IsRunning && !IsPaused;

    public Task StepOverAsync(CancellationToken ct = default) =>
        _service?.StepOverAsync(ct) ?? Task.CompletedTask;

    public Task StepIntoAsync(CancellationToken ct = default) =>
        _service?.StepIntoAsync(ct) ?? Task.CompletedTask;

    public Task StepOutAsync(CancellationToken ct = default) =>
        _service?.StepOutAsync(ct) ?? Task.CompletedTask;

    public Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default) =>
        _service?.GetCallStackAsync(ct) ?? Task.FromResult<IReadOnlyList<StackFrame>>([]);

    internal Task<string?> ReadEmbeddedSourceAsync(StackFrame frame) =>
        _service is NetCoreDebugService service && _displayedStopContext is { } context
            ? service.ReadEmbeddedSourceAsync(frame, context)
            : Task.FromResult<string?>(null);

    internal Task<SourceLinkDocument?> ReadSourceLinkAsync(StackFrame frame) =>
        _service is NetCoreDebugService service && _displayedStopContext is { } context
            ? service.ReadSourceLinkAsync(frame, context)
            : Task.FromResult<SourceLinkDocument?>(null);

    internal async Task<StackFrame?> SelectStoppedThreadAsync(int threadId)
    {
        if (_service is not NetCoreDebugService service || _displayedStopContext is not { } context)
            return null;

        var frame = await service.SelectStoppedThreadAsync(context, threadId).ConfigureAwait(true);
        if (frame is null || !ReferenceEquals(_service, service) || !service.IsPaused
            || !ReferenceEquals(service.CurrentStopContext, frame.StopContext))
            return null;

        _displayedStopContext = frame.StopContext;
        CurrentFrame = frame;
        SelectedFrame = 0;
        return frame;
    }

    internal Task<IReadOnlyList<NetCoreDebugService.StoppedThread>> GetStoppedThreadsAsync(DebugStopContext context) =>
        _service is NetCoreDebugService service
            ? service.GetStoppedThreadsAsync(context)
            : Task.FromResult<IReadOnlyList<NetCoreDebugService.StoppedThread>>([]);

    public Task<IReadOnlyList<VariableValue>> GetLocalsAsync(CancellationToken ct = default) =>
        _service?.GetLocalsAsync(SelectedFrame, ct)
        ?? Task.FromResult<IReadOnlyList<VariableValue>>([]);

    public Task<IReadOnlyList<VariableValue>> ExpandAsync(
        int reference, CancellationToken ct = default) =>
        _service?.ExpandAsync(reference, ct)
        ?? Task.FromResult<IReadOnlyList<VariableValue>>([]);

    /// <summary>
    /// Evaluates an expression in the frame being looked at.
    ///
    /// Returns null when nothing is stopped, so callers such as the hover
    /// tooltip can simply show nothing.
    /// </summary>
    public Task<string?> EvaluateAsync(string expression, CancellationToken ct = default) =>
        _service is null || !IsPaused
            ? Task.FromResult<string?>(null)
            : _service.EvaluateAsync(expression, SelectedFrame, ct);

    /// <inheritdoc />
    bool IImmediateDebugger.IsDebugging => IsRunning;

    /// <summary>
    /// Evaluates a line from the Immediate window in the frame being looked at.
    ///
    /// Refuses, with an empty failure, when nothing is stopped. The service is
    /// read once: the session can end on another thread between the check and
    /// the call.
    /// </summary>
    public Task<ReplEvaluation> EvaluateReplAsync(
        string text, bool isExpression, CancellationToken ct = default) =>
        CaptureEvaluationContext().EvaluateAsync(text, isExpression, ct);

    Task<ReplEvaluation> IImmediateDebugger.EvaluateAsync(
        string text, bool isExpression, CancellationToken ct) =>
        EvaluateReplAsync(text, isExpression, ct);

    /// <summary>Whether no session is held or the held one is this service: an event of a replaced service is stale.</summary>
    private bool IsCurrentOrNone(IDebugSessionService service) => _service is null || ReferenceEquals(_service, service);

    public Task StopAsync(CancellationToken ct = default) => StopCoreAsync(preserved: null, ct);

    private Task StopForStartAsync(RunToHereLease? lease, CancellationToken ct) => StopCoreAsync(lease, ct);

    private async Task StopCoreAsync(RunToHereLease? preserved, CancellationToken ct)
    {
        // Detach the captured service before notification: a subscriber may start its replacement.
        if (preserved is null) _runToHereGeneration++;
        var service = _service;
        _service = null;
        _displayedStopContext = null;
        CurrentFrame = null;

        if (_runToHere is { } current)
        {
            if (ReferenceEquals(current, preserved)) current.Service = null;
            else RetireRunToHere(current, completed: false);
        }
        if (service is null) return;
        try
        {
            await service.StopAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            service.Dispose();
        }
    }

    public void Dispose()
    {
        _runToHereGeneration++;
        var service = _service;
        _service = null;
        if (_runToHere is { } lease) RetireRunToHere(lease, completed: false);
        service?.Dispose();
    }
}
