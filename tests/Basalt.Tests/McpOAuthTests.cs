using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Basalt.Mcp;
using Basalt.Mcp.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;

namespace Basalt.Tests;

/// <summary>The sign-in web clients go through, spoken to as they do, over HTTP.</summary>
public sealed class McpOAuthTests : IAsyncLifetime
{
    private const string OwnerToken = "owner-token";
    private const string PublicUrl = "https://basalt.example";
    private const string Callback = "https://client.example/callback";
    private const string Verifier = "a-verifier-of-at-least-forty-three-characters-long";

    private readonly McpTestServer _server = new();
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private WebApplication? _application;

    public async ValueTask InitializeAsync()
    {
        var options = new McpServerOptions
        {
            Root = _server.Root, UsesHttp = true, HttpPort = 0, Token = OwnerToken, PublicUrl = PublicUrl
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
    public async Task A_client_finds_its_way_from_the_refusal_to_a_working_token()
    {
        var refusal = await CallAsync("none");
        Assert.Equal(HttpStatusCode.Unauthorized, refusal.StatusCode);
        Assert.Contains($"{PublicUrl}/.well-known/oauth-protected-resource", refusal.Headers.WwwAuthenticate.ToString());

        var resource = await JsonAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal($"{PublicUrl}/mcp", resource["resource"]!.GetValue<string>());
        Assert.Equal(PublicUrl, resource["authorization_servers"]![0]!.GetValue<string>());

        var server = await JsonAsync("/.well-known/oauth-authorization-server");
        Assert.Equal(PublicUrl, server["issuer"]!.GetValue<string>());
        Assert.Equal("S256", server["code_challenge_methods_supported"]![0]!.GetValue<string>());

        var tokens = await SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(tokens["access_token"]!.GetValue<string>())).StatusCode);

        // The one that renews is not one that calls.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(tokens["refresh_token"]!.GetValue<string>())).StatusCode);
    }

    [Fact]
    public async Task Only_the_owner_can_allow_a_client()
    {
        var clientId = await RegisterAsync(Callback);

        var wrong = await DecideAsync(clientId, "guess");
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Null(wrong.Headers.Location);

        var denied = await DecideAsync(clientId, OwnerToken, decision: "deny");
        Assert.Equal("access_denied", Answer(denied)["error"]);

        for (var attempt = 0; attempt < 5; attempt++) await DecideAsync(clientId, "guess");

        // Paused for everyone, so not even the right one gets in now.
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(clientId, OwnerToken)).StatusCode);
    }

    [Fact]
    public async Task A_code_goes_only_to_the_registered_address()
    {
        var clientId = await RegisterAsync(Callback);

        var elsewhere = await DecideAsync(clientId, OwnerToken, redirectUri: "https://evil.example/callback");

        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);
        Assert.Null(elsewhere.Headers.Location);
    }

    [Theory]
    [InlineData("http://client.example/callback")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://client.example/callback#part")]
    public async Task An_address_a_code_could_leak_from_is_not_registered(string address)
    {
        var response = await RegisterRawAsync(address);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_program_on_this_machine_may_answer_on_another_port()
    {
        var clientId = await RegisterAsync("http://127.0.0.1:1111/callback");

        var otherPort = await DecideAsync(clientId, OwnerToken, redirectUri: "http://127.0.0.1:2222/callback");
        Assert.Equal(HttpStatusCode.SeeOther, otherPort.StatusCode);

        var otherPath = await DecideAsync(clientId, OwnerToken, redirectUri: "http://127.0.0.1:2222/other");
        Assert.Equal(HttpStatusCode.BadRequest, otherPath.StatusCode);
    }

    [Fact]
    public async Task A_code_works_once_and_only_with_its_verifier()
    {
        var clientId = await RegisterAsync(Callback);

        var stolen = Answer(await DecideAsync(clientId, OwnerToken))["code"]!;
        Assert.Equal(HttpStatusCode.BadRequest, (await RedeemAsync(clientId, stolen, "another-verifier")).StatusCode);

        // The failed attempt used it up.
        Assert.Equal(HttpStatusCode.BadRequest, (await RedeemAsync(clientId, stolen, Verifier)).StatusCode);

        var code = Answer(await DecideAsync(clientId, OwnerToken))["code"]!;
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(clientId, code, Verifier)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RedeemAsync(clientId, code, Verifier)).StatusCode);
    }

    [Fact]
    public async Task A_token_for_another_server_is_not_issued_here()
    {
        var clientId = await RegisterAsync(Callback);
        var response = await DecideAsync(clientId, OwnerToken, resource: "https://other.example/mcp");

        Assert.Equal("invalid_target", Answer(response)["error"]);
    }

    [Fact]
    public async Task A_refresh_token_used_twice_signs_both_holders_out()
    {
        var clientId = await RegisterAsync(Callback);
        var code = Answer(await DecideAsync(clientId, OwnerToken))["code"]!;
        var first = await ReadAsync(await RedeemAsync(clientId, code, Verifier));

        var second = await ReadAsync(await RefreshAsync(clientId, first));
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(second["access_token"]!.GetValue<string>())).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(clientId, first)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(second["access_token"]!.GetValue<string>())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(clientId, second)).StatusCode);
    }

    [Fact]
    public async Task A_body_without_a_declared_length_cannot_grow_past_the_limit()
    {
        var clientId = await RegisterAsync(Callback);
        var code = Answer(await DecideAsync(clientId, OwnerToken))["code"]!;

        // Valid but for its size, so that only the limit can refuse it.
        var form = $"grant_type=authorization_code&client_id={clientId}&code={code}"
            + $"&redirect_uri={Uri.EscapeDataString(Callback)}&code_verifier={Verifier}&padding={new string('x', 200_000)}";

        var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token")
        {
            Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        request.Headers.TransferEncodingChunked = true;

        var response = await _client.SendAsync(request);
        Assert.Equal("invalid_request", (await ReadAsync(response))["error"]!.GetValue<string>());

        using var multipart = new MultipartFormDataContent { { new StringContent("refresh_token"), "grant_type" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/oauth/token", multipart)).StatusCode);
    }

    [Fact]
    public async Task A_client_name_cannot_put_markup_on_the_page()
    {
        var clientId = await RegisterAsync(Callback, "<script>alert(1)</script>");
        var page = await _client.GetAsync(AuthorizeUrl(clientId));
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain("<script", html);
        Assert.Contains("client.example", html);
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Theory]
    [InlineData("--public-url", "https://basalt.example")]
    [InlineData("--http", "8080", "--public-url", "http://basalt.example")]
    [InlineData("--http", "8080", "--public-url", "https://basalt.example/path")]
    public void An_address_that_cannot_carry_the_sign_in_is_refused(params string[] arguments) =>
        Assert.Throws<ArgumentException>(() => McpServerOptions.Parse(arguments, OwnerToken));

    private async Task<JsonObject> SignInAsync()
    {
        var clientId = await RegisterAsync(Callback);
        var answer = Answer(await DecideAsync(clientId, OwnerToken));

        Assert.Equal("the-state", answer["state"]);
        Assert.Equal(PublicUrl, answer["iss"]);

        return await ReadAsync(await RedeemAsync(clientId, answer["code"]!, Verifier));
    }

    private Task<HttpResponseMessage> RegisterRawAsync(string address, string name = "Client") =>
        _client.PostAsync("/oauth/register", new StringContent(
            new JsonObject { ["client_name"] = name, ["redirect_uris"] = new JsonArray(address) }.ToJsonString(),
            Encoding.UTF8, "application/json"));

    private async Task<string> RegisterAsync(string address, string name = "Client")
    {
        var response = await RegisterRawAsync(address, name);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response))["client_id"]!.GetValue<string>();
    }

    private static Dictionary<string, string> AuthorizeFields(string clientId, string redirectUri, string resource) => new()
    {
        ["client_id"] = clientId,
        ["redirect_uri"] = redirectUri,
        ["state"] = "the-state",
        ["response_type"] = "code",
        ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
        ["code_challenge_method"] = "S256",
        ["resource"] = resource
    };

    private static string AuthorizeUrl(string clientId) => QueryHelpers.AddQueryString(
        "/oauth/authorize", AuthorizeFields(clientId, Callback, $"{PublicUrl}/mcp")!);

    private Task<HttpResponseMessage> DecideAsync(
        string clientId, string ownerToken, string decision = "allow",
        string redirectUri = Callback, string resource = $"{PublicUrl}/mcp")
    {
        var fields = AuthorizeFields(clientId, redirectUri, resource);
        fields["owner_token"] = ownerToken;
        fields["decision"] = decision;

        // As a browser posts the page's form.
        var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize") { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("Origin", PublicUrl);
        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> RedeemAsync(string clientId, string code, string verifier) =>
        _client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
            ["redirect_uri"] = Callback, ["code_verifier"] = verifier
        }));

    private Task<HttpResponseMessage> RefreshAsync(string clientId, JsonObject tokens) =>
        _client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = clientId,
            ["refresh_token"] = tokens["refresh_token"]!.GetValue<string>()
        }));

    private static Dictionary<string, string?> Answer(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(Callback, location.ToString());
        return QueryHelpers.ParseQuery(location.Query).ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
    }

    private async Task<JsonObject> JsonAsync(string path) => await ReadAsync(await _client.GetAsync(path));

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response) =>
        (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    private Task<HttpResponseMessage> CallAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(McpTestServer.Request(1, "tools/list").ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }
}
