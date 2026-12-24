using System.Text.Json.Nodes;
using Basalt.Mcp;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Tools;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

namespace Basalt.Tests;

/// <summary>An MCP server over a temporary folder, spoken to without a transport.</summary>
internal sealed class McpTestServer : IDisposable
{
    private int _lastId;

    public McpTestServer(McpPermissions permissions = McpPermissions.None)
    {
        Root = AiWorkspaceSandbox.RealPath(Directory.CreateTempSubdirectory("basalt-mcp-").FullName);
        Session = new WorkspaceSession(Root, solutionPath: null);

        Dispatcher = new McpDispatcher(
            new ToolCatalog(Session, permissions, _ => { }),
            new ResourceCatalog(Session, permissions),
            new PromptCatalog(),
            _ => { });
    }

    public string Root { get; }

    public WorkspaceSession Session { get; }

    public McpDispatcher Dispatcher { get; }

    public string Write(string relative, string text)
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative));

    public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters = null, bool isModern = false)
    {
        var reply = await Dispatcher.HandleAsync(
            Request(++_lastId, method, parameters, isModern), notify: null, CancellationToken.None);

        return reply!.Body;
    }

    public async Task<(string Text, bool IsError)> CallAsync(string tool, JsonObject arguments)
    {
        var body = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });
        var result = body["result"] ?? throw new InvalidOperationException(body.ToJsonString());

        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    public static JsonObject Request(int id, string method, JsonObject? parameters = null, bool isModern = false)
    {
        parameters ??= [];

        if (isModern)
        {
            parameters["_meta"] = new JsonObject
            {
                [McpProtocol.VersionKey] = McpProtocol.ModernVersion,
                [McpProtocol.ClientCapabilitiesKey] = new JsonObject()
            };
        }

        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
    }

    public void Dispose()
    {
        Session.Dispose();

        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
