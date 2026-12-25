using System.Text.Json.Nodes;
using Basalt.Workspace.Ai.Copilot;

namespace Basalt.Tests;

/// <summary>
/// What the IDE says to <c>copilot-language-server</c>, and what it answers
/// when the server asks something, against a scripted server on in-memory pipes.
/// The shapes are those of the server's README.
/// </summary>
public sealed class CopilotLanguageServerTests : IDisposable
{
    private static readonly CopilotClientInfo Info = CopilotClientInfo.ForBasalt("1.2.3");

    private readonly FakeCopilotTransport _transport = new();
    private readonly FakeCopilotServer _server;
    private readonly List<Uri> _opened = [];

    public CopilotLanguageServerTests()
    {
        _server = FakeCopilotServer.Standard(_transport);
    }

    public void Dispose() => _server.Dispose();

    private CopilotLanguageServer NewClient(bool telemetry = false, string? workspace = null) =>
        new(_transport, Info, workspace, uri =>
        {
            _opened.Add(uri);
            return true;
        }, telemetry);

    private async Task<CopilotLanguageServer> StartedAsync(bool telemetry = false, string? workspace = null)
    {
        var client = NewClient(telemetry, workspace);

        await client.InitializeAsync(CancellationToken.None);

        return client;
    }

    private static async Task<T> EventuallyAsync<T>(Func<T?> read) where T : class
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (read() is { } found) return found;

            await Task.Delay(25);
        }

        throw new TimeoutException("The expected message never arrived.");
    }

    private Task<JsonNode?> ReceivedAsync(string method) =>
        EventuallyAsync(() => _server.ParamsOf(method).FirstOrDefault());

    // ------------------------------------------------------------------
    // Start
    // ------------------------------------------------------------------
    [Fact]
    public async Task InitializeNamesTheEditorAndThePluginThenSendsInitializedAndTheConfiguration()
    {
        using var client = await StartedAsync();

        var initialize = (await ReceivedAsync("initialize"))!;

        Assert.Equal("Basalt", initialize["initializationOptions"]!["editorInfo"]!["name"]!.GetValue<string>());
        Assert.Equal("1.2.3", initialize["initializationOptions"]!["editorInfo"]!["version"]!.GetValue<string>());
        Assert.Equal("basalt-copilot", initialize["initializationOptions"]!["editorPluginInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(Environment.ProcessId, initialize["processId"]!.GetValue<int>());
        Assert.True(initialize["capabilities"]!["window"]!["showDocument"]!["support"]!.GetValue<bool>());

        await ReceivedAsync("initialized");
        await ReceivedAsync("workspace/didChangeConfiguration");

        // The order the protocol requires: initialize, then initialized, then the first configuration.
        var order = _server.Received.Select(entry => entry.Method).ToList();

        Assert.True(order.IndexOf("initialize") < order.IndexOf("initialized"));
        Assert.True(order.IndexOf("initialized") < order.IndexOf("workspace/didChangeConfiguration"));
    }

    [Fact]
    public async Task TelemetryIsOffUnlessAllowed()
    {
        using (await StartedAsync())
        {
            var configuration = (await ReceivedAsync("workspace/didChangeConfiguration"))!;

            Assert.Equal("off", configuration["settings"]!["telemetry"]!["telemetryLevel"]!.GetValue<string>());
        }

        var allowedTransport = new FakeCopilotTransport();
        using var allowedServer = FakeCopilotServer.Standard(allowedTransport);
        using var allowed = new CopilotLanguageServer(allowedTransport, Info, null, _ => true, telemetry: true);

        await allowed.InitializeAsync(CancellationToken.None);

        var sent = (await EventuallyAsync(() => allowedServer.ParamsOf("workspace/didChangeConfiguration").FirstOrDefault()))!;

        Assert.Equal("all", sent["settings"]!["telemetry"]!["telemetryLevel"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheWorkspaceFolderIsSentAsAFileUri()
    {
        var folder = Path.Combine(Path.GetTempPath(), "basalt copilot ws");

        using var client = await StartedAsync(workspace: folder);

        var folders = (await ReceivedAsync("initialize"))!["workspaceFolders"]!.AsArray();

        Assert.StartsWith("file:///", folders.Single()!["uri"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("basalt%20copilot%20ws", folders.Single()!["uri"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("basalt copilot ws", folders.Single()!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task RepliesWrittenInThreeByteSlicesAreUnderstood()
    {
        _server.ChunkSize = 3;

        using var client = await StartedAsync();

        var status = await client.CheckStatusAsync(CancellationToken.None);

        Assert.Equal(CopilotAuthKind.SignedIn, status.Kind);
        Assert.Equal("octocat", status.User);
    }

    // ------------------------------------------------------------------
    // Account
    // ------------------------------------------------------------------
    [Theory]
    [InlineData("OK", CopilotAuthKind.SignedIn)]
    [InlineData("MaybeOK", CopilotAuthKind.SignedIn)]
    [InlineData("AlreadySignedIn", CopilotAuthKind.SignedIn)]
    [InlineData("NotSignedIn", CopilotAuthKind.SignedOut)]
    [InlineData("NotAuthorized", CopilotAuthKind.NotAuthorized)]
    [InlineData("SomethingNew", CopilotAuthKind.Error)]
    public async Task CheckStatusIsClassified(string status, CopilotAuthKind expected)
    {
        _server.Handlers["checkStatus"] = _ => new JsonObject { ["status"] = status };

        using var client = await StartedAsync();

        Assert.Equal(expected, (await client.CheckStatusAsync(CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task AStatusAnnouncementUpdatesTheAccountAndRaisesTheEvent()
    {
        using var client = await StartedAsync();

        var seen = new TaskCompletionSource<CopilotAuthStatus>();
        client.StatusChanged += status => seen.TrySetResult(status);

        _server.Notify("didChangeStatus", new JsonObject { ["kind"] = "Normal", ["busy"] = false, ["message"] = "" });

        Assert.True((await seen.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsSignedIn);
        Assert.True(client.Status.IsSignedIn);
    }

    [Fact]
    public async Task AnErrorAnnouncementMeansSignedOutAndAWarningChangesNothing()
    {
        using var client = await StartedAsync();

        await client.CheckStatusAsync(CancellationToken.None);

        _server.Notify("didChangeStatus", new JsonObject { ["kind"] = "Warning", ["message"] = "HTTP 500" });
        await EventuallyAsync(() => client.Status.Message == "HTTP 500" ? client.Status : null);

        Assert.True(client.Status.IsSignedIn);

        _server.Notify("didChangeStatus", new JsonObject { ["kind"] = "Error", ["message"] = "Not signed in" });
        await EventuallyAsync(() => client.Status.Kind == CopilotAuthKind.SignedOut ? client.Status : null);
    }

    [Fact]
    public async Task SignInReturnsTheCodeAndTheCommandToRunLater()
    {
        _server.Handlers["signIn"] = _ => new JsonObject
        {
            ["userCode"] = "ABCD-EFGH",
            ["command"] = new JsonObject
            {
                ["command"] = "github.copilot.finishDeviceFlow",
                ["arguments"] = new JsonArray(),
                ["title"] = "Sign in"
            }
        };

        using var client = await StartedAsync();

        var challenge = await client.SignInAsync(CancellationToken.None);

        Assert.Equal("ABCD-EFGH", challenge.UserCode);

        await client.ExecuteCommandAsync(challenge.Command, CancellationToken.None);

        var executed = (await ReceivedAsync("workspace/executeCommand"))!;

        Assert.Equal("github.copilot.finishDeviceFlow", executed["command"]!.GetValue<string>());
        Assert.Empty(executed["arguments"]!.AsArray());
    }

    [Fact]
    public async Task SignInWithoutACodeIsAnError()
    {
        _server.Handlers["signIn"] = _ => new JsonObject { ["status"] = "AlreadySignedIn" };

        using var client = await StartedAsync();

        await Assert.ThrowsAsync<JsonRpcException>(() => client.SignInAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SignOutAsksTheServerAndRecordsIt()
    {
        using var client = await StartedAsync();

        await client.CheckStatusAsync(CancellationToken.None);
        await client.SignOutAsync(CancellationToken.None);

        await ReceivedAsync("signOut");

        Assert.Equal(CopilotAuthKind.SignedOut, client.Status.Kind);
    }

    // ------------------------------------------------------------------
    // Documents and suggestions
    // ------------------------------------------------------------------
    [Fact]
    public async Task DocumentsAreOpenedChangedAndClosedWithVersions()
    {
        using var client = await StartedAsync();
        var uri = new Uri("file:///work/Form1.vb");

        await client.DidOpenAsync(uri, "vb", 1, "Dim x");
        await client.DidChangeAsync(uri, 2, new LspTextChange(
            new LspRange(new LspPosition(0, 5), new LspPosition(0, 5)), " = 1"));
        await client.DidCloseAsync(uri);

        var open = (await ReceivedAsync("textDocument/didOpen"))!["textDocument"]!;
        var change = (await ReceivedAsync("textDocument/didChange"))!;
        await ReceivedAsync("textDocument/didClose");

        Assert.Equal("file:///work/Form1.vb", open["uri"]!.GetValue<string>());
        Assert.Equal("vb", open["languageId"]!.GetValue<string>());
        Assert.Equal(1, open["version"]!.GetValue<int>());
        Assert.Equal("Dim x", open["text"]!.GetValue<string>());
        Assert.Equal(2, change["textDocument"]!["version"]!.GetValue<int>());
        Assert.Equal(" = 1", change["contentChanges"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(5, change["contentChanges"]![0]!["range"]!["start"]!["character"]!.GetValue<int>());
    }

    [Fact]
    public async Task InlineCompletionSendsTheDraftShapeAndReadsTheItems()
    {
        _server.Handlers["textDocument/inlineCompletion"] = _ => new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["insertText"] = "Sub Main()",
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = 1, ["character"] = 0 },
                    ["end"] = new JsonObject { ["line"] = 1, ["character"] = 2 }
                },
                ["command"] = new JsonObject
                {
                    ["command"] = "github.copilot.didAcceptCompletionItem",
                    ["arguments"] = new JsonArray("some id")
                },
                ["futureField"] = 42
            })
        };

        using var client = await StartedAsync();

        var items = await client.InlineCompletionAsync(
            new Uri("file:///work/a.vb"), 7, new LspPosition(1, 2), CopilotTriggerKind.Automatic, 4, true,
            CancellationToken.None);

        var sent = (await ReceivedAsync("textDocument/inlineCompletion"))!;

        Assert.Equal(7, sent["textDocument"]!["version"]!.GetValue<int>());
        Assert.Equal(1, sent["position"]!["line"]!.GetValue<int>());
        Assert.Equal(2, sent["position"]!["character"]!.GetValue<int>());
        Assert.Equal(2, sent["context"]!["triggerKind"]!.GetValue<int>());
        Assert.Equal(4, sent["formattingOptions"]!["tabSize"]!.GetValue<int>());
        Assert.True(sent["formattingOptions"]!["insertSpaces"]!.GetValue<bool>());

        var item = Assert.Single(items);

        Assert.Equal("Sub Main()", item.InsertText);
        Assert.Equal(new LspRange(new LspPosition(1, 0), new LspPosition(1, 2)), item.Range);
        Assert.Equal("github.copilot.didAcceptCompletionItem", item.AcceptCommand!["command"]!.GetValue<string>());
        Assert.Equal(42, item.Raw["futureField"]!.GetValue<int>());
    }

    [Fact]
    public async Task ShownAndPartiallyAcceptedCarryTheWholeItemBack()
    {
        using var client = await StartedAsync();

        var item = new CopilotCompletionItem(
            "abc", null, new JsonObject { ["insertText"] = "abc", ["command"] = new JsonObject { ["command"] = "x" }, ["extra"] = true });

        await client.DidShowCompletionAsync(item);
        await client.DidPartiallyAcceptAsync(item, 2);

        var shown = (await ReceivedAsync("textDocument/didShowCompletion"))!;
        var partial = (await ReceivedAsync("textDocument/didPartiallyAcceptCompletion"))!;

        Assert.True(shown["item"]!["extra"]!.GetValue<bool>());
        Assert.Equal("x", partial["item"]!["command"]!["command"]!.GetValue<string>());
        Assert.Equal(2, partial["acceptedLength"]!.GetValue<int>());
    }

    [Fact]
    public async Task ACancelledRequestTellsTheServerToStop()
    {
        _server.Gates["textDocument/inlineCompletion"] = new TaskCompletionSource();

        using var client = await StartedAsync();
        using var cancellation = new CancellationTokenSource();

        var request = client.InlineCompletionAsync(
            new Uri("file:///work/a.vb"), 1, new LspPosition(0, 0), CopilotTriggerKind.Automatic, 4, true,
            cancellation.Token);

        await ReceivedAsync("textDocument/inlineCompletion");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        var cancel = (await ReceivedAsync("$/cancelRequest"))!;

        Assert.True(cancel["id"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task ASupersededRequestFailsWithTheServersCancelledCode()
    {
        _server.Handlers["textDocument/inlineCompletion"] =
            _ => throw new JsonRpcException(JsonRpcException.ServerCancelled, "A newer request replaced this one.");

        using var client = await StartedAsync();

        var failure = await Assert.ThrowsAsync<JsonRpcException>(() => client.InlineCompletionAsync(
            new Uri("file:///work/a.vb"), 1, new LspPosition(0, 0), CopilotTriggerKind.Invoked, 4, true,
            CancellationToken.None));

        Assert.Equal(JsonRpcException.ServerCancelled, failure.Code);
    }

    [Fact]
    public async Task APlainArrayOfItemsIsAcceptedToo()
    {
        var items = CopilotLanguageServer.ParseItems(new JsonArray(new JsonObject { ["insertText"] = "x" }));

        Assert.Equal("x", Assert.Single(items).InsertText);
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // The server's own requests
    // ------------------------------------------------------------------
    [Fact]
    public async Task APageOnGitHubIsOpenedThroughTheInjectedOpener()
    {
        using var client = await StartedAsync();

        var reply = await _server.AskClientAsync("window/showDocument", new JsonObject
        {
            ["uri"] = "https://github.com/login/device",
            ["external"] = true
        });

        Assert.True(reply!["result"]!["success"]!.GetValue<bool>());
        Assert.Equal(["https://github.com/login/device"], _opened.Select(uri => uri.ToString()));
    }

    [Theory]
    [InlineData("https://evil.example.com/login/device")]
    [InlineData("http://github.com/login/device")]
    [InlineData("https://github.com.evil.example/login")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:pw@github.com/login")]
    public async Task APageOutsideGitHubIsNeverOpened(string uri)
    {
        using var client = await StartedAsync();

        var reply = await _server.AskClientAsync("window/showDocument", new JsonObject
        {
            ["uri"] = uri,
            ["external"] = true
        });

        Assert.False(reply!["result"]!["success"]!.GetValue<bool>());
        Assert.Empty(_opened);
    }

    [Fact]
    public async Task ADocumentToShowInsideTheEditorIsDeclined()
    {
        using var client = await StartedAsync();

        // Not external: the server wants an editor tab, which this client does not offer.
        var reply = await _server.AskClientAsync("window/showDocument", new JsonObject
        {
            ["uri"] = "https://github.com/x"
        });

        Assert.False(reply!["result"]!["success"]!.GetValue<bool>());
        Assert.Empty(_opened);
    }

    [Fact]
    public async Task AnUnknownRequestIsAnsweredWithAnError()
    {
        using var client = await StartedAsync();

        var reply = await _server.AskClientAsync("workspace/applyEdit", new JsonObject());

        Assert.Equal(-32601, reply!["error"]!["code"]!.GetValue<int>());
        Assert.Null(reply["result"]);
    }

    [Fact]
    public async Task AMessageRequestIsPassedToTheUserAndAnsweredWithNoChoice()
    {
        using var client = await StartedAsync();

        var seen = new TaskCompletionSource<(int Type, string Message, IReadOnlyList<string> Actions)>();
        client.MessageRequested += (type, message, actions) => seen.TrySetResult((type, message, actions));

        var reply = await _server.AskClientAsync("window/showMessageRequest", new JsonObject
        {
            ["type"] = 2,
            ["message"] = "You have used 90% of your quota.",
            ["actions"] = new JsonArray(new JsonObject { ["title"] = "Manage" })
        });

        var shown = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("You have used 90% of your quota.", shown.Message);
        Assert.Equal(["Manage"], shown.Actions);
        Assert.Null(reply!["result"]);
        Assert.Null(reply["error"]);
    }

    [Fact]
    public async Task ConfigurationIsAnsweredPerSectionWithNullForWhatIsUnknown()
    {
        using var client = await StartedAsync();

        var reply = await _server.AskClientAsync("workspace/configuration", new JsonObject
        {
            ["items"] = new JsonArray(
                new JsonObject { ["section"] = "telemetry" },
                new JsonObject { ["section"] = "github.copilot.nothing" })
        });

        var answers = reply!["result"]!.AsArray();

        Assert.Equal("off", answers[0]!["telemetryLevel"]!.GetValue<string>());
        Assert.Null(answers[1]);
    }

    [Fact]
    public async Task DisposingTheClientEndsTheServerProcess()
    {
        var client = await StartedAsync();

        client.Dispose();

        Assert.True(_transport.Disposed);
        Assert.False(client.IsRunning);
    }
}
