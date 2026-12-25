using System.Text.Json.Nodes;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>
/// The IDE's side of a conversation with <c>copilot-language-server --stdio</c>.
///
/// Message shapes follow the server's own README
/// (github.com/github/copilot-language-server-release) and were checked
/// against the real binary for <c>initialize</c> and <c>checkStatus</c>.
/// This class speaks the protocol and nothing else: when to start the
/// server, which document is open and whether a suggestion is still wanted
/// belong to <see cref="CopilotInlineSuggestionProvider"/>.
/// </summary>
public sealed class CopilotLanguageServer : IDisposable
{
    private static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(30);

    private readonly ICopilotTransport _transport;
    private readonly CopilotClientInfo _clientInfo;
    private readonly string? _workspaceFolder;
    private readonly Func<Uri, bool> _openInBrowser;
    private readonly bool _telemetry;
    private readonly JsonRpcConnection _connection;

    private CopilotAuthStatus _status = CopilotAuthStatus.Unknown;
    private bool _disposed;

    /// <param name="transport">The running server.</param>
    /// <param name="clientInfo">Who is asking.</param>
    /// <param name="workspaceFolder">The solution folder, which improves suggestions, or null.</param>
    /// <param name="openInBrowser">
    /// Opens a page the server asks to show, returning whether it did. The
    /// server's own fallback is to start the browser itself; handing it to
    /// the IDE keeps that decision, and the list of acceptable hosts, here.
    /// </param>
    /// <param name="telemetry">Whether usage data may be sent to GitHub. Off unless the user chose otherwise.</param>
    public CopilotLanguageServer(
        ICopilotTransport transport,
        CopilotClientInfo clientInfo,
        string? workspaceFolder,
        Func<Uri, bool> openInBrowser,
        bool telemetry = false)
    {
        _transport = transport;
        _clientInfo = clientInfo;
        _workspaceFolder = workspaceFolder;
        _openInBrowser = openInBrowser;
        _telemetry = telemetry;

        _connection = new JsonRpcConnection(
            transport.ReadFromServer, transport.WriteToServer, HandleRequestAsync, HandleNotification);
    }

    /// <summary>What the server last said about the account.</summary>
    public CopilotAuthStatus Status => Volatile.Read(ref _status);

    /// <summary>Whether the process is still there.</summary>
    public bool IsRunning => !_disposed && !_transport.Exited.IsCompleted && !_connection.Completion.IsCompleted;

    /// <summary>Completes when the server's process ends or its pipe breaks.</summary>
    public Task Exited => Task.WhenAny(_transport.Exited, _connection.Completion);

    /// <summary>The account status changed (the server announced it, or a query answered).</summary>
    public event Action<CopilotAuthStatus>? StatusChanged;

    /// <summary>
    /// A message the server wants the user to read (billing, quota, an
    /// outage): its type, its text and the titles of the buttons it offered.
    /// </summary>
    public event Action<int, string, IReadOnlyList<string>>? MessageRequested;

    /// <summary>The server wrote a log line.</summary>
    public event Action<string>? LogMessage;

    /// <summary>
    /// Sends <c>initialize</c>, <c>initialized</c> and the first configuration.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        _connection.Start();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(InitializeTimeout);

        await _connection.RequestAsync("initialize", InitializeParameters(), timeout.Token).ConfigureAwait(false);
        await _connection.NotifyAsync("initialized", new JsonObject()).ConfigureAwait(false);

        await _connection.NotifyAsync(
            "workspace/didChangeConfiguration",
            new JsonObject { ["settings"] = Settings() }).ConfigureAwait(false);
    }

    /// <summary>Asks the server who is signed in.</summary>
    public async Task<CopilotAuthStatus> CheckStatusAsync(CancellationToken ct)
    {
        var reply = await _connection.RequestAsync("checkStatus", new JsonObject(), ct).ConfigureAwait(false);
        var status = ParseCheckStatus(reply as JsonObject);

        SetStatus(status);

        return status;
    }

    /// <summary>Starts the device flow; the user types <see cref="CopilotSignInChallenge.UserCode"/> on GitHub.</summary>
    public async Task<CopilotSignInChallenge> SignInAsync(CancellationToken ct)
    {
        var reply = await _connection.RequestAsync("signIn", new JsonObject(), ct).ConfigureAwait(false);

        var code = reply?["userCode"]?.GetValue<string>();
        var command = reply?["command"] as JsonObject;

        if (code is null || command is null)
            throw new JsonRpcException(0, "The language server did not start a sign-in.");

        return new CopilotSignInChallenge(code, (JsonObject)command.DeepClone());
    }

    /// <summary>
    /// Runs a command the server handed out. For sign-in it opens the browser
    /// and returns when the user has finished there.
    /// </summary>
    public Task ExecuteCommandAsync(JsonObject command, CancellationToken ct)
    {
        var parameters = new JsonObject
        {
            ["command"] = command["command"]?.GetValue<string>(),
            ["arguments"] = command["arguments"]?.DeepClone() ?? new JsonArray()
        };

        return _connection.RequestAsync("workspace/executeCommand", parameters, ct);
    }

    /// <summary>Signs the account out.</summary>
    public async Task SignOutAsync(CancellationToken ct)
    {
        await _connection.RequestAsync("signOut", new JsonObject(), ct).ConfigureAwait(false);

        SetStatus(new CopilotAuthStatus(CopilotAuthKind.SignedOut));
    }

    /// <summary>Tells the server a document is open.</summary>
    public Task DidOpenAsync(Uri uri, string languageId, int version, string text) =>
        _connection.NotifyAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject
            {
                ["uri"] = uri.AbsoluteUri,
                ["languageId"] = languageId,
                ["version"] = version,
                ["text"] = text
            }
        });

    /// <summary>Tells the server how a document changed, in one incremental edit.</summary>
    public Task DidChangeAsync(Uri uri, int version, LspTextChange change) =>
        _connection.NotifyAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri.AbsoluteUri, ["version"] = version },
            ["contentChanges"] = new JsonArray(new JsonObject
            {
                ["range"] = RangeJson(change.Range),
                ["text"] = change.Text
            })
        });

    /// <summary>Tells the server a document is closed.</summary>
    public Task DidCloseAsync(Uri uri) =>
        _connection.NotifyAsync("textDocument/didClose", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri.AbsoluteUri }
        });

    /// <summary>
    /// Asks for what to write at a position. The server keeps only the newest
    /// request, so an older one fails with <see cref="JsonRpcException.ServerCancelled"/>.
    /// </summary>
    public async Task<IReadOnlyList<CopilotCompletionItem>> InlineCompletionAsync(
        Uri uri,
        int version,
        LspPosition position,
        CopilotTriggerKind trigger,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct)
    {
        var parameters = new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri.AbsoluteUri, ["version"] = version },
            ["position"] = PositionJson(position),
            ["context"] = new JsonObject { ["triggerKind"] = (int)trigger },
            ["formattingOptions"] = new JsonObject { ["tabSize"] = tabSize, ["insertSpaces"] = insertSpaces }
        };

        var reply = await _connection.RequestAsync("textDocument/inlineCompletion", parameters, ct)
            .ConfigureAwait(false);

        return ParseItems(reply);
    }

    /// <summary>Reports that a suggestion was drawn.</summary>
    public Task DidShowCompletionAsync(CopilotCompletionItem item) =>
        _connection.NotifyAsync("textDocument/didShowCompletion", new JsonObject
        {
            ["item"] = item.Raw.DeepClone()
        });

    /// <summary>Reports that part of a suggestion was taken; the length counts from the start of its text.</summary>
    public Task DidPartiallyAcceptAsync(CopilotCompletionItem item, int acceptedLength) =>
        _connection.NotifyAsync("textDocument/didPartiallyAcceptCompletion", new JsonObject
        {
            ["item"] = item.Raw.DeepClone(),
            ["acceptedLength"] = acceptedLength
        });

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _connection.Dispose();

        // Ends the process and everything it started: the server may spawn helpers of its own.
        _transport.Dispose();
    }

    internal static IReadOnlyList<CopilotCompletionItem> ParseItems(JsonNode? reply)
    {
        // The protocol allows a bare array; the Copilot server sends { items: [...] }.
        var array = reply is JsonArray bare ? bare : reply?["items"] as JsonArray;

        if (array is null) return [];

        var items = new List<CopilotCompletionItem>();

        foreach (var node in array)
        {
            if (node is not JsonObject raw || raw["insertText"] is not JsonValue text) continue;

            items.Add(new CopilotCompletionItem(
                text.GetValue<string>(), ParseRange(raw["range"] as JsonObject), raw));
        }

        return items;
    }

    internal static CopilotAuthStatus ParseCheckStatus(JsonObject? reply)
    {
        var status = reply?["status"]?.GetValue<string>();
        var user = reply?["user"]?.GetValue<string>();

        var kind = status switch
        {
            "OK" or "MaybeOK" or "AlreadySignedIn" => CopilotAuthKind.SignedIn,
            "NotSignedIn" or "PromptUserDeviceFlow" => CopilotAuthKind.SignedOut,
            "NotAuthorized" => CopilotAuthKind.NotAuthorized,
            _ => CopilotAuthKind.Error
        };

        return new CopilotAuthStatus(kind, user, status);
    }

    private JsonObject InitializeParameters()
    {
        var parameters = new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["clientInfo"] = new JsonObject { ["name"] = _clientInfo.EditorName, ["version"] = _clientInfo.EditorVersion },
            ["rootUri"] = null,
            ["capabilities"] = new JsonObject
            {
                ["workspace"] = new JsonObject { ["workspaceFolders"] = true, ["configuration"] = true },
                ["window"] = new JsonObject { ["showDocument"] = new JsonObject { ["support"] = true } },
                ["general"] = new JsonObject { ["positionEncodings"] = new JsonArray("utf-16") }
            },
            ["initializationOptions"] = new JsonObject
            {
                ["editorInfo"] = new JsonObject
                {
                    ["name"] = _clientInfo.EditorName,
                    ["version"] = _clientInfo.EditorVersion
                },
                ["editorPluginInfo"] = new JsonObject
                {
                    ["name"] = _clientInfo.PluginName,
                    ["version"] = _clientInfo.PluginVersion
                }
            }
        };

        if (WorkspaceFoldersJson() is { } folders) parameters["workspaceFolders"] = folders;

        return parameters;
    }

    private JsonArray? WorkspaceFoldersJson()
    {
        if (_workspaceFolder is not { Length: > 0 } folder) return null;

        var uri = new Uri(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);

        return new JsonArray(new JsonObject
        {
            ["uri"] = uri.AbsoluteUri.TrimEnd('/'),
            ["name"] = Path.GetFileName(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar))
        });
    }

    /// <summary>
    /// The configuration the server asks for and is sent. Telemetry is "off"
    /// unless allowed: the setting is the server's own, documented in its README.
    /// </summary>
    private JsonObject Settings() => new()
    {
        ["telemetry"] = new JsonObject { ["telemetryLevel"] = _telemetry ? "all" : "off" }
    };

    private Task<JsonNode?> HandleRequestAsync(string method, JsonNode? parameters, CancellationToken ct) =>
        Task.FromResult(HandleRequest(method, parameters));

    private JsonNode? HandleRequest(string method, JsonNode? parameters)
    {
        switch (method)
        {
            case "window/showDocument":
                return ShowDocument(parameters);

            case "window/showMessageRequest":
                RaiseMessageRequested(parameters);
                return null;

            case "workspace/configuration":
                return ConfigurationFor(parameters);

            case "workspace/workspaceFolders":
                return WorkspaceFoldersJson();

            // Registration and progress requests change nothing this client does; refusing them
            // would make some servers log an error on every start.
            case "client/registerCapability":
            case "client/unregisterCapability":
            case "window/workDoneProgress/create":
                return null;

            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
        }
    }

    private void HandleNotification(string method, JsonNode? parameters)
    {
        switch (method)
        {
            case "didChangeStatus":
                SetStatus(StatusFromNotification(parameters as JsonObject));
                break;

            case "window/logMessage":
            case "window/showMessage":
                LogMessage?.Invoke(parameters?["message"]?.GetValue<string>() ?? "");
                break;
        }
    }

    /// <summary>
    /// The server announces its state as <c>kind</c>: Normal means signed in
    /// and working; Error means not authorised; the rest are passing trouble
    /// that leave the account as it was.
    /// </summary>
    private CopilotAuthStatus StatusFromNotification(JsonObject? notification)
    {
        var kind = notification?["kind"]?.GetValue<string>();
        var message = notification?["message"]?.GetValue<string>();
        var current = Status;

        return kind switch
        {
            "Normal" => current with { Kind = CopilotAuthKind.SignedIn, Message = message },
            "Error" => new CopilotAuthStatus(CopilotAuthKind.SignedOut, null, message),
            _ => current with { Message = message }
        };
    }

    private JsonNode ShowDocument(JsonNode? parameters)
    {
        var text = parameters?["uri"]?.GetValue<string>();
        var external = parameters?["external"]?.GetValue<bool>() ?? false;

        var allowed = external
                      && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                      && IsGitHubPage(uri)
                      && _openInBrowser(uri);

        return new JsonObject { ["success"] = allowed };
    }

    /// <summary>
    /// A page the server may open: HTTPS on github.com or a subdomain of it.
    /// The server also opens the sign-in page this way; an address it was
    /// talked into opening for any other site is refused.
    /// </summary>
    internal static bool IsGitHubPage(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase));

    private void RaiseMessageRequested(JsonNode? parameters)
    {
        var titles = (parameters?["actions"] as JsonArray)?
            .Select(action => action?["title"]?.GetValue<string>() ?? "")
            .ToList() ?? [];

        MessageRequested?.Invoke(
            parameters?["type"]?.GetValue<int>() ?? 0,
            parameters?["message"]?.GetValue<string>() ?? "",
            titles);
    }

    private JsonNode ConfigurationFor(JsonNode? parameters)
    {
        var settings = Settings();
        var answers = new JsonArray();

        foreach (var item in parameters?["items"] as JsonArray ?? [])
        {
            var section = item?["section"]?.GetValue<string>();

            // A section the client has no value for is null, which is what the protocol says to answer.
            answers.Add(section is not null && settings[section] is { } value ? value.DeepClone() : null);
        }

        return answers;
    }

    private void SetStatus(CopilotAuthStatus status)
    {
        var previous = Interlocked.Exchange(ref _status, status);

        if (!Equals(previous, status)) StatusChanged?.Invoke(status);
    }

    private static LspRange? ParseRange(JsonObject? range)
    {
        if (range?["start"] is not JsonObject start || range["end"] is not JsonObject end) return null;

        return new LspRange(ParsePosition(start), ParsePosition(end));
    }

    private static LspPosition ParsePosition(JsonObject position) =>
        new(position["line"]?.GetValue<int>() ?? 0, position["character"]?.GetValue<int>() ?? 0);

    private static JsonObject PositionJson(LspPosition position) =>
        new() { ["line"] = position.Line, ["character"] = position.Character };

    private static JsonObject RangeJson(LspRange range) =>
        new() { ["start"] = PositionJson(range.Start), ["end"] = PositionJson(range.End) };
}
