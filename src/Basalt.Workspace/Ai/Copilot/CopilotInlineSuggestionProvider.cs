using Basalt.Extensibility;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>Everything the provider needs from the IDE.</summary>
public sealed record CopilotProviderOptions
{
    /// <summary>Whether the user turned Copilot suggestions on. Asked on every pause, so cheap.</summary>
    public required Func<bool> IsEnabled { get; init; }

    /// <summary>The installed server program, or null when it is not installed.</summary>
    public required Func<string?> LocateServer { get; init; }

    /// <summary>Who is asking; sent to the server at start.</summary>
    public required CopilotClientInfo ClientInfo { get; init; }

    /// <summary>Starts the server; tests substitute a fake one.</summary>
    public Func<string, ICopilotTransport> StartTransport { get; init; } =
        path => new CopilotProcessTransport(path, ["--stdio"]);

    /// <summary>Opens a GitHub page in the browser, returning whether it did.</summary>
    public Func<Uri, bool> OpenInBrowser { get; init; } = _ => false;

    /// <summary>The solution folder, which helps the server's suggestions.</summary>
    public Func<string?> WorkspaceFolder { get; init; } = () => null;

    /// <summary>Whether usage data may go to GitHub. Off unless the user says so.</summary>
    public bool Telemetry { get; init; }

    /// <summary>The editor's tab width, sent with each request.</summary>
    public int TabSize { get; init; } = 4;

    /// <summary>Whether the editor indents with spaces.</summary>
    public bool InsertSpaces { get; init; } = true;

    /// <summary>
    /// How long to wait before starting a crashed server again, by number of
    /// consecutive failures; the last value repeats.
    /// </summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    /// <summary>How long a sign-in code is waited for.</summary>
    public TimeSpan SignInTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Whether a file may hold credentials; such a file is never sent. The default is the chat's rule.</summary>
    public Func<string, bool> IsSecret { get; init; } = AiInlineSuggestionProvider.IsSecret;
}

/// <summary>Where the provider stands, for a status bar item or a menu entry.</summary>
public enum CopilotProviderState
{
    /// <summary>The user has not turned it on.</summary>
    Disabled,

    /// <summary>The language server has not been downloaded.</summary>
    NotInstalled,

    /// <summary>The server is starting or its account is being checked.</summary>
    Starting,

    /// <summary>No GitHub account is signed in.</summary>
    SignedOut,

    /// <summary>An account is signed in but has no Copilot access.</summary>
    NotAuthorized,

    /// <summary>Ready: suggestions can be asked for.</summary>
    SignedIn,

    /// <summary>The server could not start or stopped; it is tried again after a delay.</summary>
    Failed
}

/// <summary>
/// Inline suggestions from GitHub Copilot, through its native language server.
///
/// The server starts the first time <see cref="IsAvailable"/> is asked while
/// Copilot is on and installed, on a worker thread, so the editor's thread
/// never waits for a process. Until the account is known the answer is false.
/// A crashed server is started again on the next request, after a delay that
/// grows with consecutive failures. Starting it is the only thing done without
/// a request: nothing here checks for updates or phones anywhere on its own.
/// </summary>
public sealed class CopilotInlineSuggestionProvider : IInlineSuggestionProvider, IDisposable
{
    private const int MaximumOpenDocuments = 16;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LocateLifetime = TimeSpan.FromSeconds(3);

    private readonly CopilotProviderOptions _options;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _documentGate = new(1, 1);
    private readonly Dictionary<string, OpenDocument> _documents = new(PathComparer);
    private readonly List<CopilotOffer> _offers = [];

    private CopilotLanguageServer? _server;
    private CopilotLanguageServer? _documentsServer;
    private Task<CopilotLanguageServer?>? _starting;
    private CopilotAuthStatus _account = CopilotAuthStatus.Unknown;
    private int _state = (int)CopilotProviderState.Disabled;
    private CopilotOffer? _lastShown;
    private CancellationTokenSource? _inFlight;
    private long _generation;
    private int _failures;
    private long _retryAtTicks;
    private (string? Path, long At)? _located;
    private bool _disposed;

    public CopilotInlineSuggestionProvider(CopilotProviderOptions options)
    {
        _options = options;
    }

    /// <summary>The state changed; raised from a worker thread.</summary>
    public event Action<CopilotProviderState>? StateChanged;

    /// <summary>The state now.</summary>
    public CopilotProviderState State => (CopilotProviderState)Volatile.Read(ref _state);

    /// <summary>Who is signed in, as far as the server has said.</summary>
    public CopilotAuthStatus Account => Volatile.Read(ref _account);

    /// <summary>
    /// A message the server wants the user to read (billing, quota); see
    /// <see cref="CopilotLanguageServer.MessageRequested"/>.
    /// </summary>
    public event Action<int, string, IReadOnlyList<string>>? MessageRequested;

    /// <summary>
    /// True only when Copilot is on, installed and signed in. Asking starts
    /// the server in the background when it is on and installed, so the first
    /// answer is false and a later one is true.
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            if (_disposed) return false;

            if (!_options.IsEnabled())
            {
                StopServer(CopilotProviderState.Disabled);
                return false;
            }

            // Whether the program is installed is found out there too: that reads the disk.
            _ = GetServerAsync();

            return State == CopilotProviderState.SignedIn;
        }
    }

    /// <summary>
    /// Starts the server now, forgetting that it was not installed or had failed, and returns the
    /// state it came to. For a user who has just installed it or asks to use it.
    /// </summary>
    public async Task<CopilotProviderState> ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed || !_options.IsEnabled()) return CopilotProviderState.Disabled;

        // Twice, because a start already under way may have looked for the program before it was installed.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            lock (_gate) _located = null;

            Interlocked.Exchange(ref _retryAtTicks, 0);

            await GetServerAsync().WaitAsync(ct).ConfigureAwait(false);

            if (State != CopilotProviderState.NotInstalled) break;
        }

        return State;
    }

    public Task<InlineSuggestion?> SuggestAsync(
        string filePath, string text, int position, CancellationToken ct = default) =>
        SuggestFirstAsync(filePath, text, position, ct);

    public async Task<IReadOnlyList<InlineSuggestion>> SuggestAlternativesAsync(
        string filePath, string text, int position, CancellationToken ct = default)
    {
        // The user asked: the server may then offer several, which the automatic trigger never does.
        var offers = await AskAsync(filePath, text, position, CopilotTriggerKind.Invoked, ct).ConfigureAwait(false);

        return [.. offers.Select(offer => offer.Suggestion)];
    }

    public void Shown(InlineSuggestion suggestion)
    {
        var offer = FindOffer(suggestion);

        if (offer is null) return;

        lock (_gate) _lastShown = offer;

        SendQuietly(server => server.DidShowCompletionAsync(offer.Item));
    }

    /// <remarks>
    /// Pass the suggestion this provider returned: the server's item is found
    /// by its text and position. A suggestion of the remainder after a partial
    /// accept is not one of ours; the last one shown is used for it.
    /// </remarks>
    public void Accepted(InlineSuggestion suggestion, int acceptedLength)
    {
        var offer = FindOffer(suggestion) ?? LastShown();

        if (offer is null) return;

        if (acceptedLength >= offer.Suggestion.Text.Length)
        {
            if (offer.Item.AcceptCommand is { } command)
                SendQuietly(server => server.ExecuteCommandAsync(command, CancellationToken.None));

            return;
        }

        // The server counts from the start of its own text, which includes what was typed
        // before the caret and may spell its line breaks differently from the editor.
        var inItem = CopilotSuggestionMapper.OriginalLength(
            offer.Item.InsertText, offer.HeadUnits + acceptedLength);

        SendQuietly(server => server.DidPartiallyAcceptAsync(offer.Item, inItem));
    }

    /// <summary>
    /// Starts a sign-in. The server is started if needed; the returned object
    /// carries the code to show.
    /// </summary>
    public async Task<CopilotSignIn> BeginSignInAsync(CancellationToken ct = default)
    {
        var server = await GetServerAsync().WaitAsync(ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("The Copilot language server is not running.");

        var challenge = await server.SignInAsync(ct).ConfigureAwait(false);

        return new CopilotSignIn(server, challenge, _options.SignInTimeout);
    }

    /// <summary>Signs the account out; the next suggestion needs a new sign-in.</summary>
    public async Task SignOutAsync(CancellationToken ct = default)
    {
        var server = await GetServerAsync().WaitAsync(ct).ConfigureAwait(false);

        if (server is not null) await server.SignOutAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Tells the server a file is closed, so it forgets the text. Safe to call for a file never sent.</summary>
    public void CloseDocument(string filePath)
    {
        SendQuietly(async server =>
        {
            await _documentGate.WaitAsync().ConfigureAwait(false);

            try
            {
                if (!_documents.Remove(filePath, out var document)) return;

                await server.DidCloseAsync(document.Uri).ConfigureAwait(false);
            }
            finally
            {
                _documentGate.Release();
            }
        });
    }

    /// <summary>Ends the server and every process it started.</summary>
    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;

        CancellationTokenSource? inFlight;

        lock (_gate)
        {
            inFlight = _inFlight;
            _inFlight = null;
        }

        inFlight?.Cancel();

        StopServer(CopilotProviderState.Disabled);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private async Task<InlineSuggestion?> SuggestFirstAsync(
        string filePath, string text, int position, CancellationToken ct)
    {
        var offers = await AskAsync(filePath, text, position, CopilotTriggerKind.Automatic, ct).ConfigureAwait(false);

        return offers.Count > 0 ? offers[0].Suggestion : null;
    }

    private Task<IReadOnlyList<CopilotOffer>> AskAsync(
        string filePath, string text, int position, CopilotTriggerKind trigger, CancellationToken ct)
    {
        // A document that has never been saved has no address to give the server.
        if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult<IReadOnlyList<CopilotOffer>>([]);

        var (linked, generation) = Supersede(ct);

        // Task.Run: whatever the caller's thread, nothing below runs on it. The token is left to the worker, which
        // tells a request that was superseded, and has nothing to report, from one its caller cancelled.
        return Task.Run(
            () => AskOnWorkerAsync(filePath, text, position, trigger, linked, generation), CancellationToken.None);
    }

    /// <summary>
    /// A new request replaces the previous one: its token is cancelled so the
    /// server is told to stop, and its answer is dropped if it arrives anyway.
    /// </summary>
    private (CancellationTokenSource Linked, long Generation) Supersede(CancellationToken ct)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        CancellationTokenSource? previous;
        long generation;

        lock (_gate)
        {
            previous = _inFlight;
            _inFlight = linked;
            generation = ++_generation;
        }

        previous?.Cancel();

        return (linked, generation);
    }

    private async Task<IReadOnlyList<CopilotOffer>> AskOnWorkerAsync(
        string filePath,
        string text,
        int caret,
        CopilotTriggerKind trigger,
        CancellationTokenSource linked,
        long generation)
    {
        var ct = linked.Token;

        try
        {
            // Before anything is started or opened: a file that may hold credentials is never sent. Asked here
            // because following the links in its path reads the disk.
            if (!_options.IsEnabled() || _options.IsSecret(filePath)) return [];

            var server = await GetServerAsync().WaitAsync(ct).ConfigureAwait(false);

            if (server is null || State != CopilotProviderState.SignedIn) return [];

            var (uri, version) = await SyncDocumentAsync(server, filePath, text, ct).ConfigureAwait(false);

            var items = await server.InlineCompletionAsync(
                    uri, version, LspPositions.ToPosition(text, caret), trigger,
                    _options.TabSize, _options.InsertSpaces, ct)
                .ConfigureAwait(false);

            // A newer request was made while this one was away: what it found is for text that is gone.
            if (!IsCurrent(generation)) return [];

            Volatile.Write(ref _failures, 0);

            return KeepOffers(text, caret, items);
        }
        catch (JsonRpcException ex) when (ex.Code is JsonRpcException.ServerCancelled or JsonRpcException.RequestCancelled)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException && (_disposed || !_options.IsEnabled()))
        {
            // Turned off while the server was thinking, which ended the server: not a failure.
            return [];
        }
        catch (OperationCanceledException) when (!IsCurrent(generation))
        {
            // Superseded rather than cancelled by the caller: nothing to report.
            return [];
        }
        finally
        {
            ReleaseRequest(linked);
        }
    }

    private bool IsCurrent(long generation)
    {
        lock (_gate) return generation == _generation && !_disposed;
    }

    private void ReleaseRequest(CancellationTokenSource linked)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_inFlight, linked)) _inFlight = null;
        }

        linked.Dispose();
    }

    private IReadOnlyList<CopilotOffer> KeepOffers(string text, int caret, IReadOnlyList<CopilotCompletionItem> items)
    {
        var offers = new List<CopilotOffer>();

        foreach (var item in items)
        {
            if (CopilotSuggestionMapper.ToOffer(text, caret, item) is { } offer) offers.Add(offer);
        }

        lock (_gate)
        {
            _offers.Clear();
            _offers.AddRange(offers);
        }

        return offers;
    }

    private CopilotOffer? FindOffer(InlineSuggestion suggestion)
    {
        lock (_gate) return _offers.FirstOrDefault(offer => offer.Suggestion == suggestion);
    }

    private CopilotOffer? LastShown()
    {
        lock (_gate) return _lastShown;
    }

    /// <summary>
    /// Brings the server's copy of a file up to date: opened the first time,
    /// then one incremental change per request that finds the text different.
    /// </summary>
    private async Task<(Uri Uri, int Version)> SyncDocumentAsync(
        CopilotLanguageServer server, string filePath, string text, CancellationToken ct)
    {
        await _documentGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // A restarted server knows none of the documents the old one did.
            if (!ReferenceEquals(_documentsServer, server))
            {
                _documents.Clear();
                _documentsServer = server;
            }

            if (!_documents.TryGetValue(filePath, out var document))
            {
                document = new OpenDocument(new Uri(Path.GetFullPath(filePath)), CopilotLanguageIds.For(filePath), text);

                await CloseOldestIfFullAsync(server).ConfigureAwait(false);
                await server.DidOpenAsync(document.Uri, document.LanguageId, document.Version, text).ConfigureAwait(false);

                _documents[filePath] = document;

                return (document.Uri, document.Version);
            }

            if (LspPositions.Diff(document.Text, text) is { } change)
            {
                document.Version++;

                await server.DidChangeAsync(document.Uri, document.Version, change).ConfigureAwait(false);

                document.Text = text;
            }

            document.LastUsed = Environment.TickCount64;

            return (document.Uri, document.Version);
        }
        finally
        {
            _documentGate.Release();
        }
    }

    private async Task CloseOldestIfFullAsync(CopilotLanguageServer server)
    {
        if (_documents.Count < MaximumOpenDocuments) return;

        var oldest = _documents.OrderBy(pair => pair.Value.LastUsed).First();

        _documents.Remove(oldest.Key);

        await server.DidCloseAsync(oldest.Value.Uri).ConfigureAwait(false);
    }

    private string? Locate()
    {
        lock (_gate)
        {
            if (_located is { } cached && Environment.TickCount64 - cached.At < LocateLifetime.TotalMilliseconds)
                return cached.Path;
        }

        var path = _options.LocateServer();

        lock (_gate) _located = (path, Environment.TickCount64);

        return path;
    }

    /// <summary>
    /// The running server, starting it when there is none and the delay after
    /// a failure has passed. Never throws: a failed start is a null answer and
    /// a state.
    /// </summary>
    private Task<CopilotLanguageServer?> GetServerAsync()
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult<CopilotLanguageServer?>(null);

            if (_server is { IsRunning: true } running) return Task.FromResult<CopilotLanguageServer?>(running);

            if (_starting is not null) return _starting;

            if (Environment.TickCount64 < Interlocked.Read(ref _retryAtTicks))
                return Task.FromResult<CopilotLanguageServer?>(null);

            _starting = Task.Run(StartAsync);

            return _starting;
        }
    }

    private async Task<CopilotLanguageServer?> StartAsync()
    {
        CopilotLanguageServer? server = null;

        try
        {
            if (Locate() is not { } path)
            {
                SetState(UnlessTurnedOff(CopilotProviderState.NotInstalled));
                return null;
            }

            SetState(CopilotProviderState.Starting);

            server = new CopilotLanguageServer(
                _options.StartTransport(path),
                _options.ClientInfo,
                _options.WorkspaceFolder(),
                _options.OpenInBrowser,
                _options.Telemetry);

            var starting = server;
            server.StatusChanged += changed => ApplyAccount(starting, changed);
            server.MessageRequested += (type, message, actions) => MessageRequested?.Invoke(type, message, actions);

            using var timeout = new CancellationTokenSource(StartTimeout);

            await server.InitializeAsync(timeout.Token).ConfigureAwait(false);

            var account = await server.CheckStatusAsync(timeout.Token).ConfigureAwait(false);
            bool isWanted;

            lock (_gate)
            {
                // It may have been turned off while the server was starting, when there was nothing to stop yet.
                isWanted = !_disposed && _options.IsEnabled();

                if (isWanted) _server = server;
            }

            if (!isWanted)
            {
                server.Dispose();
                SetState(CopilotProviderState.Disabled);

                return null;
            }

            _ = WatchForExitAsync(server);
            ApplyAccount(server, account);

            return server;
        }
        catch (Exception ex) when (ex is IOException or JsonRpcException or OperationCanceledException
                                      or System.ComponentModel.Win32Exception or InvalidOperationException
                                      or UnauthorizedAccessException)
        {
            server?.Dispose();
            RegisterFailure();

            return null;
        }
        finally
        {
            lock (_gate) _starting = null;
        }
    }

    private async Task WatchForExitAsync(CopilotLanguageServer server)
    {
        await server.Exited.ConfigureAwait(false);

        lock (_gate)
        {
            if (!ReferenceEquals(_server, server)) return;

            _server = null;
        }

        server.Dispose();

        if (!_disposed) RegisterFailure();
    }

    private void RegisterFailure()
    {
        var failures = Interlocked.Increment(ref _failures);
        var delays = _options.RestartDelays;
        var delay = delays.Count == 0 ? TimeSpan.Zero : delays[Math.Min(failures, delays.Count) - 1];

        Interlocked.Exchange(ref _retryAtTicks, Environment.TickCount64 + (long)delay.TotalMilliseconds);

        SetState(UnlessTurnedOff(CopilotProviderState.Failed));
    }

    /// <summary>How a start ended does not matter to a user who turned Copilot off while it was going on.</summary>
    private CopilotProviderState UnlessTurnedOff(CopilotProviderState state) =>
        _options.IsEnabled() ? state : CopilotProviderState.Disabled;

    /// <remarks>
    /// Only the server in use is listened to: a late word from one that was stopped would say that
    /// somebody is signed in while Copilot is off.
    /// </remarks>
    private void ApplyAccount(CopilotLanguageServer server, CopilotAuthStatus account)
    {
        var state = StateOf(account);
        CopilotProviderState previous;

        lock (_gate)
        {
            if (!ReferenceEquals(_server, server)) return;

            Volatile.Write(ref _account, account);
            previous = (CopilotProviderState)Interlocked.Exchange(ref _state, (int)state);
        }

        if (previous != state) StateChanged?.Invoke(state);
    }

    private static CopilotProviderState StateOf(CopilotAuthStatus account) =>
        account.Kind switch
        {
            CopilotAuthKind.SignedIn => CopilotProviderState.SignedIn,
            CopilotAuthKind.NotAuthorized => CopilotProviderState.NotAuthorized,
            CopilotAuthKind.SignedOut => CopilotProviderState.SignedOut,
            CopilotAuthKind.Error => CopilotProviderState.Failed,
            _ => CopilotProviderState.Starting
        };

    private void StopServer(CopilotProviderState state)
    {
        CopilotLanguageServer? server;

        lock (_gate)
        {
            server = _server;
            _server = null;
        }

        if (server is not null)
        {
            // Ending the processes takes a while, and the caller may be the interface thread. A provider
            // that is itself being disposed waits: the IDE may be about to exit.
            if (_disposed) server.Dispose();
            else _ = Task.Run(server.Dispose);
        }

        if (!_disposed || server is not null) SetState(state);
    }

    private void SetState(CopilotProviderState state)
    {
        var previous = (CopilotProviderState)Interlocked.Exchange(ref _state, (int)state);

        if (previous != state) StateChanged?.Invoke(state);
    }

    /// <summary>
    /// Sends something the server wants to know but nobody waits for (shown,
    /// accepted): on a worker thread, and a failure is not worth reporting.
    /// </summary>
    private void SendQuietly(Func<CopilotLanguageServer, Task> send)
    {
        CopilotLanguageServer? server;

        lock (_gate) server = _server;

        if (server is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await send(server).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or JsonRpcException or ObjectDisposedException
                                          or OperationCanceledException)
            {
                // The server went away or refused a note about telemetry: the user's code is unaffected.
            }
        });
    }

    private sealed class OpenDocument(Uri uri, string languageId, string text)
    {
        public Uri Uri { get; } = uri;

        public string LanguageId { get; } = languageId;

        public int Version { get; set; } = 1;

        public string Text { get; set; } = text;

        public long LastUsed { get; set; } = Environment.TickCount64;
    }
}

/// <summary>The language names Copilot's server knows files by.</summary>
internal static class CopilotLanguageIds
{
    /// <summary>The identifier for a file, by extension; plain text when unknown.</summary>
    public static string For(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".vb" => "vb",
            ".cs" => "csharp",
            ".fs" => "fsharp",
            ".cshtml" or ".razor" or ".vbhtml" or ".vbrazor" or ".vbpage" => "razor",
            ".xaml" or ".xml" or ".csproj" or ".vbproj" or ".props" or ".targets" or ".resx" => "xml",
            ".json" => "json",
            ".md" => "markdown",
            ".html" or ".htm" => "html",
            ".css" => "css",
            ".js" => "javascript",
            ".ts" => "typescript",
            ".py" => "python",
            ".sql" => "sql",
            ".sh" => "shellscript",
            ".yml" or ".yaml" => "yaml",
            _ => "plaintext"
        };
}
