using System.Security.Cryptography;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Tools;
using Basalt.Mcp.Workspace;
using Microsoft.AspNetCore.Builder;

namespace Basalt.Mcp;

/// <summary>
/// The server inside the IDE, for the agents the IDE starts in its terminals.
///
/// It listens on this machine only, on a free port, with a token made for the
/// occasion: other programs of the user can find the port but not the token.
/// </summary>
internal sealed class EmbeddedMcpServer : IAsyncDisposable
{
    /// <summary>
    /// Pulling, pushing and downloading are left out: an agent has the
    /// terminal for those, where the user sees the command.
    /// </summary>
    private const McpPermissions Granted = McpPermissions.Write | McpPermissions.Execute;

    private readonly WorkspaceSession _session;
    private readonly WebApplication _application;

    private EmbeddedMcpServer(WorkspaceSession session, WebApplication application, string token, ToolCatalog tools)
    {
        _session = session;
        _application = application;
        Token = token;
        Url = application.Urls.Single() + HttpTransport.EndpointPath;

        SelfApprovingTools = [.. tools.Available
            .Where(tool => tool.IsReadOnly(Granted) || tool.IsReviewed)
            .Select(tool => tool.Name)];
    }

    public string Url { get; }

    public string Token { get; }

    /// <summary>
    /// The tools an agent need not ask about: they only read, or what they
    /// change is shown to the user first anyway.
    /// </summary>
    public IReadOnlyList<string> SelfApprovingTools { get; }

    public static async Task<EmbeddedMcpServer> StartAsync(EditorServices services, Action<string> log)
    {
        var session = new WorkspaceSession(services);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tools = new ToolCatalog(session, Granted, log);

        var dispatcher = new McpDispatcher(
            tools, new ResourceCatalog(session, Granted), new PromptCatalog(), log);

        var options = new McpServerOptions { Root = session.RootDirectory, UsesHttp = true, Token = token };
        var application = new HttpTransport(dispatcher, options, log).Build();

        try
        {
            await application.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            await application.DisposeAsync().ConfigureAwait(false);
            session.Dispose();
            throw;
        }

        return new EmbeddedMcpServer(session, application, token, tools);
    }

    public async ValueTask DisposeAsync()
    {
        // Without a wait: a call may be waiting for the user, who is leaving.
        using var immediately = new CancellationTokenSource();
        await immediately.CancelAsync().ConfigureAwait(false);

        try
        {
            await _application.StopAsync(immediately.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping was cut short, as asked.
        }

        await _application.DisposeAsync().ConfigureAwait(false);
        _session.Dispose();
    }
}
