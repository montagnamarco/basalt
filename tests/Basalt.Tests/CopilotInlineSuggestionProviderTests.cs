using System.Text.Json.Nodes;
using Basalt.Extensibility;
using Basalt.Workspace.Ai;
using Basalt.Workspace.Ai.Copilot;

namespace Basalt.Tests;

/// <summary>
/// The Copilot provider as the editor sees it: when it is available, what it
/// does with the server's answers, and what it does when the server misbehaves.
/// </summary>
public sealed class CopilotInlineSuggestionProviderTests : IDisposable
{
    private readonly List<FakeCopilotTransport> _transports = [];
    private readonly List<FakeCopilotServer> _servers = [];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "basalt-copilot-" + Guid.NewGuid().ToString("N"));
    private readonly CopilotInlineSuggestionProvider _provider;

    public CopilotInlineSuggestionProviderTests()
    {
        Directory.CreateDirectory(_folder);
        _provider = Provider();
    }

    public void Dispose()
    {
        _provider.Dispose();

        foreach (var server in _servers) server.Dispose();

        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // Left in the temp folder.
        }
    }

    private bool Enabled { get; set; } = true;

    private string? ServerPath { get; set; } = "/fake/copilot-language-server";

    private string Status { get; set; } = "OK";

    private Action<FakeCopilotServer>? Configure { get; set; }

    /// <summary>When set, starting the transport waits for it: a start that takes as long as it likes.</summary>
    private TaskCompletionSource? StartGate { get; set; }

    private int StartsEntered;

    private int SecretAskedOnThread;

    private CopilotInlineSuggestionProvider Provider(TimeSpan[]? delays = null) =>
        new(new CopilotProviderOptions
        {
            IsEnabled = () => Enabled,
            LocateServer = () => ServerPath,
            ClientInfo = CopilotClientInfo.ForBasalt("1.0"),
            RestartDelays = delays ?? [TimeSpan.Zero],
            IsSecret = path =>
            {
                SecretAskedOnThread = Environment.CurrentManagedThreadId;
                return AiInlineSuggestionProvider.IsSecret(path);
            },
            StartTransport = _ =>
            {
                Interlocked.Increment(ref StartsEntered);
                StartGate?.Task.Wait();

                var transport = new FakeCopilotTransport();
                var server = FakeCopilotServer.Standard(transport, Status);

                Configure?.Invoke(server);

                lock (_transports)
                {
                    _transports.Add(transport);
                    _servers.Add(server);
                }

                return transport;
            }
        });

    private async Task<FakeCopilotServer> ReadyAsync(CopilotInlineSuggestionProvider? provider = null)
    {
        provider ??= _provider;

        for (var attempt = 0; attempt < 200 && !provider.IsAvailable; attempt++) await Task.Delay(25);

        Assert.True(provider.IsAvailable, "The provider never became available.");

        return _servers[^1];
    }

    private string Document(string name = "Form1.vb") => Path.Combine(_folder, name);

    private static JsonObject Item(string insertText, int line, int start, int end, string id = "id-1") =>
        new()
        {
            ["insertText"] = insertText,
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
                ["end"] = new JsonObject { ["line"] = line, ["character"] = end }
            },
            ["command"] = new JsonObject
            {
                ["command"] = "github.copilot.didAcceptCompletionItem",
                ["arguments"] = new JsonArray(id)
            }
        };

    private static void Answer(FakeCopilotServer server, params JsonObject[] items) =>
        // Cloned per request: a JSON node can have only one parent, and the handler runs once per request.
        server.Handlers["textDocument/inlineCompletion"] =
            _ => new JsonObject { ["items"] = new JsonArray([.. items.Select(item => item.DeepClone())]) };

    private static async Task<JsonNode?> ReceivedAsync(FakeCopilotServer server, string method, int index = 0)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var all = server.ParamsOf(method).ToList();

            if (all.Count > index) return all[index];

            await Task.Delay(25);
        }

        throw new TimeoutException($"{method} never arrived.");
    }

    // ------------------------------------------------------------------
    // Availability
    // ------------------------------------------------------------------
    [Fact]
    public async Task NothingStartsWhileItIsSwitchedOffOrNotInstalled()
    {
        Enabled = false;

        Assert.False(_provider.IsAvailable);
        Assert.Equal(CopilotProviderState.Disabled, _provider.State);

        Enabled = true;
        ServerPath = null;

        Assert.False(_provider.IsAvailable);
        await UntilStateAsync(CopilotProviderState.NotInstalled);

        await Task.Delay(100);

        Assert.Empty(_transports);
    }

    [Fact]
    public async Task ItBecomesAvailableOnlyOnceTheAccountIsSignedIn()
    {
        Status = "NotSignedIn";

        Assert.False(_provider.IsAvailable);

        for (var attempt = 0; attempt < 200 && _provider.State != CopilotProviderState.SignedOut; attempt++)
            await Task.Delay(25);

        Assert.Equal(CopilotProviderState.SignedOut, _provider.State);
        Assert.False(_provider.IsAvailable);
        Assert.Empty(await _provider.SuggestAlternativesAsync(Document(), "Dim x", 5));
    }

    [Fact]
    public async Task AnAccountWithoutCopilotIsNotAvailable()
    {
        Status = "NotAuthorized";

        _ = _provider.IsAvailable;

        for (var attempt = 0; attempt < 200 && _provider.State != CopilotProviderState.NotAuthorized; attempt++)
            await Task.Delay(25);

        Assert.Equal(CopilotProviderState.NotAuthorized, _provider.State);
        Assert.False(_provider.IsAvailable);
    }

    [Fact]
    public async Task AskingIfItIsAvailableNeverWaitsForTheServerToStart()
    {
        StartGate = new TaskCompletionSource();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // The start is blocked until the test lets it go: a caller that waited for it would wait forever.
        for (var asked = 0; asked < 5; asked++) Assert.False(_provider.IsAvailable);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));

        for (var attempt = 0; attempt < 200 && Volatile.Read(ref StartsEntered) == 0; attempt++) await Task.Delay(10);

        Assert.Equal(1, Volatile.Read(ref StartsEntered));
        Assert.Equal(CopilotProviderState.Starting, _provider.State);

        StartGate.SetResult();

        await ReadyAsync();

        Assert.Single(_transports);
    }

    [Fact]
    public async Task TheServerIsStartedOnceHoweverOftenAvailabilityIsAsked()
    {
        for (var asked = 0; asked < 50; asked++) _ = _provider.IsAvailable;

        await ReadyAsync();

        Assert.Single(_transports);
    }

    // ------------------------------------------------------------------
    // Mapping what the server says to what the editor can show
    // ------------------------------------------------------------------
    [Fact]
    public async Task TheTextTheServerRepeatsFromBeforeTheCaretIsNotInsertedTwice()
    {
        var server = await ReadyAsync();
        Answer(server, Item("Public Sub Main()", 0, 0, 2));

        // "Pu|" typed: the item replaces "Pu" with the whole line.
        var suggestion = await _provider.SuggestAsync(Document(), "Pu", 2);

        Assert.Equal(new InlineSuggestion("blic Sub Main()", 2), suggestion);
    }

    [Fact]
    public async Task AClosingBracketTheEditorAlreadyHoldsIsKept()
    {
        var server = await ReadyAsync();

        // "Foo(|)" with the range covering the ")" after the caret: the item rewrites it, the result is an insertion.
        Answer(server, Item("Foo(a, b)", 0, 0, 5));

        var suggestion = await _provider.SuggestAsync(Document(), "Foo()", 4);

        Assert.Equal(new InlineSuggestion("a, b", 4), suggestion);
    }

    [Fact]
    public async Task AnItemThatWouldDeleteWhatIsThereIsRejected()
    {
        var server = await ReadyAsync();

        // The range covers " x = 1" after the caret but the new text does not end with it.
        Answer(server, Item("Dim y = 2", 0, 0, 9));

        Assert.Null(await _provider.SuggestAsync(Document(), "Dim x = 1", 3));
    }

    [Fact]
    public async Task AnItemThatRewritesWhatWasTypedIsRejected()
    {
        var server = await ReadyAsync();

        // The user typed "Dm"; the item starts with "Dim", which is not an insertion at the caret.
        Answer(server, Item("Dim x", 0, 0, 2));

        Assert.Null(await _provider.SuggestAsync(Document(), "Dm", 2));
    }

    [Fact]
    public async Task AnItemWhoseRangeStartsOnAnotherLineIsRejected()
    {
        var server = await ReadyAsync();

        Answer(server, Item("End Sub", 0, 0, 0));

        // The caret is on line 1; the range starts on line 0.
        Assert.Null(await _provider.SuggestAsync(Document(), "Sub A()\r\n    ", 13));
    }

    [Fact]
    public async Task AnItemThatOnlyRepeatsWhatIsAlreadyThereIsRejected()
    {
        var server = await ReadyAsync();

        Answer(server, Item("Dim", 0, 0, 3));

        Assert.Null(await _provider.SuggestAsync(Document(), "Dim", 3));
    }

    [Fact]
    public async Task TheRangeIsReadInTheUtf16UnitsOfTheTextAfterCrLfAndEmoji()
    {
        var server = await ReadyAsync();
        var text = "' \U0001F600\r\nDim a|";

        // Line 1, column 5 is the caret; "Dim a" starts at column 0.
        var caret = text.IndexOf('|');
        text = text.Replace("|", "");

        Answer(server, Item("Dim answer = 42", 1, 0, 5));

        var suggestion = await _provider.SuggestAsync(Document(), text, caret);

        Assert.Equal(new InlineSuggestion("nswer = 42", caret), suggestion);

        var request = (await ReceivedAsync(server, "textDocument/inlineCompletion"))!;

        Assert.Equal(1, request["position"]!["line"]!.GetValue<int>());
        Assert.Equal(5, request["position"]!["character"]!.GetValue<int>());
    }

    [Fact]
    public async Task ALineBreakInTheItemIsOneNewlineForTheEditor()
    {
        var server = await ReadyAsync();

        Answer(server, Item("If x Then\r\n    y = 1\r\nEnd If", 0, 0, 0));

        var suggestion = await _provider.SuggestAsync(Document(), "", 0);

        Assert.Equal("If x Then\n    y = 1\nEnd If", suggestion!.Text);
    }

    // ------------------------------------------------------------------
    // Documents and requests
    // ------------------------------------------------------------------
    [Fact]
    public async Task TheDocumentIsOpenedThenChangedIncrementallyWithGrowingVersions()
    {
        var server = await ReadyAsync();
        Answer(server);

        await _provider.SuggestAsync(Document(), "Dim x", 5);
        await _provider.SuggestAsync(Document(), "Dim x", 5);
        await _provider.SuggestAsync(Document(), "Dim xy", 6);

        var open = (await ReceivedAsync(server, "textDocument/didOpen"))!["textDocument"]!;
        var change = (await ReceivedAsync(server, "textDocument/didChange"))!;

        Assert.Equal(1, open["version"]!.GetValue<int>());
        Assert.Equal("vb", open["languageId"]!.GetValue<string>());
        Assert.Equal("Dim x", open["text"]!.GetValue<string>());
        Assert.Equal(2, change["textDocument"]!["version"]!.GetValue<int>());
        Assert.Equal("y", change["contentChanges"]![0]!["text"]!.GetValue<string>());

        // The second, identical, request changed nothing and sent nothing.
        Assert.Single(server.ParamsOf("textDocument/didOpen"));
        Assert.Single(server.ParamsOf("textDocument/didChange"));

        var requests = server.ParamsOf("textDocument/inlineCompletion").ToList();

        Assert.Equal([1, 1, 2], requests.Select(r => r!["textDocument"]!["version"]!.GetValue<int>()));
    }

    [Fact]
    public async Task OnlyAnInvokedRequestAsksForAlternatives()
    {
        var server = await ReadyAsync();

        Answer(server, Item("alpha", 0, 0, 0, "a"), Item("beta", 0, 0, 0, "b"));

        var automatic = await _provider.SuggestAsync(Document(), "", 0);
        var alternatives = await _provider.SuggestAlternativesAsync(Document(), "", 0);

        Assert.Equal("alpha", automatic!.Text);
        Assert.Equal(["alpha", "beta"], alternatives.Select(s => s.Text));

        var triggers = server.ParamsOf("textDocument/inlineCompletion")
            .Select(p => p!["context"]!["triggerKind"]!.GetValue<int>())
            .ToList();

        Assert.Equal([2, 1], triggers);
    }

    [Fact]
    public async Task AnAnswerForTextThatHasSinceChangedIsDropped()
    {
        var server = await ReadyAsync();
        var gate = new TaskCompletionSource();

        server.Gates["textDocument/inlineCompletion"] = gate;
        server.Handlers["textDocument/inlineCompletion"] = request =>
            new JsonObject
            {
                ["items"] = new JsonArray(request!["textDocument"]!["version"]!.GetValue<int>() == 1
                    ? Item("stale", 0, 1, 1, "old")
                    : Item("fresh", 0, 2, 2, "new"))
            };

        var first = _provider.SuggestAsync(Document(), "a", 1);

        await ReceivedAsync(server, "textDocument/inlineCompletion");

        // The user typed on; the newer request is answered at once, the older one only afterwards.
        var second = await _provider.SuggestAsync(Document(), "ab", 2);

        gate.SetResult();

        Assert.Equal("fresh", second!.Text);

        var stale = await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(stale);
    }

    [Fact]
    public async Task ASupersededRequestIsCancelledAtTheServer()
    {
        var server = await ReadyAsync();
        var gate = new TaskCompletionSource();

        server.Gates["textDocument/inlineCompletion"] = gate;

        var first = _provider.SuggestAsync(Document(), "a", 1);

        await ReceivedAsync(server, "textDocument/inlineCompletion");

        _ = _provider.SuggestAsync(Document(), "ab", 2);

        var cancel = await ReceivedAsync(server, "$/cancelRequest");

        Assert.NotNull(cancel);

        gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TheServersCancelledReplyIsNotAnError()
    {
        var server = await ReadyAsync();

        server.Handlers["textDocument/inlineCompletion"] =
            _ => throw new JsonRpcException(JsonRpcException.ServerCancelled, "replaced");

        Assert.Null(await _provider.SuggestAsync(Document(), "a", 1));
    }

    [Fact]
    public async Task TheCallersCancellationReachesTheCaller()
    {
        var server = await ReadyAsync();

        server.Gates["textDocument/inlineCompletion"] = new TaskCompletionSource();

        using var cancellation = new CancellationTokenSource();

        var request = _provider.SuggestAsync(Document(), "a", 1, cancellation.Token);

        await ReceivedAsync(server, "textDocument/inlineCompletion");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    // ------------------------------------------------------------------
    // Files that must never leave the machine
    // ------------------------------------------------------------------
    [Theory]
    [InlineData("appsettings.Production.json")]
    [InlineData("id_rsa")]
    [InlineData("server.pem")]
    [InlineData("secrets.json")]
    public async Task ASecretFileIsNeverOpenedOnTheServer(string name)
    {
        var server = await ReadyAsync();

        Answer(server, Item("leak", 0, 0, 0));

        Assert.Null(await _provider.SuggestAsync(Document(name), "password=hunter2", 16));
        Assert.Empty(await _provider.SuggestAlternativesAsync(Document(name), "password=hunter2", 16));

        await Task.Delay(100);

        Assert.Empty(server.ParamsOf("textDocument/didOpen"));
        Assert.Empty(server.ParamsOf("textDocument/inlineCompletion"));
    }

    [Fact]
    public async Task ASecretFileDoesNotEvenStartTheServer()
    {
        using var provider = Provider();

        Assert.Null(await provider.SuggestAsync(Document("secrets.json"), "x", 1));

        await Task.Delay(100);

        Assert.Empty(_transports);
    }

    // ------------------------------------------------------------------
    // Reporting back to the server
    // ------------------------------------------------------------------
    [Fact]
    public async Task ShownIsReportedWithTheServersOwnItem()
    {
        var server = await ReadyAsync();

        Answer(server, Item("Main()", 0, 0, 0, "token-7"));

        var suggestion = (await _provider.SuggestAsync(Document(), "", 0))!;

        _provider.Shown(suggestion);

        var shown = (await ReceivedAsync(server, "textDocument/didShowCompletion"))!;

        Assert.Equal("token-7", shown["item"]!["command"]!["arguments"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task AcceptingAllRunsTheItemsCommand()
    {
        var server = await ReadyAsync();

        Answer(server, Item("Main()", 0, 0, 0, "token-8"));

        var suggestion = (await _provider.SuggestAsync(Document(), "", 0))!;

        _provider.Accepted(suggestion, suggestion.Text.Length);

        var executed = (await ReceivedAsync(server, "workspace/executeCommand"))!;

        Assert.Equal("github.copilot.didAcceptCompletionItem", executed["command"]!.GetValue<string>());
        Assert.Equal("token-8", executed["arguments"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task AcceptingPartCountsFromTheStartOfTheServersText()
    {
        var server = await ReadyAsync();

        // "Pu" was typed before the caret; the item's text starts with it, so taking "blic" is 2 + 4 = 6 of the item.
        Answer(server, Item("Public Sub", 0, 0, 2, "token-9"));

        var suggestion = (await _provider.SuggestAsync(Document(), "Pu", 2))!;

        _provider.Accepted(suggestion, 4);

        var partial = (await ReceivedAsync(server, "textDocument/didPartiallyAcceptCompletion"))!;

        Assert.Equal(6, partial["acceptedLength"]!.GetValue<int>());
        Assert.Equal("token-9", partial["item"]!["command"]!["arguments"]![0]!.GetValue<string>());
        Assert.Empty(server.ParamsOf("workspace/executeCommand"));
    }

    [Fact]
    public async Task APartialAcceptCountsALineBreakAsTheServerSpelledIt()
    {
        var server = await ReadyAsync();

        Answer(server, Item("a\r\nbc", 0, 0, 0));

        var suggestion = (await _provider.SuggestAsync(Document(), "", 0))!;

        // The editor holds "a\nbc"; "a\nb" is three characters there and four in the item.
        _provider.Accepted(suggestion, 3);

        var partial = (await ReceivedAsync(server, "textDocument/didPartiallyAcceptCompletion"))!;

        Assert.Equal(4, partial["acceptedLength"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------
    // Signing in
    // ------------------------------------------------------------------
    private static void OfferDeviceFlow(FakeCopilotServer server, Func<JsonNode?, JsonNode?>? onFinish = null)
    {
        server.Handlers["signIn"] = _ => new JsonObject
        {
            ["userCode"] = "ABCD-EFGH",
            ["command"] = new JsonObject
            {
                ["command"] = "github.copilot.finishDeviceFlow",
                ["arguments"] = new JsonArray(),
                ["title"] = "Sign in"
            }
        };

        server.Handlers["workspace/executeCommand"] = onFinish ?? (_ => null);
    }

    [Fact]
    public async Task SigningInShowsTheCodeThenOpensGitHubWhenTheUserIsReady()
    {
        Status = "NotSignedIn";
        Configure = server => OfferDeviceFlow(server, _ =>
        {
            // The user finishes in the browser; the server announces it and the command returns.
            server.Notify("didChangeStatus", new JsonObject { ["kind"] = "Normal", ["message"] = "" });
            return null;
        });

        _ = _provider.IsAvailable;

        for (var attempt = 0; attempt < 200 && _provider.State != CopilotProviderState.SignedOut; attempt++)
            await Task.Delay(25);

        using var signIn = await _provider.BeginSignInAsync();

        Assert.Equal("ABCD-EFGH", signIn.UserCode);
        Assert.Equal("https://github.com/login/device", signIn.VerificationUri.ToString());

        // Nothing has been asked of the browser or the server's command until the user chooses to go on.
        await Task.Delay(100);
        Assert.Empty(_servers[0].ParamsOf("workspace/executeCommand"));
        Assert.False(signIn.Completion.IsCompleted);

        signIn.Continue();
        signIn.Continue();

        var account = await signIn.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(account.IsSignedIn);
        Assert.Single(_servers[0].ParamsOf("workspace/executeCommand"));

        for (var attempt = 0; attempt < 200 && _provider.State != CopilotProviderState.SignedIn; attempt++)
            await Task.Delay(25);

        Assert.True(_provider.IsAvailable);
    }

    [Fact]
    public async Task ASignInTheUserGivesUpIsCancelledAndSaysSo()
    {
        Status = "NotSignedIn";

        var neverFinishes = new TaskCompletionSource();

        Configure = server =>
        {
            OfferDeviceFlow(server);
            server.Gates["workspace/executeCommand"] = neverFinishes;
        };

        _ = _provider.IsAvailable;

        using var signIn = await WaitThenBeginAsync();

        signIn.Continue();

        await ReceivedAsync(_servers[0], "workspace/executeCommand");

        signIn.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn.Completion);

        // The server was told to stop waiting for the browser.
        await ReceivedAsync(_servers[0], "$/cancelRequest");

        neverFinishes.SetResult();
    }

    [Fact]
    public async Task ACodeNobodyEntersExpires()
    {
        using var shortLived = new CopilotInlineSuggestionProvider(new CopilotProviderOptions
        {
            IsEnabled = () => true,
            LocateServer = () => "/fake",
            ClientInfo = CopilotClientInfo.ForBasalt("1.0"),
            SignInTimeout = TimeSpan.FromMilliseconds(200),
            StartTransport = _ =>
            {
                var transport = new FakeCopilotTransport();
                var server = FakeCopilotServer.Standard(transport, "NotSignedIn");

                OfferDeviceFlow(server);
                server.Gates["workspace/executeCommand"] = new TaskCompletionSource();

                _servers.Add(server);

                return transport;
            }
        });

        _ = shortLived.IsAvailable;

        for (var attempt = 0; attempt < 200 && shortLived.State != CopilotProviderState.SignedOut; attempt++)
            await Task.Delay(25);

        using var signIn = await shortLived.BeginSignInAsync();

        signIn.Continue();

        await Assert.ThrowsAsync<TimeoutException>(() => signIn.Completion);
    }

    [Fact]
    public async Task SigningOutReturnsTheProviderToSignedOut()
    {
        var server = await ReadyAsync();

        await _provider.SignOutAsync();

        await ReceivedAsync(server, "signOut");

        Assert.Equal(CopilotProviderState.SignedOut, _provider.State);
        Assert.False(_provider.IsAvailable);
    }

    private async Task<CopilotSignIn> WaitThenBeginAsync()
    {
        for (var attempt = 0; attempt < 200 && _provider.State != CopilotProviderState.SignedOut; attempt++)
            await Task.Delay(25);

        return await _provider.BeginSignInAsync();
    }

    // ------------------------------------------------------------------
    // Crashes and shutdown
    // ------------------------------------------------------------------
    [Fact]
    public async Task ACrashedServerIsStartedAgainAndTheDocumentsAreSentAgain()
    {
        var server = await ReadyAsync();

        Answer(server, Item("x", 0, 0, 0));

        await _provider.SuggestAsync(Document(), "a", 1);

        _transports[0].Crash();

        for (var attempt = 0; attempt < 200 && _transports.Count < 2; attempt++)
        {
            _ = _provider.IsAvailable;
            await Task.Delay(25);
        }

        Assert.Equal(2, _transports.Count);

        var second = await ReadyAsync();

        Answer(second, Item("y", 0, 1, 1));

        Assert.Equal("y", (await _provider.SuggestAsync(Document(), "a", 1))!.Text);
        Assert.Single(second.ParamsOf("textDocument/didOpen"));
    }

    [Fact]
    public async Task ARestartWaitsForTheBackoffAfterACrash()
    {
        using var slow = Provider([TimeSpan.FromMinutes(10)]);

        await ReadyAsync(slow);

        _transports[0].Crash();

        for (var attempt = 0; attempt < 200 && slow.State != CopilotProviderState.Failed; attempt++)
            await Task.Delay(25);

        Assert.Equal(CopilotProviderState.Failed, slow.State);

        for (var asked = 0; asked < 20; asked++)
        {
            Assert.False(slow.IsAvailable);
            await Task.Delay(10);
        }

        Assert.Single(_transports);
    }

    [Fact]
    public async Task DisposingEndsTheServerProcess()
    {
        await ReadyAsync();

        _provider.Dispose();

        Assert.True(_transports[0].Disposed);
        Assert.False(_provider.IsAvailable);
    }

    [Fact]
    public async Task SwitchingItOffStopsTheServer()
    {
        await ReadyAsync();

        Enabled = false;

        Assert.False(_provider.IsAvailable);

        // Off the caller's thread, which is the interface's.
        for (var attempt = 0; attempt < 200 && !_transports[0].Disposed; attempt++) await Task.Delay(25);

        Assert.True(_transports[0].Disposed);
    }

    [Fact]
    public async Task AServerThatWasStartingWhenItWasSwitchedOffIsNotKept()
    {
        StartGate = new TaskCompletionSource();
        _ = _provider.IsAvailable;
        for (var attempt = 0; attempt < 200 && Volatile.Read(ref StartsEntered) == 0; attempt++) await Task.Delay(10);

        Enabled = false;
        Assert.False(_provider.IsAvailable);
        StartGate.SetResult();

        for (var attempt = 0; attempt < 200 && !(_transports.Count == 1 && _transports[0].Disposed); attempt++)
            await Task.Delay(25);

        Assert.True(Assert.Single(_transports).Disposed);
        await UntilStateAsync(CopilotProviderState.Disabled);
    }

    [Fact]
    public async Task AStartThatFailsAfterItWasSwitchedOffIsNotReported()
    {
        StartGate = new TaskCompletionSource();
        Configure = _ => throw new IOException("It would not start.");
        var states = new List<CopilotProviderState>();
        _provider.StateChanged += state => { lock (states) states.Add(state); };
        var connecting = _provider.ConnectAsync();
        for (var attempt = 0; attempt < 200 && Volatile.Read(ref StartsEntered) == 0; attempt++) await Task.Delay(10);

        Enabled = false;
        Assert.False(_provider.IsAvailable);
        StartGate.SetResult();
        await connecting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CopilotProviderState.Disabled, _provider.State);
        lock (states) Assert.DoesNotContain(CopilotProviderState.Failed, states);
    }

    [Fact]
    public async Task ConnectingRightAfterInstallingFindsTheServer()
    {
        Status = "NotSignedIn";
        ServerPath = null;
        _ = _provider.IsAvailable;
        await UntilStateAsync(CopilotProviderState.NotInstalled);

        ServerPath = "/fake/copilot-language-server";

        // Not "not installed", which it was a moment ago: the sign-in would never be offered.
        Assert.Equal(CopilotProviderState.SignedOut, await _provider.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AMessageOfAnUnexpectedShapeIsSkippedAndTheNextOnesAreRead()
    {
        var server = await ReadyAsync();
        Answer(server, Item("x", 0, 1, 1));

        server.Notify("didChangeStatus", new JsonObject { ["kind"] = 5, ["message"] = new JsonArray() });

        var suggestion = await _provider.SuggestAsync(Document(), "a", 1).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("x", suggestion?.Text);
    }

    [Fact]
    public async Task TurningItOffWhileItThinksIsNotAFailure()
    {
        var server = await ReadyAsync();
        server.Gates["textDocument/inlineCompletion"] = new TaskCompletionSource();
        var asking = _provider.SuggestAsync(Document(), "a", 1);
        await ReceivedAsync(server, "textDocument/inlineCompletion");

        Enabled = false;
        Assert.False(_provider.IsAvailable);

        Assert.Null(await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task WhetherAFileIsSecretIsNotAskedOnTheCallersThread()
    {
        await ReadyAsync();
        SecretAskedOnThread = 0;

        var asking = await Task.Factory.StartNew(
            () => (Thread: Environment.CurrentManagedThreadId, Answer: _provider.SuggestAsync(Document(), "a", 1)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await asking.Answer;

        Assert.NotEqual(0, SecretAskedOnThread);
        Assert.NotEqual(asking.Thread, SecretAskedOnThread);
    }

    [Fact]
    public async Task ADocumentNeverSavedIsNotSentAndAFolderWithAHashIsNamedWhole()
    {
        var server = await ReadyAsync();
        Answer(server, Item("x", 0, 1, 1));

        Assert.Null(await _provider.SuggestAsync("", "a", 1));
        await _provider.SuggestAsync(Path.Combine(_folder, "C# 100%", "Form1.vb"), "a", 1);

        var opened = Assert.Single(server.ParamsOf("textDocument/didOpen"));
        Assert.EndsWith("/C%23%20100%25/Form1.vb", opened!["textDocument"]!["uri"]!.GetValue<string>());
    }

    private async Task UntilStateAsync(CopilotProviderState state)
    {
        for (var attempt = 0; attempt < 200 && _provider.State != state; attempt++) await Task.Delay(25);

        Assert.Equal(state, _provider.State);
    }
}
