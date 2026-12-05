using System.Text.Json.Nodes;
using Basalt.Core.Localization;
using Basalt.Core.Services;

namespace Basalt.Workspace.Debugging;

/// <summary>
/// Debugging .NET programs through netcoredbg, spoken to over the Debug
/// Adapter Protocol.
///
/// The same adapter serves Visual Basic and C#: it works from the debug symbols
/// the compiler emits, so nothing here is language-specific.
/// </summary>
public sealed partial class NetCoreDebugService : IDebugSessionService
{
    private readonly Func<IDapConnection> _connect;
    private IDapConnection? _client;

    private int _currentThread;

    /// <summary>Why the program last stopped, as the adapter said: "breakpoint", "step", "exception", "pause".</summary>
    private volatile string? _stopReason;

    /// <inheritdoc />
    public string? StoppedException { get; private set; }

    /// <inheritdoc />
    public bool StoppedOnThrow { get; private set; }

    /// <summary>
    /// Which exceptions stop the program, as last asked; null until someone asked, so that a session nobody
    /// configured sends nothing and netcoredbg keeps its own behaviour (it stops on an unhandled exception).
    /// Read and written under <see cref="_exceptionGate"/>, together with the sending of it.
    /// </summary>
    private ExceptionBreaks? _exceptionBreaks;

    /// <summary>
    /// Held while the choice is read and its request written, never while the answer is awaited: a choice made
    /// from the interface thread during the start of a session (the adapter thread sending the stored one) must
    /// not be overtaken on the wire by the older choice, or the debugger would keep what the user just changed.
    /// </summary>
    private readonly Lock _exceptionGate = new();

    /// <summary>Whether the session ends by letting the program go rather than ending it.</summary>
    private volatile bool _detachOnStop;

    /// <inheritdoc />
    public bool DetachesOnStop => _detachOnStop;
    private readonly Dictionary<string, IReadOnlyList<Breakpoint>> _breakpoints = new(StringComparer.Ordinal);

    /// <summary>
    /// Resolved path back to the spelling the IDE uses.
    ///
    /// The debugger reports frames with links resolved, which would not match
    /// the path an editor tab was opened under. Mapping back means "open where
    /// it stopped" finds the file the user already has in front of them.
    /// </summary>
    private readonly Dictionary<string, string> _pathsAsGiven = new(StringComparer.Ordinal);

    /// <summary>
    /// The start of a resolved path and the start the IDE spells it with, learnt from the program launched:
    /// "/private/var/" and "/var/" when the project sits under a linked directory. A file with no breakpoint
    /// in it, reached by stepping or by an exception, is reported resolved and has no entry above.
    /// </summary>
    private (string Resolved, string Given)? _prefixAsGiven;

    public NetCoreDebugService(string adapterPath)
        : this(() => new DapClient(adapterPath))
    {
    }

    /// <summary>Connects through something other than the adapter process, for the tests.</summary>
    internal NetCoreDebugService(Func<IDapConnection> connect) => _connect = connect;

    /// <summary>Whether a debugging session is under way.</summary>
    public bool IsRunning => _client is { IsRunning: true } && Volatile.Read(ref _debuggeeExited) == 0;

    /// <summary>
    /// Whether the program being debugged has ended.
    /// </summary>
    /// <remarks>
    /// netcoredbg outlives the program: after "exited" the adapter process is
    /// still there, so a session judged by the adapter alone stayed "running"
    /// for good, the banner said so, and F5 did nothing until Stop. Written on
    /// the adapter's reading thread, read on the interface thread. An int, so
    /// the "exited" event and the adapter's own exit, which can race on a
    /// Stop, report the ending only once (MarkExited).
    /// </remarks>
    private int _debuggeeExited;

    /// <summary>Records that the program ended; true only for the first caller.</summary>
    private bool MarkExited() => Interlocked.Exchange(ref _debuggeeExited, 1) == 0;

    /// <summary>Whether the program is stopped at a breakpoint or a step.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>
    /// Counts every stop and resume, so that a request prepared in one stop
    /// can tell the program has moved on before it is sent.
    /// </summary>
    private int _stopGeneration;

    /// <summary>
    /// The stop generation that was last reported to the interface.
    ///
    /// <see cref="IsPaused"/> is set the moment "stopped" arrives, before a
    /// breakpoint that waits for a count has decided to resume silently. A
    /// stop the user was never shown is not one to evaluate in: this equals
    /// the current generation only for a stop that was shown and has not
    /// been left since.
    /// </summary>
    private int _shownGeneration = -1;

    private bool IsStopShown =>
        Volatile.Read(ref _shownGeneration) == Volatile.Read(ref _stopGeneration);

    public event EventHandler<StackFrame>? Paused;
    public event EventHandler? Resumed;
    public event EventHandler<int>? Exited;

    /// <summary>Text the debugged program wrote to its console.</summary>
    public event EventHandler<string>? OutputReceived;

    /// <summary>
    /// What the program wrote through Debug and Trace (Debug.Print,
    /// Debug.WriteLine), which Visual Basic 6 sent to the Immediate window.
    ///
    /// netcoredbg reports it as an "output" event of category "console",
    /// apart from the program's own stdout and stderr. It is also raised
    /// through <see cref="OutputReceived"/>, so nothing that listened there
    /// before loses it.
    /// </summary>
    public event EventHandler<string>? DebugOutputReceived;

    /// <summary>The program is running, whether or not it will ever stop.</summary>
    public event EventHandler? Started;

    /// <summary>
    /// Something went wrong on a background thread.
    ///
    /// Debugger events arrive detached from any request, so a failure while
    /// handling one has nowhere to be thrown. It is reported here instead.
    /// </summary>
    public event EventHandler<Exception>? Faulted;

    public Task LaunchAsync(
        string assemblyPath, string? workingDirectory = null, CancellationToken ct = default) =>
        LaunchAsync(assemblyPath, LaunchOptions.In(workingDirectory), ct);

    /// <summary>
    /// Launches with the profile's arguments ("args") and environment ("env"): netcoredbg adds the variables to the
    /// ones it inherits. The program's own arguments follow its assembly, as for "dotnet App.dll a b".
    /// </summary>
    public async Task LaunchAsync(
        string assemblyPath, LaunchOptions options, CancellationToken ct = default)
    {
        var prefix = LinkedPrefix(Path.GetFullPath(assemblyPath));
        var client = await StartAdapterAsync(ct).ConfigureAwait(false);
        if (client is null) return;

        CancellationToken sessionToken;
        lock (_stopStateGate)
        {
            if (!ReferenceEquals(_client, client)) return;
            _prefixAsGiven = prefix;
            _detachOnStop = false;
            sessionToken = _sessionLifetime.Token;
        }

        var launch = new JsonObject
        {
            ["program"] = assemblyPath,
            ["cwd"] = options.WorkingDirectory ?? Path.GetDirectoryName(assemblyPath),
            ["stopAtEntry"] = false
        };

        if (options.Arguments.Count > 0)
            launch["args"] = new JsonArray([.. options.Arguments.Select(a => (JsonNode?)JsonValue.Create(a))]);

        if (options.Environment.Count > 0)
        {
            var env = new JsonObject();
            foreach (var (name, value) in options.Environment) env[name] = value;
            launch["env"] = env;
        }

        try
        {
            using (var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken))
            {
                await PrepareLaunchSymbolsAsync(assemblyPath, preparation.Token).ConfigureAwait(false);
                preparation.Token.ThrowIfCancellationRequested();
            }

            client.Send("launch", launch);

            await ReadyForBreakpointsAsync(client, ct).ConfigureAwait(false);
            await ResendBreakpointsAsync(client, ct).ConfigureAwait(false);
            await SendExceptionBreaksAsync(ct).ConfigureAwait(false);

            await ConfigureBreakpointsAndDispatchAsync(
                client, () => client.Send("configurationDone"), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (StoppedMeanwhile(client, ex))
        {
            // Stopped while it was being configured: the session is over, and says nothing more.
        }
    }

    /// <summary>
    /// Whether a failure is only the session having been stopped from another thread meanwhile: the connection it
    /// used has been taken off the service, and what it throws (a closed pipe, a disposed client) is not news.
    /// </summary>
    private bool StoppedMeanwhile(IDapConnection client, Exception ex) =>
        ex is IOException or InvalidOperationException or OperationCanceledException && SessionEnded(client);

    public Task AttachAsync(int processId, CancellationToken ct = default) => AttachAsync(processId, programPath: null, ct);

    public Task AttachAsync(int processId, string? programPath, CancellationToken ct = default) =>
        AttachAsync(processId, programPath, detachOnStop: false, ct);

    /// <param name="programPath">
    /// The program's assembly as the IDE spells it, so paths reported resolved through a linked directory are
    /// given back in that spelling, as for a launch.
    /// </param>
    /// <param name="detachOnStop">
    /// Whether ending the session lets the program go on running. Measured on netcoredbg 3.2.0: "disconnect" with
    /// terminateDebuggee false on an attached process detaches it (it keeps running, even when it was stopped at a
    /// breakpoint), and with true it kills it. A program the IDE started itself is ended by the IDE, so only the
    /// process the user chose to attach to is let go.
    /// </param>
    public async Task AttachAsync(int processId, string? programPath, bool detachOnStop, CancellationToken ct = default)
    {
        var prefix = programPath is null ? null : LinkedPrefix(Path.GetFullPath(programPath));
        var client = await StartAdapterAsync(ct).ConfigureAwait(false);
        if (client is null) return;

        lock (_stopStateGate)
        {
            if (!ReferenceEquals(_client, client)) return;
            _prefixAsGiven = prefix;
            _detachOnStop = detachOnStop;
        }

        // Answered, unlike a launch's requests: a refused attach must end the session with the adapter's reason,
        // not leave it reported as running over a program nobody debugs. Measured on netcoredbg 3.2.0, "attach"
        // succeeds whatever the process, and the attach itself happens at configurationDone: refused there for a
        // process that has gone (0x80070057), and never answered at all for one that is not .NET.
        JsonObject attached;
        JsonObject configured;

        try
        {
            var attach = client.SendAsync("attach", new JsonObject { ["processId"] = processId }, ct);

            await ReadyForBreakpointsAsync(client, ct).ConfigureAwait(false);
            await ResendBreakpointsAsync(client, ct).ConfigureAwait(false);
            await SendExceptionBreaksAsync(ct).ConfigureAwait(false);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(AttachTimeout);

            try
            {
                Task<JsonObject>? configuration = null;
                await ConfigureBreakpointsAndDispatchAsync(client,
                    () => configuration = client.SendAsync("configurationDone", null, limit.Token), limit.Token)
                    .ConfigureAwait(false);
                configured = await configuration!.ConfigureAwait(false);
                attached = await attach.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!Stop(client)) return;
                throw new TimeoutException(Localizer.Get(StringKeys.DebugAttachTimedOut, processId));
            }
        }
        catch (Exception ex) when (StoppedMeanwhile(client, ex))
        {
            // Stopped while it was attaching: the session is over, and says nothing more.
            return;
        }

        var refusal = new[] { attached, configured }.FirstOrDefault(a => a["success"]?.GetValue<bool>() == false);

        if (refusal is not null)
        {
            if (!Stop(client)) return;
            throw new InvalidOperationException(refusal["message"]?.GetValue<string>() ?? "attach");
        }
    }

    /// <summary>
    /// How long an attach may take before it is given up: a program held by the wait hook is attached in well
    /// under a second. Shorter in the tests.
    /// </summary>
    internal TimeSpan AttachTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private async Task<IDapConnection?> StartAdapterAsync(CancellationToken ct)
    {
        Stop();

        var connectedClient = _connect();
        lock (_stopStateGate)
        {
            Volatile.Write(ref _debuggeeExited, 0);
            _sessionLifetime = new CancellationTokenSource();
            _sessionId = Guid.NewGuid();
            _hits.Clear();
            _completedBreakpointRequests.Clear();
            _breakpointsReady = false;
            _initialized = null;
            _client = connectedClient;
        }
        connectedClient.EventReceived += OnEvent;
        connectedClient.Exited += (_, code) =>
        {
            bool reportExit;
            lock (_stopStateGate)
            {
                if (!ReferenceEquals(_client, connectedClient)) return;
                _breakpointsReady = false;
                AdvanceStopGeneration(paused: false);
                _sessionLifetime.Cancel();
                reportExit = MarkExited();
            }

            // The program's own "exited" already said it ended; the adapter
            // closing afterwards is not a second ending to report.
            if (reportExit) Exited?.Invoke(this, code);
        };

        // netcoredbg raises "initialized" while it is still answering
        // "initialize", so the watch is armed before the request goes out.
        // Waiting for it afterwards would wait for an event already past.
        var initialized = WaitForEventAsync(connectedClient, "initialized", CancellationToken.None);
        lock (_stopStateGate)
        {
            if (!ReferenceEquals(_client, connectedClient)) return null;
            _initialized = initialized;
        }

        try
        {
            await connectedClient.SendAsync("initialize", new JsonObject
            {
                ["adapterID"] = "basalt",
                ["linesStartAt1"] = true,
                ["columnsStartAt1"] = true,
                ["pathFormat"] = "path",
                ["supportsVariableType"] = true
            }, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (StoppedMeanwhile(connectedClient, exception))
        {
            return null;
        }

        lock (_stopStateGate)
            return SessionEnded(connectedClient) ? null : connectedClient;
    }

    /// <summary>
    /// Set once the adapter will accept breakpoints.
    ///
    /// The protocol says breakpoints go after the "initialized" event and
    /// before "configurationDone"; sending them earlier leaves them unbound.
    /// </summary>
    private Task? _initialized;

    private async Task ReadyForBreakpointsAsync(IDapConnection client, CancellationToken ct)
    {
        Task initialized;
        CancellationToken lifetime;
        lock (_stopStateGate)
        {
            if (SessionEnded(client)) throw new ObjectDisposedException(nameof(NetCoreDebugService));
            initialized = _initialized ?? throw new InvalidOperationException();
            lifetime = _sessionLifetime.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        await initialized.WaitAsync(TimeSpan.FromSeconds(30), linked.Token).ConfigureAwait(false);

        lock (_stopStateGate)
        {
            if (SessionEnded(client)) throw new ObjectDisposedException(nameof(NetCoreDebugService));
            _breakpointsReady = true;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Measured on netcoredbg 3.2.0: the filters are "all" (every exception, at its throw, breakMode "always") and
    /// "user-unhandled"; neither is needed for an exception nothing handles, which stops anyway.
    /// </remarks>
    public Task SetExceptionBreaksAsync(ExceptionBreaks breaks, CancellationToken ct = default)
    {
        lock (_exceptionGate) _exceptionBreaks = breaks;

        return SendExceptionBreaksAsync(ct);
    }

    /// <summary>
    /// Sends the choice made so far, if there is one and a session to send it to. Idempotent: the debugger
    /// replaces its filters with each request.
    /// </summary>
    private async Task SendExceptionBreaksAsync(CancellationToken ct)
    {
        Task<JsonObject> answer;

        lock (_exceptionGate)
        {
            if (_exceptionBreaks is not { } breaks || _client is not { } client) return;

            var filters = new JsonArray();
            if (breaks.WhenThrown) filters.Add("all");
            if (breaks.WhenUserUnhandled) filters.Add("user-unhandled");

            try
            {
                if (!client.IsRunning) return;

                // The request is written before SendAsync returns its task; the wait is outside the lock.
                answer = client.SendAsync("setExceptionBreakpoints", new JsonObject { ["filters"] = filters }, ct);
            }
            catch (InvalidOperationException)
            {
                // The session ended between the check and the send: there is nothing left to configure.
                return;
            }
        }

        var response = await answer.ConfigureAwait(false);

        // Not fatal: the program runs on, only without the stops the user asked for, which is said.
        if (response["success"]?.GetValue<bool>() == false)
            Faulted?.Invoke(this, new InvalidOperationException(
                response["message"]?.GetValue<string>() ?? "setExceptionBreakpoints"));
    }

    /// <summary>
    /// Resolves a path the way the debugger will see it.
    ///
    /// netcoredbg matches breakpoints against the paths recorded in the debug
    /// symbols by comparing text, so a path reached through a symlink never
    /// matches and the breakpoint is silently ignored. On macOS this is not an
    /// edge case: /tmp is a symlink to /private/tmp, and a project built there
    /// records the resolved form. Resolving here makes the two agree.
    ///
    /// Internal rather than private so a test that builds its own PDB in
    /// memory (rather than through "dotnet build", whose working directory
    /// the kernel already canonicalizes) can give the compiler the same
    /// resolved path it will later ask the debugger to break on.
    /// </summary>
    internal static string ResolvePath(string filePath)
    {
        try
        {
            var full = Path.GetFullPath(filePath);

            // ResolveLinkTarget returns null when the path is not a link, and
            // needs the file to exist; either way the original is the answer.
            return File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName
                   ?? ResolveThroughDirectories(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return filePath;
        }
    }

    /// <summary>
    /// The first linked directory on the way to a path, as the IDE spells it and as it resolves:
    /// ("/private/var/", "/var/") for a project under /var on macOS. Null when no directory on the way is a link.
    /// </summary>
    /// <remarks>
    /// Found by asking each directory from the root down whether it is a link, not by comparing the two
    /// spellings: "/var" against "/private/var" have "var" in common, and a comparison of the ends would map
    /// "/private/" to "/" and rewrite paths that never went through the link.
    /// </remarks>
    internal static (string Resolved, string Given)? LinkedPrefix(string givenPath)
    {
        try
        {
            var full = Path.GetFullPath(givenPath);
            var root = Path.GetPathRoot(full) ?? "";
            var directory = root;

            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).SkipLast(1))
            {
                directory = Path.Combine(directory, part);

                if (new DirectoryInfo(directory).LinkTarget is null) continue;

                var target = Directory.ResolveLinkTarget(directory, returnFinalTarget: true)?.FullName;

                return target is null ? null : (WithSeparator(target), WithSeparator(directory));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unreadable on the way: paths are reported as the adapter gives them, as before.
        }

        return null;
    }

    private static string WithSeparator(string directory) =>
        directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;

    /// <summary>
    /// Resolves links in the directories leading to a file.
    ///
    /// The file itself is usually real while a directory above it is the link,
    /// which is the case for /tmp, so the containing directory is what has to
    /// be resolved.
    /// </summary>
    private static string ResolveThroughDirectories(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (directory is null) return fullPath;

        var resolved = Directory.ResolveLinkTarget(directory, returnFinalTarget: true)?.FullName;

        if (resolved is not null)
            return Path.Combine(resolved, Path.GetFileName(fullPath));

        // Walk up: a link may be further along, as with /tmp/a/b/c.vb.
        var parent = Path.GetDirectoryName(directory);

        if (parent is null || parent == directory) return fullPath;

        var resolvedParent = ResolveThroughDirectories(directory);

        return resolvedParent == directory
            ? fullPath
            : Path.Combine(resolvedParent, Path.GetFileName(fullPath));
    }

    public Task ContinueAsync(CancellationToken ct = default) =>
        ResumeAsync("continue", ct);

    /// <summary>
    /// Breaks into a running program.
    ///
    /// Not routed through ResumeAsync, which refuses unless the program is
    /// stopped: this is the one command that means anything only while it
    /// is running. The "stopped" event that follows does the rest.
    /// </summary>
    public async Task PauseAsync(CancellationToken ct = default)
    {
        if (_client is null || IsPaused) return;

        // The adapter names a thread on its own only once something has
        // stopped, and the "thread" event that would name one can arrive
        // after the program is already reported running. Asked with no
        // thread, netcoredbg refuses the request outright (0x80070057), so
        // the threads are fetched when none is known yet.
        //
        // Asked again for a few seconds when there is none yet, or the pause is refused: just after an attach the
        // adapter answers "threads" with nothing while it is still reading the program, and a Break All pressed
        // then was dropped without a word. Measured: two journeys in three paused nothing.
        for (var attempt = 0; attempt < PauseAttempts; attempt++)
        {
            if (_client is not { } client || IsPaused) return;

            if (_currentThread == 0) await AdoptAThreadAsync(ct).ConfigureAwait(false);

            if (_currentThread != 0)
            {
                var generation = Volatile.Read(ref _stopGeneration);
                var answer = await client.SendAsync("pause", new JsonObject
                {
                    ["threadId"] = _currentThread
                }, ct).ConfigureAwait(false);

                if (answer["success"]?.GetValue<bool>() != false) return;

                // Refused: the thread named may be one that has ended. Another is found on the next try, unless
                // a stop arrived meanwhile and named the thread it is about (the generation moved on).
                if (IsPaused || generation != Volatile.Read(ref _stopGeneration)) return;

                _currentThread = 0;
            }

            await Task.Delay(PauseRetryDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How many times a Break All is tried before it is given up, and how far apart.</summary>
    private const int PauseAttempts = 25;

    private static readonly TimeSpan PauseRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Makes the current thread one whose stack reaches the program's own code: the first with a frame that has
    /// a source file, else the first with any frame. Left as it is when none has either.
    /// </summary>
    private async Task SelectThreadRunningTheProgramAsync()
    {
        if (_client is not { } client) return;
        var generation = Volatile.Read(ref _stopGeneration);

        // The thread named is kept when it is in the program's code already (Debugger.Break, VB's Stop).
        if (_currentThread != 0)
        {
            var own = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = _currentThread }).ConfigureAwait(false);

            if (own["body"]?["stackFrames"] is JsonArray ownFrames && ownFrames.OfType<JsonObject>().Any(f => SourcePathOf(f).Length > 0))
                return;
        }

        var answer = await client.SendAsync("threads", new JsonObject()).ConfigureAwait(false);

        if (answer["body"]?["threads"] is not JsonArray threads) return;

        int? withFrames = null;

        foreach (var thread in threads)
        {
            var id = thread?["id"]?.GetValue<int>() ?? 0;

            if (id == 0) continue;

            var trace = await client.SendAsync("stackTrace", new JsonObject { ["threadId"] = id }).ConfigureAwait(false);

            if (trace["body"]?["stackFrames"] is not JsonArray { Count: > 0 } frames) continue;

            withFrames ??= id;

            if (frames.OfType<JsonObject>().Any(f => SourcePathOf(f).Length > 0))
            {
                TrySelectThread(client, generation, id);
                return;
            }
        }

        if (withFrames is { } some) TrySelectThread(client, generation, some);
    }

    /// <summary>Takes the first thread the adapter admits to having.</summary>
    private async Task AdoptAThreadAsync(CancellationToken ct)
    {
        var client = _client;
        if (client is null) return;
        var generation = Volatile.Read(ref _stopGeneration);

        var answer = await client
            .SendAsync("threads", new JsonObject(), ct)
            .ConfigureAwait(false);

        if (answer?["body"]?["threads"] is not JsonArray threads) return;

        foreach (var thread in threads)
        {
            if (thread?["id"]?.GetValue<int>() is { } id and not 0)
            {
                TrySelectThread(client, generation, id);
                return;
            }
        }
    }

    public Task StepOverAsync(CancellationToken ct = default) =>
        ResumeAsync("next", ct);

    public Task StepIntoAsync(CancellationToken ct = default) =>
        ResumeAsync("stepIn", ct);

    public Task StepOutAsync(CancellationToken ct = default) =>
        ResumeAsync("stepOut", ct);

    private Task ResumeAsync(string command, CancellationToken ct) =>
        CaptureExecutionStop() is { } stop
            ? ResumeAtStopAsync(command, stop, reportResume: true, ct)
            : Task.CompletedTask;

    public Task<IReadOnlyList<StackFrame>> GetCallStackAsync(CancellationToken ct = default) =>
        ReadCallStackAsync(threadId: null, ct);

    /// <summary>Reads a thread's frames without changing the execution thread.</summary>
    public Task<IReadOnlyList<StackFrame>> GetThreadCallStackAsync(int threadId, CancellationToken ct = default) =>
        ReadCallStackAsync(threadId, ct);

    private async Task<IReadOnlyList<StackFrame>> ReadCallStackAsync(int? threadId, CancellationToken ct)
    {
        var stop = CaptureExecutionStop();
        if (stop is null) return [];

        Task<JsonObject> pending;
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];

            pending = stop.Client.SendAsync("stackTrace", new JsonObject
            {
                ["threadId"] = threadId ?? stop.ThreadId
            }, ct);
        }

        var response = await pending.ConfigureAwait(false);

        var frames = response["body"]?["stackFrames"] as JsonArray;
        if (frames is null) return [];

        var stack = frames
            .OfType<JsonObject>()
            .Select(f =>
            {
                var name = f["name"]?.GetValue<string>() ?? "";

                // A Visual Basic frame is named as its source names it: "ComputeAsync()", not its state
                // machine's MoveNext; "Fail(n As Integer)", not "Fail(Int32 n)".
                return new StackFrame(
                    IsBasicSource(SourcePathOf(f)) ? VbDisplay.FrameName(name) : name,
                    AsGiven((f["source"] as JsonObject)?["path"]?.GetValue<string>()),
                    f["line"]?.GetValue<int>() ?? 0)
                {
                    ModuleId = f["moduleId"]?.ToJsonString(),
                    DebugDocumentPath = f["source"]?["path"]?.GetValue<string>()
                };
            })
            .ToList();

        lock (_stopStateGate)
        {
            return IsCurrentExecutionStop(stop) ? stack : [];
        }
    }

    /// <summary>Reports a path in the spelling the IDE knows it by.</summary>
    private string? AsGiven(string? path)
    {
        if (path is null) return null;

        lock (_stopStateGate)
        {
            if (_pathsAsGiven.TryGetValue(path, out var original)) return original;

            return _prefixAsGiven is var (resolved, given) && path.StartsWith(resolved, StringComparison.Ordinal)
                ? given + path[resolved.Length..]
                : path;
        }
    }

    /// <summary>
    /// A frame of the stopped thread: the id to ask the adapter about it by, null when that id cannot be known,
    /// and its source file or "".
    /// </summary>
    private readonly record struct FrameRef(int? Id, string SourcePath);

    public async Task<IReadOnlyList<VariableValue>> GetLocalsAsync(
        int frameIndex, CancellationToken ct = default)
    {
        var stop = CaptureExecutionStop();
        if (stop is null) return [];

        var frames = await ReadFramesAsync(stop, ct).ConfigureAwait(false);
        if (frameIndex < 0 || frameIndex >= frames.Count || frames[frameIndex].Id is not { } frameId) return [];

        Task<IReadOnlyList<VariableValue>> pending;
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];
            pending = ReadLocalsAsync(stop.Client, frameId, ct);
        }

        var locals = await pending.ConfigureAwait(false);
        var basic = IsBasicSource(frames[frameIndex].SourcePath);
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];
            _expandAsBasic = basic;
        }

        return basic ? [.. locals.Select(AsBasic)] : locals;
    }

    /// <summary>Whether the variables expanded next are written as Visual Basic: those of the frame read last.</summary>
    private bool _expandAsBasic;

    /// <summary>A variable written as Visual Basic: Me, Integer, Nothing.</summary>
    private static VariableValue AsBasic(VariableValue value) => value with
    {
        Name = VbDisplay.Name(value.Name),
        Type = VbDisplay.Type(value.Type),
        Value = VbDisplay.Value(value.Value),
    };

    /// <summary>A frame's locals as the user wrote them, an Async or Iterator method's included.</summary>
    private static async Task<IReadOnlyList<VariableValue>> ReadLocalsAsync(
        IDapConnection client, int frameId, CancellationToken ct, bool includeHoisted = true)
    {

        var scopes = await client.SendAsync("scopes", new JsonObject
        {
            ["frameId"] = frameId
        }, ct).ConfigureAwait(false);

        var scopeList = scopes["body"]?["scopes"] as JsonArray;
        if (scopeList is null) return [];

        var values = new List<VariableValue>();

        foreach (var scope in scopeList.OfType<JsonObject>())
        {
            var reference = scope["variablesReference"]?.GetValue<int>() ?? 0;
            if (reference == 0) continue;

            values.AddRange(await ReadVariablesAsync(client, reference, ct).ConfigureAwait(false));
        }

        return includeHoisted ? await UnhoistAsync(client, values, ct).ConfigureAwait(false) : values;
    }

    /// <summary>
    /// The locals of an Async or Iterator method, which the compiler moves into fields of a generated state
    /// machine. Measured on netcoredbg 3.2.0: in ComputeAsync(n) the frame holds only "this", typed
    /// Program.VB$StateMachine_1_ComputeAsync, and n, before and doubled are its fields $VB$Local_n,
    /// $VB$ResumableLocal_before$0 and $VB$ResumableLocal_doubled$1. They are shown under their own names, with
    /// the method's Me ($VB$Me) as Me; the machine's own fields ($State, $Builder, awaiters) are left out.
    /// </summary>
    private static async Task<IReadOnlyList<VariableValue>> UnhoistAsync(
        IDapConnection client, IReadOnlyList<VariableValue> values, CancellationToken ct)
    {
        var holder = values.FirstOrDefault(IsGeneratedHolder);

        if (holder is not { Reference: > 0 }) return values;

        var hoisted = await HoistedLocalsAsync(client, holder.Reference, depth: 0, ct).ConfigureAwait(false);
        var unhoisted = new List<VariableValue>();

        foreach (var value in values)
        {
            if (ReferenceEquals(value, holder)) unhoisted.AddRange(hoisted);
            else unhoisted.Add(value);
        }

        return unhoisted;
    }

    /// <summary>
    /// A frame's "this" that is not the user's object but one the compiler made: an Async or Iterator method's
    /// state machine, or a lambda's closure, whose fields are the locals the source declared or captured.
    /// </summary>
    private static bool IsGeneratedHolder(VariableValue value) =>
        value.Name == "this"
        && (value.Type.Contains("VB$StateMachine_", StringComparison.Ordinal)
            || value.Type.Contains("_Closure$__", StringComparison.Ordinal));

    /// <summary>
    /// The fields of a state machine or a closure that hold source locals, under their source names. A closure
    /// the machine holds (locals captured by a lambda inside an Async method) is opened in turn. Two fields may
    /// carry one name (two loops each declaring "item" around an Await): both are shown, since which one is in
    /// scope where the program stopped is not in what the adapter reports, and a guess would show a value
    /// from the other loop as if it were this one.
    /// </summary>
    private static async Task<List<VariableValue>> HoistedLocalsAsync(
        IDapConnection client, int reference, int depth, CancellationToken ct)
    {
        var fields = await ReadVariablesAsync(client, reference, ct).ConfigureAwait(false);
        var hoisted = new List<VariableValue>();

        foreach (var field in fields)
        {
            if (depth < 3 && field.Reference > 0 && IsClosureField(field))
            {
                hoisted.AddRange(await HoistedLocalsAsync(client, field.Reference, depth + 1, ct).ConfigureAwait(false));
                continue;
            }

            if (SourceNameOfHoisted(field.Name) is { } name) hoisted.Add(field with { Name = name });
        }

        return hoisted;
    }

    /// <summary>A field holding a closure: its type is one, or its name says so ("$VB$ResumableLocal_$VB$Closure_2$1").</summary>
    private static bool IsClosureField(VariableValue field) =>
        field.Type.Contains("_Closure$__", StringComparison.Ordinal)
        || field.Name.Contains("$VB$Closure_", StringComparison.Ordinal);

    /// <summary>The name a hoisted field had in the source, or null for the state machine's own fields.</summary>
    internal static string? SourceNameOfHoisted(string fieldName) => SourceNameOfHoisted(fieldName, out _);

    /// <param name="slot">The compiler's slot number for a resumable local, -1 for any other field.</param>
    internal static string? SourceNameOfHoisted(string fieldName, out int slot)
    {
        slot = -1;

        if (fieldName == "$VB$Me") return "Me";

        const string local = "$VB$Local_";
        const string resumable = "$VB$ResumableLocal_";

        string? name = null;

        if (fieldName.StartsWith(local, StringComparison.Ordinal))
        {
            name = fieldName[local.Length..];
        }
        else if (fieldName.StartsWith(resumable, StringComparison.Ordinal))
        {
            var rest = fieldName[resumable.Length..];
            var dollar = rest.LastIndexOf('$');

            if (dollar > 0 && int.TryParse(rest[(dollar + 1)..], out var number)) slot = number;

            name = dollar > 0 ? rest[..dollar] : rest;
        }

        // A VB identifier cannot hold "$": what is left is the compiler's own (a closure, a spill), not a local.
        return name is { Length: > 0 } && !name.Contains('$') ? name : null;
    }

    /// <summary>Expands a variable that has children, such as an object.</summary>
    public async Task<IReadOnlyList<VariableValue>> ExpandAsync(
        int variablesReference, CancellationToken ct = default)
    {
        var stop = CaptureExecutionStop();
        if (stop is null || variablesReference == 0) return [];

        bool basic;
        Task<List<VariableValue>> pending;
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];
            basic = _expandAsBasic;
            pending = ReadVariablesAsync(stop.Client, variablesReference, ct);
        }

        var children = await pending.ConfigureAwait(false);
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];
        }

        return basic ? [.. children.Select(AsBasic)] : children;
    }

    /// <summary>The children of a reference, asked on the connection the caller read once: Stop clears the field.</summary>
    private static async Task<List<VariableValue>> ReadVariablesAsync(IDapConnection client, int reference, CancellationToken ct)
    {
        var response = await client.SendAsync("variables", new JsonObject
        {
            ["variablesReference"] = reference
        }, ct).ConfigureAwait(false);

        var variables = response["body"]?["variables"] as JsonArray;
        if (variables is null) return [];

        return variables
            .OfType<JsonObject>()
            .Select(v => new VariableValue(
                v["name"]?.GetValue<string>() ?? "",
                v["value"]?.GetValue<string>() ?? "",
                v["type"]?.GetValue<string>() ?? "",
                (v["variablesReference"]?.GetValue<int>() ?? 0) != 0)
            {
                Reference = v["variablesReference"]?.GetValue<int>() ?? 0
            })
            .ToList();
    }

    /// <summary>
    /// The stopped thread's frames, read fresh for each caller. Each request keeps its own list: a watch, a
    /// hover and the Variables panel ask at once, on pool threads, and a list shared between them was read
    /// half rewritten.
    /// </summary>
    private async Task<IReadOnlyList<FrameRef>> ReadFramesAsync(ExecutionStop stop, CancellationToken ct)
    {
        Task<JsonObject> pending;
        lock (_stopStateGate)
        {
            if (!IsCurrentExecutionStop(stop)) return [];
            pending = stop.Client.SendAsync("stackTrace", new JsonObject { ["threadId"] = stop.ThreadId }, ct);
        }

        var response = await pending.ConfigureAwait(false);
        if (response["body"]?["stackFrames"] is not JsonArray frames) return [];

        return await ResolveFrameReferencesAsync(stop.Client, frames, stop.ThreadId, stop.Generation, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What to add to a frame's id when the adapter cannot expose the underlying stack through paging.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stopped on an unhandled exception, netcoredbg 3.2.0 lists only the program's own frames, without a module
    /// or column, but numbers its ids from the throw site, through the library frames it hides: the listed
    /// frame k answers to id k plus the number of hidden frames. Measured: a throw in user code three calls deep
    /// gave Fail, Middle and Main at ids 1, 2 and 3; a FormatException from Integer.Parse gave Middle and Main
    /// at 2 and 3, the hidden ids holding only $exception. At any other stop the ids are right, and the frames
    /// carry a module, which is how the two are told apart.
    /// </para>
    /// <para>
    /// The older fallback estimates the shift from the bottom: when the last id the adapter answers for is Main's,
    /// the ids past the listed frames are the hidden ones. Measured on both cases above: the last ids were 3,
    /// for three and for two listed frames. This estimate cannot account for frames below Main or between
    /// reported methods.
    /// </para>
    /// </remarks>
    /// <returns>The shift, or null when it cannot be measured.</returns>
    private static async Task<int?> FrameIdShiftAsync(
        IDapConnection client, IReadOnlyList<JsonObject> listed, CancellationToken ct)
    {
        var firstId = listed[0]["id"]?.GetValue<int>() ?? 0;

        // The last id the adapter knows is the outermost frame, Main; the hidden frames are the ones above the
        // listed, at the throw site, so their number is what the ids run past the listed frames. Asked id by id
        // from the last listed one, until the adapter knows no more.
        var lastKnown = -1;
        var endFound = false;

        // Up to the limit of hidden frames, and one further to see where the ids end.
        for (var id = firstId + listed.Count - 1; id <= firstId + listed.Count + HiddenFramesLimit; id++)
        {
            if (!await KnowsFrameAsync(client, id, ct).ConfigureAwait(false))
            {
                endFound = true;
                break;
            }

            lastKnown = id;
        }

        // Nothing known where Main should be, or no end within reach (more hidden frames than are looked through):
        // no locals are shown rather than another frame's.
        return lastKnown < 0 || !endFound ? null : lastKnown - (firstId + listed.Count - 1);
    }

    /// <summary>How many hidden library frames above a listed one are looked through.</summary>
    private const int HiddenFramesLimit = 16;

    /// <summary>Whether the adapter has a frame with this id: it refuses "scopes" for one it does not.</summary>
    private static async Task<bool> KnowsFrameAsync(IDapConnection client, int frameId, CancellationToken ct)
    {
        var scopes = await client.SendAsync("scopes", new JsonObject { ["frameId"] = frameId }, ct).ConfigureAwait(false);

        return scopes["success"]?.GetValue<bool>() == true;
    }

    private static string SourcePathOf(JsonObject? frame) =>
        (frame?["source"] as JsonObject)?["path"]?.GetValue<string>() ?? "";

    /// <summary>Whether a frame's source is Visual Basic, whose expressions the evaluator must have translated.</summary>
    private static bool IsBasicSource(string filePath)
    {
        var extension = Path.GetExtension(filePath);

        return extension.Equals(".vb", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbhtml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbrazor", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bas", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> EvaluateAsync(
        string expression, int frameIndex, CancellationToken ct = default)
    {
        var stop = CaptureExecutionStop();
        if (stop is null) return null;

        var client = stop.Client;
        var gateHeld = false;
        var dispatched = false;
        CancellationTokenSource? lifetime = null;
        CancellationTokenSource? preparation = null;
        DebugStopContext? context = null;
        var numericSessionId = Guid.Empty;
        try
        {
            VbExpressionTranslator.PreparedExpression? prepared = null;
            if (!IsPlainName(expression))
                prepared = await Task.Run(() => VbExpressionTranslator.Prepare(expression), ct).ConfigureAwait(false);

            if (prepared is { Refused: false, RequiredLocals.Count: > 0 })
            {
                lock (_stopStateGate)
                {
                    if (!IsCurrentExecutionStop(stop) || _currentThread != stop.ThreadId) return null;
                    numericSessionId = _sessionId;
                    lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetime.Token);
                }

                lifetime.CancelAfter(NumericWatchTimeout);
                preparation = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            }

            var frames = await ReadFramesAsync(stop, preparation?.Token ?? ct).ConfigureAwait(false);
            if (frameIndex < 0 || frameIndex >= frames.Count) return null;

            var frameId = frames[frameIndex].Id;
            var sourcePath = frames[frameIndex].SourcePath;
            if (frameId is null) return null;

            if (frameId is { } localsFrame && IsPlainName(expression))
            {
                var found = await FindLocalAsync(client, localsFrame, expression, IsBasicSource(sourcePath), ct).ConfigureAwait(false);
                if (!IsCurrentEvaluationStop(stop)) return null;
                if (found.Found) return found.Value;
                if (found.Ambiguous) return null;
            }

            if (!IsCurrentEvaluationStop(stop)) return null;
            if (!IsBasicSource(sourcePath))
            {
                preparation?.Dispose();
                preparation = null;
                lifetime?.Dispose();
                lifetime = null;
                prepared = null;
            }
            else if (prepared is { Refused: false, RequiredLocals.Count: > 0 })
            {
                lock (_stopStateGate)
                {
                    context = _currentStopContext;
                    if (context is null || !IsCurrentAssignment(stop, context)) return null;
                }

                await _executionGate.WaitAsync(preparation!.Token).ConfigureAwait(false);
                gateHeld = true;
                if (!IsCurrentAssignment(stop, context)) return null;
            }

            var preparationToken = preparation?.Token ?? ct;
            var forms = await EvaluatorFormsAsync(expression, sourcePath, client, frameId, preparationToken, prepared)
                .ConfigureAwait(false);
            foreach (var form in forms)
            {
                if (!IsCurrentEvaluationStop(stop)) return null;

                var arguments = new JsonObject
                {
                    ["expression"] = form,
                    ["context"] = "watch"
                };

                if (frameId is { } id) arguments["frameId"] = id;
                if (BeforeWatchDispatchForTests is { } beforeDispatch)
                    await beforeDispatch().WaitAsync(preparationToken).ConfigureAwait(false);

                Task<JsonObject> pending;
                lock (_stopStateGate)
                {
                    preparationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentExecutionStop(stop) || _currentThread != stop.ThreadId) return null;
                    pending = client.SendAsync("evaluate", arguments, lifetime?.Token ?? ct);
                    dispatched = true;
                }

                var response = await pending.ConfigureAwait(false);
                dispatched = false;
                if (gateHeld && response["success"]?.GetValue<bool>() != true && IsAdapterEvaluationTimeout(response))
                {
                    await StopTimedOutNumericWatchAsync(stop, numericSessionId).ConfigureAwait(false);
                    return null;
                }

                if (!IsCurrentEvaluationStop(stop)) return null;
                if (response["success"]?.GetValue<bool>() == true)
                {
                    var result = response["body"]?["result"]?.GetValue<string>();
                    return result is not null && IsBasicSource(sourcePath) ? VbDisplay.Value(result) : result;
                }

                if (!WorthAnotherReading(form, response, mayRunCodeOnce: gateHeld)) return null;
            }

            return null;
        }
        catch (OperationCanceledException) when (lifetime?.IsCancellationRequested == true)
        {
            if (dispatched)
                await StopTimedOutNumericWatchAsync(stop, numericSessionId).ConfigureAwait(false);

            return null;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException
            || exception is InvalidOperationException && SessionEnded(client))
        {
            return null;
        }
        finally
        {
            preparation?.Dispose();
            lifetime?.Dispose();
            if (gateHeld) _executionGate.Release();
        }
    }

    /// <summary>
    /// Evaluates a line from the Immediate window, in the "repl" context.
    ///
    /// "repl" rather than "watch": a watch is an expression the debugger may
    /// refuse to let change anything, while the Immediate window is where one
    /// assigns and calls. The frame is looked up here from a fresh stack
    /// trace instead of the shared list of ids, because this runs on whatever
    /// thread the Immediate window used and the list is rewritten by others.
    /// </summary>
    private async Task<ReplEvaluation> EvaluateReplCoreAsync(
        string text, int frameIndex, ExecutionStop stop, DebugStopContext context, CancellationToken ct)
    {
        var client = stop.Client;
        var generation = stop.Generation;
        if (!IsCurrentAssignment(stop, context)) return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateStale));

        try
        {
            var trace = await client.SendAsync("stackTrace", new JsonObject
            {
                ["threadId"] = context.ThreadId
            }, ct).ConfigureAwait(false);

            if (trace["body"]?["stackFrames"] is not JsonArray frames || frameIndex < 0 || frameIndex >= frames.Count)
                return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateNoValue));

            var references = await ResolveFrameReferencesAsync(
                client, frames, context.ThreadId, generation, ct).ConfigureAwait(false);
            if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
            if (frameIndex >= references.Count || references[frameIndex].Id is not { } effectiveFrameId)
                return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateNoValue));

            var sourcePath = references[frameIndex].SourcePath;

            if (IsPlainName(text))
            {
                var local = await FindLocalAsync(client, effectiveFrameId, text, IsBasicSource(sourcePath), ct).ConfigureAwait(false);
                if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
                if (local.Found || local.Ambiguous)
                    return new ReplEvaluation(local.Found, local.Value ?? "");
            }

            var forms = await EvaluatorFormsAsync(text, sourcePath, client, effectiveFrameId, ct).ConfigureAwait(false);
            if (!IsCurrentAssignment(stop, context)) return StaleAssignment();
            string? firstRefusal = null;
            foreach (var form in forms)
            {
                var arguments = new JsonObject
                {
                    ["expression"] = form,
                    ["context"] = "repl",
                    ["frameId"] = effectiveFrameId
                };

                // The frame id belongs to the stop it was read in. If the program
                // ran on while the stack was fetched, the id names nothing (or
                // another frame) and the answer would be about the wrong place.
                var dispatched = await DispatchCapturedReplAsync(stop, context, arguments, ct).ConfigureAwait(false);
                if (dispatched.Failure is not null) return dispatched.Failure;
                var response = dispatched.Response!;

                if (response["success"]?.GetValue<bool>() == true)
                {
                    var result = response["body"]?["result"]?.GetValue<string>() ?? "";

                    return new ReplEvaluation(true, IsBasicSource(sourcePath) ? VbDisplay.Value(result) : result);
                }

                // The likeliest reading's refusal is the one worth showing; the others are guesses that failed too.
                firstRefusal ??= response["message"]?.GetValue<string>() ?? "";

                if (!WorthAnotherReading(form, response, mayRunCodeOnce: true)) break;
            }

            return new ReplEvaluation(false, firstRefusal ?? "");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
                                      || (ex is InvalidOperationException && SessionEnded(client)))
        {
            // The session ended while the line was being evaluated. A client
            // disposed by Stop throws InvalidOperationException (its process
            // is gone), not the IOException of a closed pipe; the same type
            // is also what a malformed answer throws while it is read, and
            // that one is a bug to see, so only the first is caught.
            return new ReplEvaluation(false, Localizer.Get(StringKeys.ImmediateSessionEnded));
        }
    }

    /// <summary>Whether the connection a request was made on has been stopped or has died.</summary>
    private bool SessionEnded(IDapConnection client)
    {
        if (!ReferenceEquals(_client, client)) return true;

        try
        {
            return !client.IsRunning;
        }
        catch (InvalidOperationException)
        {
            // Asking a disposed client whether it runs is itself the answer.
            return true;
        }
    }

    /// <summary>
    /// How long a disconnect may take to be answered before the adapter is closed anyway. Measured on netcoredbg
    /// 3.2.0: it answers within milliseconds, also when detaching from a process stopped at a breakpoint.
    /// </summary>
    internal TimeSpan DisconnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the synchronous stop (a window closing, a session replaced) waits for the answer: it holds the interface
    /// thread, so it waits much less than <see cref="DisconnectTimeout"/>.
    /// </summary>
    internal TimeSpan SynchronousDisconnectTimeout { get; set; } = TimeSpan.FromSeconds(1);

    public async Task StopAsync(CancellationToken ct = default)
    {
        var answer = BeginStop(out var client);

        if (client is null) return;

        await CompleteStopAsync(client, answer, ct).ConfigureAwait(false);
    }

    private async Task CompleteStopAsync(
        IDapConnection client, Task<JsonObject>? answer, CancellationToken ct)
    {
        try
        {
            // The answer is waited for: DapClient kills the adapter a second after its input closes, and an adapter
            // killed in the middle of detaching could leave the process it was let go of suspended.
            if (answer is not null) await answer.WaitAsync(DisconnectTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException)
        {
            // Not answered in time, or the adapter has gone: closed regardless.
        }
        finally
        {
            client.Dispose();
        }
    }

    private bool Stop(IDapConnection? expectedClient = null)
    {
        var answer = BeginStop(out var client, expectedClient);

        if (client is null) return false;

        try
        {
            answer?.Wait(SynchronousDisconnectTimeout);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is IOException or OperationCanceledException))
        {
            // The adapter has gone.
        }
        finally
        {
            client.Dispose();
        }

        return true;
    }

    /// <summary>
    /// Gives the session up and asks the adapter to disconnect, without waiting: the connection is taken off the
    /// service first, so nothing sends to it again. Null client when there was no session.
    /// </summary>
    private Task<JsonObject>? BeginStop(out IDapConnection? client, IDapConnection? expectedClient = null)
    {
        bool terminateDebuggee;
        lock (_stopStateGate)
        {
            client = _client;
            if (client is null) return null;
            if (expectedClient is not null && !ReferenceEquals(client, expectedClient))
            {
                client = null;
                return null;
            }

            // Invalidate before disconnecting so a prepared mutation cannot
            // be dispatched after the session has been given up.
            MarkExited();
            _client = null;
            _debugModulePaths.Clear();
            _breakpointsReady = false;
            AdvanceStopGeneration(paused: false);
            _sessionLifetime.Cancel();
            StoppedException = null;
            StoppedOnThrow = false;
            terminateDebuggee = !_detachOnStop;
        }

        Task<JsonObject>? answer = null;

        try
        {
            // A dead adapter drops the request and never answers: asking would only make every Stop wait out the timeout.
            if (client.IsRunning)
                answer = client.SendAsync("disconnect", new JsonObject { ["terminateDebuggee"] = terminateDebuggee });

            // Observed whatever happens: an adapter closed before it answers faults the wait with nobody left to hear.
            _ = answer?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Already gone.
        }

        return answer;
    }

    private void OnEvent(object? sender, DapEvent dapEvent)
    {
        if (!ReferenceEquals(sender, _client)) return;

        switch (dapEvent.Name)
        {
            case "module":
                TrackDebugModule(sender, dapEvent.Body);
                break;

            case "stopped":
                lock (_stopStateGate)
                {
                    if (!ReferenceEquals(sender, _client)) return;
                    _currentThread = dapEvent.Body?["threadId"]?.GetValue<int>() ?? 0;
                    _stopReason = dapEvent.Body?["reason"]?.GetValue<string>();
                    StoppedException = null;
                    StoppedOnThrow = false;
                    AdvanceStopGeneration(paused: true);
                }
                _ = OnStoppedAsync();
                break;

            case "continued":
                lock (_stopStateGate)
                {
                    if (!ReferenceEquals(sender, _client)) return;
                    AdvanceStopGeneration(paused: false);
                }
                Resumed?.Invoke(this, EventArgs.Empty);
                break;

            // The program is up. For anything that does not exit by itself —
            // a window, a web host — this is the only word the adapter ever
            // sends to say so, and without it the interface cannot tell
            // "still starting" from "running fine".
            case "process":
                Started?.Invoke(this, EventArgs.Empty);
                break;

            // Which thread to name when breaking in. Only a "stopped" event
            // said so before, so before the first stop there was no thread to
            // name and netcoredbg refused the request outright — the one
            // moment breaking in is the only way to stop at all.
            case "thread":
                if (dapEvent.Body?["threadId"]?.GetValue<int>() is { } thread
                    && dapEvent.Body?["reason"]?.GetValue<string>() == "started"
                    && _currentThread == 0)
                {
                    _currentThread = thread;
                }
                break;

            case "exited":
                bool reportExit;
                lock (_stopStateGate)
                {
                    if (!ReferenceEquals(sender, _client)) return;
                    AdvanceStopGeneration(paused: false);
                    _sessionLifetime.Cancel();
                    reportExit = MarkExited();
                }
                if (reportExit) Exited?.Invoke(this, dapEvent.Body?["exitCode"]?.GetValue<int>() ?? 0);
                break;

            case "output":
                if (dapEvent.Body?["output"]?.GetValue<string>() is { } text)
                {
                    OutputReceived?.Invoke(this, text);

                    // DAP says an event without a category is "console".
                    if (dapEvent.Body?["category"]?.GetValue<string>() is null or "console")
                        DebugOutputReceived?.Invoke(this, text);
                }
                break;
        }
    }

    /// <summary>Passes counted so far, by file and line.</summary>
    private readonly Dictionary<(string File, int Line), int> _hits = [];

    /// <summary>
    /// Decides whether a stop is one the user should see.
    ///
    /// A breakpoint asked to wait some passes stops every time as far as the
    /// debugger is concerned — it has no hit count of its own — so the passes
    /// are counted here and the early ones resumed without telling anyone.
    /// </summary>
    private async Task OnStoppedAsync()
    {
        var stop = CaptureExecutionStop();
        if (stop is null) return;
        var generation = stop.Generation;

        try
        {
            // A Break All stops every thread and names the one it was asked on, which after an attach can be a
            // thread of the runtime's own, with no frame of the program: the panels then showed nothing.
            if (_stopReason == "pause") await SelectThreadRunningTheProgramAsync().ConfigureAwait(false);

            var frames = await GetCallStackAsync().ConfigureAwait(false);

            var frame = frames.Count > 0 ? frames[0] : new StackFrame("", null, 0);

            bool skip;
            lock (_stopStateGate)
            {
                if (!IsCurrentExecutionStop(stop)) return;
                skip = ShouldSkip(frame);
            }

            if (skip)
            {
                await ResumeAtStopAsync("continue", stop, reportResume: false, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // Read before the stop is shown, so the interface finds it when it is told.
            var exception = _stopReason == "exception" ? await ReadExceptionAsync().ConfigureAwait(false) : null;
            lock (_stopStateGate)
            {
                if (!IsCurrentExecutionStop(stop)) return;

                StoppedException = exception;
                Volatile.Write(ref _shownGeneration, generation);
                var context = new DebugStopContext(_sessionId, generation, _currentThread);
                Volatile.Write(ref _currentStopContext, context);
                frame = frame with { StopContext = context };
            }
            Paused?.Invoke(this, frame);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The session ended between stopping and asking about it.
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(this, ex);
        }
    }

    /// <summary>
    /// Whether, after a reading was refused, the next one may be sent.
    /// </summary>
    /// <param name="mayRunCodeOnce">
    /// True for the Immediate window, where a call is something the user does to the program: no reading
    /// follows one that calls something, which may have run before the refusal ("!Compute(n)" ran Compute,
    /// measured). A watch or a hover reads, and is read again at every step anyway, so it tries every reading.
    /// </param>
    /// <remarks>
    /// Never after a time-out, which netcoredbg says leaves the program in an inconsistent state: the next
    /// reading would hang the same way.
    /// </remarks>
    private static bool WorthAnotherReading(string form, JsonNode response, bool mayRunCodeOnce)
    {
        if (IsAdapterEvaluationTimeout(response)) return false;

        return !mayRunCodeOnce || !VbExpressionTranslator.Calls(form);
    }

    private static bool IsAdapterEvaluationTimeout(JsonNode response) =>
        (response["message"]?.GetValue<string>() ?? "").Contains("timed out", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The value of a local by name, as shown: Visual Basic matches names whatever their case and calls "this"
    /// Me; any other language matches exactly. Null when the frame has no such local.
    /// </summary>
    private static async Task<LocalLookup> FindLocalAsync(IDapConnection client, int frameId, string name, bool basic, CancellationToken ct)
    {
        var locals = await ReadLocalsAsync(client, frameId, ct).ConfigureAwait(false);
        var wanted = name.Trim();

        var matches = basic
            ? locals.Where(v => VbDisplay.Name(v.Name).Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList()
            : locals.Where(v => v.Name.Equals(wanted, StringComparison.Ordinal)).ToList();

        // Two locals of one name (hoisted from two loops): which one is meant cannot be told, so neither is said.
        if (matches.Count > 1) return new LocalLookup(Found: false, Ambiguous: true, null);

        if (matches.Count == 1)
            return new LocalLookup(true, false, basic ? VbDisplay.Value(matches[0].Value) : matches[0].Value);

        // "Me" in a Module, a Shared method, or a lambda capturing nothing: there is none, and the evaluator's
        // "this" would be the state machine or the closure the compiler made.
        var noMe = basic && wanted.Equals("Me", StringComparison.OrdinalIgnoreCase);

        return new LocalLookup(Found: false, Ambiguous: noMe, null);
    }

    /// <summary>What a plain name came to among the locals: found, unanswerable (ambiguous or absent Me), or not a local.</summary>
    private sealed record LocalLookup(bool Found, bool Ambiguous, string? Value);

    /// <summary>Whether an expression is one identifier, as a hover or a simple watch sends.</summary>
    private static bool IsPlainName(string expression)
    {
        var text = expression.Trim();

        return text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_') && text.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    /// <summary>The exception stopped on, as "Type: message", or null when the adapter cannot say.</summary>
    private async Task<string?> ReadExceptionAsync()
    {
        if (_client is not { } client) return null;

        // Bounded: the stop is shown after this, and an adapter that never answers must not keep it hidden.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonObject response;

        try
        {
            response = await client.SendAsync("exceptionInfo", new JsonObject
            {
                ["threadId"] = _currentThread
            }, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (response["success"]?.GetValue<bool>() != true) return null;

        // Measured on netcoredbg 3.2.0: "always" for a stop at the throw ("all"), "unhandled" for one nothing handled;
        // "userUnhandled" (DAP's word for the user-unhandled filter) is not a stop at a throw, so it keeps the generic wording.
        StoppedOnThrow = response["body"]?["breakMode"]?.GetValue<string>() == "always";

        var details = response["body"]?["details"];
        var type = details?["fullTypeName"]?.GetValue<string>() ?? response["body"]?["exceptionId"]?.GetValue<string>();
        var message = details?["message"]?.GetValue<string>();

        return type is null ? response["body"]?["description"]?.GetValue<string>()
            : message is null ? type
            : $"{type}: {message}";
    }

    /// <summary>Whether this stop is an early pass of a counted breakpoint.</summary>
    private bool ShouldSkip(StackFrame frame)
    {
        if (frame.FilePath is not { Length: > 0 } path) return false;

        var file = AsGiven(path)!;

        if (!_breakpoints.TryGetValue(file, out var breakpoints)) return false;

        var breakpoint = breakpoints.FirstOrDefault(b => b.Line == frame.Line);

        if (breakpoint?.HitCount is not { } wanted || wanted <= 1) return false;

        var key = (file, frame.Line);

        _hits[key] = _hits.TryGetValue(key, out var seen) ? seen + 1 : 1;

        return _hits[key] < wanted;
    }

    /// <summary>Waits for a named event, used to follow the protocol's order.</summary>
    private Task WaitForEventAsync(IDapConnection client, string name, CancellationToken ct)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handler(object? sender, DapEvent dapEvent)
        {
            if (dapEvent.Name != name) return;

            client.EventReceived -= Handler;
            waiter.TrySetResult();
        }

        client.EventReceived += Handler;
        ct.Register(() => waiter.TrySetCanceled(ct));

        return waiter.Task;
    }

    public void Dispose() => Stop();
}
