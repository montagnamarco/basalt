using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Basalt.Mcp;
using Basalt.Mcp.Protocol;
using Microsoft.AspNetCore.Builder;

namespace Basalt.Tests;

/// <summary>Who may reach the HTTP endpoint, and the statuses clients choose their protocol by.</summary>
public sealed class McpHttpTests : IAsyncLifetime
{
    private const string Token = "test-token";

    private readonly McpTestServer _server = new();
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(30) };
    private WebApplication? _application;

    public async ValueTask InitializeAsync()
    {
        var options = new McpServerOptions
        {
            Root = _server.Root, UsesHttp = true, HttpPort = 0, Token = Token,
            AllowedOrigins = ["https://trusted.example"]
        };

        _application = new HttpTransport(_server.Dispatcher, options, _ => { }).Build();
        await _application.StartAsync();
        _client.BaseAddress = new Uri(_application.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_application is not null) await _application.DisposeAsync();
        _server.Dispose();
    }

    [Fact]
    public async Task Only_the_token_opens_the_endpoint()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(token: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(token: "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync()).StatusCode);
    }

    [Fact]
    public async Task A_web_page_is_refused_by_its_origin_and_by_a_rebound_name()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(("Origin", "https://evil.example"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(("Host", "evil.example"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(("Origin", "https://trusted.example"))).StatusCode);
    }

    [Fact]
    public async Task Sessionless_methods_and_notifications_have_their_statuses()
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, HttpTransport.EndpointPath);
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.SendAsync(get)).StatusCode);

        var accepted = await SendBodyAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("", await accepted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_slow_answer_shows_signs_of_life_until_it_comes()
    {
        var options = new McpServerOptions { Root = _server.Root, UsesHttp = true, HttpPort = 0, Token = Token };
        var transport = new HttpTransport(_server.Dispatcher, options, _ => { }) { KeepAliveInterval = TimeSpan.Zero };

        await using var application = transport.Build();
        await application.StartAsync();

        // Loading a solution takes longer than no time at all.
        _server.Write("App.vbproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
            + "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        var body = McpTestServer.Request(7, "tools/call",
            new() { ["name"] = "get_diagnostics", ["arguments"] = new System.Text.Json.Nodes.JsonObject() });

        using var request = new HttpRequestMessage(HttpMethod.Post, application.Urls.Single() + HttpTransport.EndpointPath)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Add("Accept", "application/json, text/event-stream");

        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(": waiting\n\n", text);
        Assert.Contains("\"id\":7", text[text.LastIndexOf("data: ", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task Stateless_headers_must_say_what_the_body_says()
    {
        var body = McpTestServer.Request(1, "prompts/get",
            new() { ["name"] = "review_changes" }, isModern: true).ToJsonString();

        (string, string)[] right =
            [("MCP-Protocol-Version", McpProtocol.ModernVersion), ("Mcp-Method", "prompts/get"), ("Mcp-Name", "review_changes")];

        Assert.Equal(HttpStatusCode.OK, (await SendBodyAsync(body, right)).StatusCode);

        // The encoded form of the same name.
        var encoded = $"=?base64?{Convert.ToBase64String("review_changes"u8)}?=";
        Assert.Equal(HttpStatusCode.OK, (await SendBodyAsync(body, [right[0], right[1], ("Mcp-Name", encoded)])).StatusCode);

        var mismatch = await SendBodyAsync(body, [right[0], right[1], ("Mcp-Name", "explain_file")]);
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Contains("-32020", await mismatch.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await SendBodyAsync(body)).StatusCode);
    }

    [Theory]
    [InlineData("--http 8080 --allow write", null)]
    [InlineData("--http 0.0.0.0:8080", null)]
    [InlineData("--http 8080 --allowed-host mcp.example", null)]
    [InlineData("--http 8080 --no-auth --allow execute", null)]
    [InlineData("--http 8080 --allow everything", Token)]
    [InlineData("--unknown", null)]
    public void Unsafe_or_wrong_options_do_not_start(string commandLine, string? token) =>
        Assert.Throws<ArgumentException>(() => McpServerOptions.Parse(commandLine.Split(' '), token));

    [Theory]
    [InlineData("--http 8080", null)]
    [InlineData("--http 0.0.0.0:8080 --allow all", Token)]
    [InlineData("--http 8080 --allowed-host mcp.example --no-auth", null)]
    [InlineData("--allow write,execute", null)]
    public void Safe_options_start(string commandLine, string? token) =>
        Assert.NotNull(McpServerOptions.Parse(commandLine.Split(' '), token));

    private Task<HttpResponseMessage> SendAsync(params (string Name, string Value)[] headers) =>
        SendBodyAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", headers);

    private Task<HttpResponseMessage> SendAsync(string? token) =>
        SendBodyAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", [], token);

    private async Task<HttpResponseMessage> SendBodyAsync(
        string body, (string Name, string Value)[]? headers = null, string? token = Token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, HttpTransport.EndpointPath);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);

        return await _client.SendAsync(request);
    }
}
