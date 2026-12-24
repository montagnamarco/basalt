using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Basalt.Mcp;
using Basalt.Shell.Agents;
using Basalt.Shell.Controls;
using Basalt.Shell.ViewModels;
using Basalt.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Tests;

/// <summary>
/// An agent at work inside the IDE: the real server over HTTP, the real view
/// model and the real accept path, with only the agent played by the test.
/// </summary>
public sealed class AgentIntegrationTests : IAsyncLifetime
{
    private readonly string _directory =
        AiWorkspaceSandbox.RealPath(Directory.CreateTempSubdirectory("basalt-agent-").FullName);

    private readonly MainWindowViewModel _viewModel = new();
    private readonly AiChatPanel _panel = new();
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(60) };
    private EmbeddedMcpServer? _server;
    private int _shownReviews;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_server is not null) await _server.DisposeAsync();

        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task StartAsync()
    {
        var project = Path.Combine(_directory, "App.vbproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);

        _viewModel.SolutionPath = project;

        // Wires the panel's decisions to the accept path, as the window does.
        _ = new AiAssistantController(
            _panel, _viewModel, () => new Basalt.Core.Settings.AiSettings(),
            new ApiKeyStore(Path.Combine(_directory, "keys")), () => null, _ => { }, _ => Task.FromResult(true));

        var editor = new McpEditorHost(
            _viewModel, _panel, project, () => null,
            (path, _, _) => _viewModel.OpenFileAsync(path), () => _shownReviews++);

        var services = _viewModel.ShareWithAgents(editor, project);
        _server = await Task.Run(() => EmbeddedMcpServer.StartAsync(services, _ => { }));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Token);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    private async Task<(string Text, bool IsError)> CallAsync(string tool, JsonObject arguments, CancellationToken ct = default)
    {
        var body = McpTestServer.Request(1, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await Task.Run(() => _client.PostAsync(_server!.Url, content, ct), ct);
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!["result"]!;

        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    private static JsonObject Edit(string path, string oldText, string newText) => new()
    {
        ["edits"] = new JsonArray(new JsonObject { ["path"] = path, ["old_text"] = oldText, ["new_text"] = newText })
    };

    private async Task<AiChangeSet> ProposedAsync()
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            if (_panel.Entries.LastOrDefault(entry => entry.Changes is not null)?.Changes is { Pending.Count: > 0 } set) return set;
            await Task.Delay(25);
        }

        throw new TimeoutException("No change was proposed.");
    }

    [AvaloniaFact]
    public async Task An_edit_waits_for_the_user_and_is_saved_once_accepted()
    {
        await StartAsync();
        var path = Write("A.vb", "Module A\nEnd Module\n");

        var call = CallAsync("apply_edits", Edit("A.vb", "Module A", "Module B"));
        var set = await ProposedAsync();

        Assert.False(call.IsCompleted);
        Assert.Equal(1, _shownReviews);
        Assert.Equal("Module A\nEnd Module\n", File.ReadAllText(path));
        Assert.Contains("+Module B", set.Files[0].UnifiedDiff);

        _panel.Decide(new AiChangeDecision(set, set.Files, Accept: true));

        var (text, isError) = await call;
        Assert.False(isError, text);
        Assert.Contains("A.vb: accepted\n", text);
        Assert.Equal("Module B\nEnd Module\n", File.ReadAllText(path));
        Assert.False(Assert.Single(_viewModel.OpenDocuments).IsModified);
    }

    [AvaloniaFact]
    public async Task A_rejected_edit_changes_nothing_and_the_agent_is_told()
    {
        await StartAsync();
        var path = Write("A.vb", "Module A\nEnd Module\n");

        var call = CallAsync("apply_edits", Edit("A.vb", "Module A", "Module B"));
        var set = await ProposedAsync();
        _panel.Decide(new AiChangeDecision(set, set.Files, Accept: false));

        var (text, isError) = await call;
        Assert.True(isError);
        Assert.Contains("A.vb: rejected", text);
        Assert.Equal("Module A\nEnd Module\n", File.ReadAllText(path));
        Assert.Empty(_viewModel.OpenDocuments);
    }

    [AvaloniaFact]
    public async Task Unsaved_text_is_what_the_agent_reads_and_edits_and_stays_the_users_to_save()
    {
        await StartAsync();
        var path = Write("A.vb", "Module A\nEnd Module\n");
        var document = new EditorDocumentViewModel(path, "Module A\nEnd Module\n");
        _viewModel.OpenDocuments.Add(document);
        document.Text = "Module A\n    ' typed\nEnd Module\n";
        document.IsModified = true;

        var (read, _) = await CallAsync("read_file", new JsonObject { ["path"] = "A.vb" });
        Assert.Contains("' typed", read);

        var call = CallAsync("apply_edits", Edit("A.vb", "' typed", "' edited"));
        var set = await ProposedAsync();
        _panel.Decide(new AiChangeDecision(set, set.Files, Accept: true));

        var (text, isError) = await call;
        Assert.False(isError, text);
        Assert.Contains("not saved", text);
        Assert.Contains("' edited", document.Text);
        Assert.Equal("Module A\nEnd Module\n", File.ReadAllText(path));

        var (context, _) = await CallAsync("get_editor_context", []);
        Assert.Contains("A.vb (unsaved)", context);
    }

    [AvaloniaFact]
    public async Task A_file_open_only_in_the_designer_is_not_deleted_under_it()
    {
        await StartAsync();
        var path = Write("Form1.vb", "Class Form1\nEnd Class\n");
        _viewModel.OpenDocuments.Add(new EditorDocumentViewModel(path, "Class Form1\nEnd Class\n", openInDesigner: true));

        var (text, isError) = await CallAsync("delete_file", new JsonObject { ["path"] = "Form1.vb" });

        Assert.True(isError);
        Assert.Contains("is open in Basalt", text);
        Assert.True(File.Exists(path));
    }

    [AvaloniaFact]
    public async Task Text_typed_during_a_review_is_kept_and_the_change_refused()
    {
        await StartAsync();
        var path = Write("A.vb", "Module A\nEnd Module\n");
        var document = new EditorDocumentViewModel(path, "Module A\nEnd Module\n");
        _viewModel.OpenDocuments.Add(document);

        var call = CallAsync("apply_edits", Edit("A.vb", "Module A", "Module B"));
        var set = await ProposedAsync();
        document.Text = "Module A ' typed\nEnd Module\n";
        _panel.Decide(new AiChangeDecision(set, set.Files, Accept: true));

        Assert.True((await call).IsError);
        Assert.Equal("Module A ' typed\nEnd Module\n", document.Text);
        Assert.Equal("Module A\nEnd Module\n", File.ReadAllText(path));
    }

    [AvaloniaFact]
    public async Task An_agent_that_leaves_takes_its_pending_change_with_it()
    {
        await StartAsync();
        Write("A.vb", "Module A\nEnd Module\n");

        using var leaving = new CancellationTokenSource();
        var call = CallAsync("apply_edits", Edit("A.vb", "Module A", "Module B"), leaving.Token);
        var set = await ProposedAsync();

        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        for (var attempt = 0; attempt < 200 && set.Pending.Count > 0; attempt++) await Task.Delay(25);

        Assert.Equal(AiChangeState.Rejected, set.Files[0].State);
    }

    [AvaloniaFact]
    public async Task Clearing_the_conversation_answers_the_agent_instead_of_leaving_it_waiting()
    {
        await StartAsync();
        Write("A.vb", "Module A\nEnd Module\n");

        var call = CallAsync("apply_edits", Edit("A.vb", "Module A", "Module B"));
        await ProposedAsync();
        _panel.Clear();

        Assert.True((await call).IsError);
    }

    [AvaloniaFact]
    public async Task An_agent_of_the_solution_left_behind_is_refused()
    {
        await StartAsync();
        Write("A.vb", "Module A\nEnd Module\n");
        _viewModel.SolutionPath = Path.Combine(_directory, "Other.vbproj");

        var (text, isError) = await CallAsync("read_file", new JsonObject { ["path"] = "A.vb" });

        Assert.True(isError);
        Assert.Contains("another solution", text);
    }

    [AvaloniaFact]
    public async Task What_follows_an_answer_from_the_interface_runs_off_its_thread()
    {
        await StartAsync();
        var editor = new McpEditorHost(
            _viewModel, _panel, _viewModel.SolutionPath!, () => null, (_, _, _) => Task.CompletedTask, () => { });

        var ranOnInterfaceThread = await Task.Run(async () =>
        {
            await editor.SnapshotBuffersAsync(CancellationToken.None).ConfigureAwait(false);
            return Dispatcher.UIThread.CheckAccess();
        });

        Assert.False(ranOnInterfaceThread);
    }

    [AvaloniaFact]
    public async Task Only_reading_and_reviewed_tools_go_unasked()
    {
        await StartAsync();

        Assert.Contains("apply_edits", _server!.SelfApprovingTools);
        Assert.Contains("read_file", _server.SelfApprovingTools);
        Assert.Contains("rename_symbol", _server.SelfApprovingTools);
        Assert.DoesNotContain("delete_file", _server.SelfApprovingTools);
        Assert.DoesNotContain("run_project", _server.SelfApprovingTools);
        Assert.DoesNotContain("evaluate_vb", _server.SelfApprovingTools);
    }

    [AvaloniaFact]
    public void Before_and_after_stand_level_and_the_window_goes_with_the_decision()
    {
        var file = new AiFileChange("/A.vb", "A.vb", "one\ntwo\nthree\n", "one\nTWO\nand a half\nthree\n");
        var set = new AiChangeSet("Edit", [file]);
        AiChangeDecision? decision = null;

        var window = new BeforeAfterWindow(new AiCompareRequest(set, file), decided => decision = decided);
        var isClosed = false;
        window.Closed += (_, _) => isClosed = true;
        window.Show();

        Assert.Equal(
        [
            new BeforeAfterRow(1, "one", 1, "one"),
            new BeforeAfterRow(2, "two", 2, "TWO"),
            new BeforeAfterRow(null, null, 3, "and a half"),
            new BeforeAfterRow(3, "three", 4, "three")
        ], window.Comparison.Rows);

        window.AcceptButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.True(decision!.Accept);
        Assert.False(isClosed);

        set.TryBeginApply(file);
        Assert.True(isClosed);
    }

    [AvaloniaFact]
    public void Changed_lines_are_tinted_on_their_own_side_only()
    {
        // Wide, and one word long: the sampled points are to the right of the text.
        var view = new BeforeAfterView(new AiFileChange("/A.vb", "A.vb", "same\nold\n", "same\nnew\n").UnifiedDiff);
        var window = new Avalonia.Controls.Window { Width = 800, Height = 200, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        using var frame = window.CaptureRenderedFrame()!;

        if (Environment.GetEnvironmentVariable("BASALT_SCREENSHOT_DIR") is { Length: > 0 } folder)
            frame.Save(Path.Combine(folder, "before-after.png"));

        var rowHeight = view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
            .First(text => text.Text == "same").Bounds.Height;

        var unchanged = PixelAt(frame, 350, rowHeight * 0.5);
        var before = PixelAt(frame, 350, rowHeight * 1.5);
        var after = PixelAt(frame, 750, rowHeight * 1.5);

        Assert.Equal(unchanged, PixelAt(frame, 750, rowHeight * 0.5));
        Assert.True(before.Red - before.Green > unchanged.Red - unchanged.Green, $"{before} against {unchanged}");
        Assert.True(after.Green - after.Red > unchanged.Green - unchanged.Red, $"{after} against {unchanged}");
        window.Close();
    }

    private static (int Red, int Green, int Blue) PixelAt(Avalonia.Media.Imaging.Bitmap frame, double x, double y)
    {
        var scale = frame.PixelSize.Width / 800.0;
        var pixel = new byte[4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixel, System.Runtime.InteropServices.GCHandleType.Pinned);

        try
        {
            frame.CopyPixels(
                new Avalonia.PixelRect((int)(x * scale), (int)(y * scale), 1, 1), handle.AddrOfPinnedObject(), 4, 4);
        }
        finally
        {
            handle.Free();
        }

        var isRedFirst = frame.Format == Avalonia.Platform.PixelFormats.Rgba8888;
        return isRedFirst ? (pixel[0], pixel[1], pixel[2]) : (pixel[2], pixel[1], pixel[0]);
    }

    [Fact]
    public void The_newest_extension_is_found_when_nothing_is_installed()
    {
        var name = OperatingSystem.IsWindows() ? "claude.exe" : "claude";

        string Install(string version)
        {
            var folder = Path.Combine(
                _directory, ".vscode", "extensions", $"anthropic.claude-code-{version}-any", "resources", "native-binary");
            Directory.CreateDirectory(folder);
            var program = Path.Combine(folder, name);
            File.WriteAllText(program, "");
            return program;
        }

        Install("2.1.99");
        var newest = Install("2.1.358");

        // A real installation on the machine running the tests comes first by design.
        var found = AgentProgram.Find(AgentKind.ClaudeCode, "", _directory);
        Assert.SkipWhen(found is "/opt/homebrew/bin/claude" or "/usr/local/bin/claude", "Claude Code is installed.");
        Assert.Equal(newest, found);

        var onPath = Path.Combine(_directory, name);
        File.WriteAllText(onPath, "");
        Assert.Equal(onPath, AgentProgram.Find(AgentKind.ClaudeCode, _directory, _directory));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void The_token_is_not_on_the_command_line(int kind)
    {
        var connection = new AgentConnection("http://127.0.0.1:1/mcp", "SECRET", ["read_file"]);

        Assert.DoesNotContain(AgentProgram.Arguments((AgentKind)kind, connection), argument => argument.Contains("SECRET"));
        Assert.Equal("SECRET", AgentProgram.EnvironmentOf(connection)[AgentProgram.TokenVariable]);
    }
}
