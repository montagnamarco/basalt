using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Basalt.Mcp.OAuth;

/// <summary>
/// OAuth 2.1 for one person's server: what ChatGPT's and Claude's web
/// connectors use to sign in, since neither lets a user paste a token.
///
/// The server is its own authorization server. A client registers itself
/// (RFC 7591), sends the user here, and the user proves to be the owner with
/// the server's token on a page that names who is asking and where the answer
/// goes. The client gets short-lived tokens bound to it by PKCE and never sees
/// the owner's.
///
/// Everything is kept in memory: after a restart the clients sign in again.
/// </summary>
internal sealed class OAuthServer
{
    public const string ProtectedResourcePath = "/.well-known/oauth-protected-resource";
    private const string ServerMetadataPath = "/.well-known/oauth-authorization-server";
    private const string RegisterPath = "/oauth/register";
    private const string AuthorizePath = "/oauth/authorize";
    private const string TokenPath = "/oauth/token";
    private const string RevokePath = "/oauth/revoke";
    private const string Scope = "mcp";

    private const int MaxClients = 200;
    private const int MaxFormBytes = 64 * 1024;
    private const int MaxFailedSignIns = 5;

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan SignInPause = TimeSpan.FromMinutes(1);

    private sealed record Client(string Id, string Name, IReadOnlyList<string> RedirectUris, DateTimeOffset RegisteredAt);

    private sealed record Code(string ClientId, string RedirectUri, string Challenge, DateTimeOffset ExpiresAt);

    /// <param name="Family">Shared by every token descended from one sign-in, so all can be ended together.</param>
    private sealed record Token(string ClientId, string Family, bool IsRefresh, DateTimeOffset ExpiresAt, bool IsUsed = false);

    private readonly string _issuer;
    private readonly string _resource;
    private readonly byte[] _ownerHash;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    private readonly Dictionary<string, Client> _clients = [];

    // Codes and tokens by their hash: a dump of the process then holds nothing usable.
    private readonly Dictionary<string, Code> _codes = [];
    private readonly Dictionary<string, Token> _tokens = [];

    private int _failedSignIns;
    private DateTimeOffset _signInPausedUntil;

    /// <param name="publicUrl">The server's address as clients reach it, without a path.</param>
    /// <param name="ownerToken">What the owner types to approve a client.</param>
    public OAuthServer(string publicUrl, string endpointPath, string ownerToken, TimeProvider? time = null)
    {
        _issuer = publicUrl.TrimEnd('/');
        _resource = _issuer + endpointPath;
        _ownerHash = SHA256.HashData(Encoding.UTF8.GetBytes(ownerToken));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Tells a client without a token where to learn how to get one (RFC 9728).</summary>
    public string Challenge => $"Bearer resource_metadata=\"{_issuer}{ProtectedResourcePath}\", scope=\"{Scope}\"";

    /// <summary>Whether a bearer token presented to the MCP endpoint is one issued here and still good.</summary>
    public bool Accepts(string presented)
    {
        lock (_gate)
        {
            return _tokens.TryGetValue(Hash(presented), out var token)
                && !token.IsRefresh
                && token.ExpiresAt > _time.GetUtcNow();
        }
    }

    /// <summary>Answers a request of the sign-in itself; false when the path is not one of its own.</summary>
    public async Task<bool> TryHandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var isGet = HttpMethods.IsGet(context.Request.Method);
        var isPost = HttpMethods.IsPost(context.Request.Method);

        // Both metadata documents are also looked for with the endpoint's path appended.
        if (isGet && path.StartsWith(ProtectedResourcePath, StringComparison.Ordinal))
            await WriteAsync(context, 200, DescribeResource()).ConfigureAwait(false);
        else if (isGet && path.StartsWith(ServerMetadataPath, StringComparison.Ordinal))
            await WriteAsync(context, 200, DescribeServer()).ConfigureAwait(false);
        else if (isPost && path == RegisterPath)
            await RegisterAsync(context).ConfigureAwait(false);
        else if (path == AuthorizePath && (isGet || isPost))
            await AuthorizeAsync(context, isPost).ConfigureAwait(false);
        else if (isPost && path == TokenPath)
            await IssueAsync(context).ConfigureAwait(false);
        else if (isPost && path == RevokePath)
            await RevokeAsync(context).ConfigureAwait(false);
        else
            return false;

        return true;
    }

    private JsonObject DescribeResource() => new()
    {
        ["resource"] = _resource,
        ["authorization_servers"] = new JsonArray(_issuer),
        ["scopes_supported"] = new JsonArray(Scope),
        ["bearer_methods_supported"] = new JsonArray("header"),
        ["resource_name"] = "Basalt"
    };

    private JsonObject DescribeServer() => new()
    {
        ["issuer"] = _issuer,
        ["authorization_endpoint"] = _issuer + AuthorizePath,
        ["token_endpoint"] = _issuer + TokenPath,
        ["registration_endpoint"] = _issuer + RegisterPath,
        ["revocation_endpoint"] = _issuer + RevokePath,
        ["response_types_supported"] = new JsonArray("code"),
        ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
        ["code_challenge_methods_supported"] = new JsonArray("S256"),
        ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
        ["revocation_endpoint_auth_methods_supported"] = new JsonArray("none"),
        ["scopes_supported"] = new JsonArray(Scope),
        ["authorization_response_iss_parameter_supported"] = true
    };

    private async Task RegisterAsync(HttpContext context)
    {
        JsonObject? request;

        try
        {
            using var limited = new MemoryStream();
            if (!await CopyLimitedAsync(context, limited).ConfigureAwait(false)) return;

            limited.Position = 0;
            request = JsonNode.Parse(limited, documentOptions: Protocol.McpProtocol.ReadOptions) as JsonObject;
        }
        catch (JsonException)
        {
            request = null;
        }

        var addresses = (request?["redirect_uris"] as JsonArray)?.Select(Protocol.McpProtocol.Text).ToList() ?? [];

        if (addresses.Count is 0 or > 10 || !addresses.All(IsSafeRedirect))
        {
            await RefuseAsync(context, "invalid_redirect_uri", "redirect_uris must be https, or http on this machine.")
                .ConfigureAwait(false);
            return;
        }

        var name = Protocol.McpProtocol.Text(request!["client_name"]) is { Length: > 0 } given ? given : "Unnamed client";
        var client = new Client(NewSecret(), name[..Math.Min(name.Length, 80)], addresses!, _time.GetUtcNow());

        lock (_gate)
        {
            // Anyone may register, so the oldest without a token makes room
            // instead of letting strangers fill the memory.
            if (_clients.Count >= MaxClients) RemoveOldestIdleClient();
            _clients[client.Id] = client;
        }

        await WriteAsync(context, 201, new JsonObject
        {
            ["client_id"] = client.Id,
            ["client_id_issued_at"] = client.RegisteredAt.ToUnixTimeSeconds(),
            ["client_name"] = client.Name,
            ["redirect_uris"] = new JsonArray([.. client.RedirectUris.Select(uri => (JsonNode)uri)]),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none"
        }).ConfigureAwait(false);
    }

    private void RemoveOldestIdleClient()
    {
        var active = _tokens.Values.Select(token => token.ClientId).ToHashSet();

        var oldest = _clients.Values
            .OrderBy(client => active.Contains(client.Id))
            .ThenBy(client => client.RegisteredAt)
            .First();

        _clients.Remove(oldest.Id);
    }

    private async Task AuthorizeAsync(HttpContext context, bool isPost)
    {
        var form = isPost ? await ReadFormAsync(context).ConfigureAwait(false) : null;
        if (isPost && form is null) return;

        string Parameter(string name) =>
            (form is null ? context.Request.Query[name] : form.TryGetValue(name, out var value) ? value : default).ToString();

        Client? client;
        lock (_gate) _clients.TryGetValue(Parameter("client_id"), out client);

        var redirectUri = Parameter("redirect_uri");

        // Until the client and its address are known to belong together there
        // is nowhere safe to send an error, so the user is told here.
        if (client is null || !client.RedirectUris.Any(registered => IsSameRedirect(registered, redirectUri)))
        {
            await WritePageAsync(context, 400, "<h1>This sign-in request is not valid</h1>"
                + "<p>Remove the connector in the app you came from and add it again.</p>").ConfigureAwait(false);
            return;
        }

        var state = Parameter("state");
        var challenge = Parameter("code_challenge");
        var resource = Parameter("resource");

        if (Parameter("response_type") != "code" || challenge.Length != 43 || Parameter("code_challenge_method") != "S256")
        {
            Redirect(context, redirectUri, state, "error", "invalid_request");
            return;
        }

        // A token asked for another server must not work here.
        if (resource.Length > 0 && resource.TrimEnd('/') != _resource && resource.TrimEnd('/') != _issuer)
        {
            Redirect(context, redirectUri, state, "error", "invalid_target");
            return;
        }

        if (form is null)
        {
            await WriteConsentAsync(context, client, redirectUri, state, challenge, resource, problem: null).ConfigureAwait(false);
            return;
        }

        if (Parameter("decision") != "allow")
        {
            Redirect(context, redirectUri, state, "error", "access_denied");
            return;
        }

        if (CheckOwner(Parameter("owner_token")) is { } problem)
        {
            await WriteConsentAsync(context, client, redirectUri, state, challenge, resource, problem).ConfigureAwait(false);
            return;
        }

        var code = NewSecret();

        lock (_gate)
        {
            RemoveExpired();
            _codes[Hash(code)] = new Code(client.Id, redirectUri, challenge, _time.GetUtcNow() + CodeLifetime);
        }

        Redirect(context, redirectUri, state, "code", code);
    }

    /// <summary>Why the owner's token is not accepted, or null when it is.</summary>
    private string? CheckOwner(string presented)
    {
        lock (_gate)
        {
            // Everyone reaches this page, so guessing is slowed for all rather than by address, which a guesser changes.
            if (_time.GetUtcNow() < _signInPausedUntil) return "Too many attempts. Wait a minute and try again.";

            var isOwner = CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(presented.Trim())), _ownerHash);

            if (isOwner)
            {
                _failedSignIns = 0;
                return null;
            }

            if (++_failedSignIns >= MaxFailedSignIns)
            {
                _failedSignIns = 0;
                _signInPausedUntil = _time.GetUtcNow() + SignInPause;
            }

            return "That is not this server's token.";
        }
    }

    private async Task IssueAsync(HttpContext context)
    {
        if (await ReadFormAsync(context).ConfigureAwait(false) is not { } form) return;

        var now = _time.GetUtcNow();
        JsonObject? answer = null;

        lock (_gate)
        {
            RemoveExpired();

            var family = form["grant_type"].ToString() switch
            {
                "authorization_code" => RedeemCode(form),
                "refresh_token" => RedeemRefresh(form),
                _ => null
            };

            if (family is not null)
            {
                var (access, refresh) = (NewSecret(), NewSecret());
                var clientId = form["client_id"].ToString();

                _tokens[Hash(access)] = new Token(clientId, family, IsRefresh: false, now + AccessLifetime);
                _tokens[Hash(refresh)] = new Token(clientId, family, IsRefresh: true, now + RefreshLifetime);

                answer = new JsonObject
                {
                    ["access_token"] = access,
                    ["token_type"] = "Bearer",
                    ["expires_in"] = (int)AccessLifetime.TotalSeconds,
                    ["refresh_token"] = refresh,
                    ["scope"] = Scope
                };
            }
        }

        if (answer is null)
            await RefuseAsync(context, "invalid_grant", "The code or token is wrong, expired or used.").ConfigureAwait(false);
        else
            await WriteAsync(context, 200, answer).ConfigureAwait(false);
    }

    private string? RedeemCode(IFormCollection form)
    {
        // Taken out whatever happens next: a code is good for one attempt.
        if (!_codes.Remove(Hash(form["code"].ToString()), out var code)) return null;

        var challenge = WebEncoders.Base64UrlEncode(
            SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));

        return code.ClientId == form["client_id"].ToString()
            && code.RedirectUri == form["redirect_uri"].ToString()
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(code.Challenge))
                ? NewSecret()
                : null;
    }

    private string? RedeemRefresh(IFormCollection form)
    {
        var hash = Hash(form["refresh_token"].ToString());

        if (!_tokens.TryGetValue(hash, out var token) || !token.IsRefresh
            || token.ClientId != form["client_id"].ToString()) return null;

        // Each refresh token is replaced when used. One that comes back a
        // second time was copied, and which of the two holders is the thief
        // cannot be known: both are signed out.
        if (token.IsUsed)
        {
            EndFamily(token.Family);
            return null;
        }

        _tokens[hash] = token with { IsUsed = true };
        return token.Family;
    }

    private async Task RevokeAsync(HttpContext context)
    {
        if (await ReadFormAsync(context).ConfigureAwait(false) is not { } form) return;

        lock (_gate)
        {
            if (_tokens.TryGetValue(Hash(form["token"].ToString()), out var token)) EndFamily(token.Family);
        }

        // The same answer for an unknown token, as the standard asks.
        context.Response.StatusCode = StatusCodes.Status200OK;
    }

    private void EndFamily(string family)
    {
        foreach (var hash in _tokens.Where(entry => entry.Value.Family == family).Select(entry => entry.Key).ToList())
            _tokens.Remove(hash);
    }

    private void RemoveExpired()
    {
        var now = _time.GetUtcNow();

        foreach (var hash in _codes.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToList())
            _codes.Remove(hash);

        foreach (var hash in _tokens.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToList())
            _tokens.Remove(hash);
    }

    /// <summary>An address a code may be sent to: encrypted, or a program on the user's own machine.</summary>
    private static bool IsSafeRedirect(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Fragment.Length == 0
        && uri.UserInfo.Length == 0
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>
    /// Exactly the registered address, except the port of a program on this
    /// machine, which takes whichever is free when it starts (RFC 8252).
    /// </summary>
    private static bool IsSameRedirect(string registered, string presented)
    {
        if (registered == presented) return true;

        return Uri.TryCreate(registered, UriKind.Absolute, out var known)
            && Uri.TryCreate(presented, UriKind.Absolute, out var given)
            && known.Scheme == Uri.UriSchemeHttp && given.Scheme == Uri.UriSchemeHttp
            && known.IsLoopback && known.Host == given.Host
            && given.UserInfo.Length == 0 && given.Fragment.Length == 0
            && known.PathAndQuery == given.PathAndQuery;
    }

    private void Redirect(HttpContext context, string redirectUri, string state, string name, string value)
    {
        var parameters = new Dictionary<string, string?> { [name] = value, ["iss"] = _issuer };
        if (state.Length > 0) parameters["state"] = state;

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";

        // 303, so the form with the owner's token is not posted on to the client.
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = QueryHelpers.AddQueryString(redirectUri, parameters);
    }

    private static Task WriteConsentAsync(
        HttpContext context, Client client, string redirectUri, string state, string challenge, string resource, string? problem)
    {
        var target = new Uri(redirectUri);

        var hidden = string.Concat(new[]
        {
            ("client_id", client.Id), ("redirect_uri", redirectUri), ("state", state), ("response_type", "code"),
            ("code_challenge", challenge), ("code_challenge_method", "S256"), ("resource", resource)
        }.Select(field => $"<input type=\"hidden\" name=\"{field.Item1}\" value=\"{Encode(field.Item2)}\">"));

        // The name is whatever the client says it is; the address is where the access really goes.
        return WritePageAsync(context, problem is null ? 200 : 403,
            $"""
            <h1>Allow access to your code?</h1>
            <p>An app that calls itself <strong>{Encode(client.Name)}</strong> asks to use this Basalt workspace
            with every permission the server was started with.</p>
            <p>Access will be sent to <strong>{Encode(target.Authority)}</strong>. Continue only if you
            started this from that app.</p>
            {(problem is null ? "" : $"<p class=\"problem\" role=\"alert\">{Encode(problem)}</p>")}
            <form method="post" action="{AuthorizePath}">
            {hidden}
            <label for="owner_token">Server token ({McpServerOptions.TokenVariable})</label>
            <input id="owner_token" name="owner_token" type="password" autocomplete="off" autofocus>
            <div><button name="decision" value="allow">Allow</button>
            <button name="decision" value="deny" class="secondary">Cancel</button></div>
            </form>
            """);
    }

    private static Task WritePageAsync(HttpContext context, int status, string body)
    {
        const string style =
            "body{font:16px/1.5 system-ui,sans-serif;max-width:30rem;margin:12vh auto;padding:0 1.5rem;color:#1c1f24;background:#fff}"
          + "h1{font-size:1.4rem}label{display:block;margin:1.5rem 0 .3rem}"
          + "input{width:100%;box-sizing:border-box;font:inherit;padding:.5rem;border:1px solid #767b84;border-radius:4px}"
          + "div{margin-top:1rem;display:flex;gap:.6rem}"
          + "button{font:inherit;padding:.5rem 1.1rem;border:1px solid #1f5fbf;border-radius:4px;background:#1f5fbf;color:#fff}"
          + "button.secondary{background:transparent;color:inherit;border-color:#767b84}.problem{color:#b3261e}"
          + "@media(prefers-color-scheme:dark){body{background:#1b1d21;color:#e6e8eb}.problem{color:#ffb4ab}"
          + "input{background:#26292e;color:inherit}}";

        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";

        // No form-action: browsers apply it to the redirect after the form too, which leaves for the client.
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'";

        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";

        return context.Response.WriteAsync(
            "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Basalt sign-in</title>"
          + $"<meta name=\"viewport\" content=\"width=device-width\"><style>{style}</style></head><body>{body}</body></html>");
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static async Task<IFormCollection?> ReadFormAsync(HttpContext context)
    {
        const string formType = "application/x-www-form-urlencoded";

        if (context.Request.ContentType?.StartsWith(formType, StringComparison.OrdinalIgnoreCase) != true)
        {
            await RefuseAsync(context, "invalid_request", "A form is expected.").ConfigureAwait(false);
            return null;
        }

        // Read here rather than by ReadFormAsync: strangers reach this, and its
        // limits let a body without a declared length grow to megabytes.
        using var body = new MemoryStream();
        if (!await CopyLimitedAsync(context, body).ConfigureAwait(false)) return null;

        return new FormCollection(QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body.ToArray())));
    }

    private static async Task<bool> CopyLimitedAsync(HttpContext context, MemoryStream target)
    {
        var buffer = new byte[8192];
        int count;

        while ((count = await context.Request.Body.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (target.Length + count > MaxFormBytes)
            {
                await RefuseAsync(context, "invalid_request", "The request is too large.").ConfigureAwait(false);
                return false;
            }

            target.Write(buffer, 0, count);
        }

        return true;
    }

    private static Task RefuseAsync(HttpContext context, string error, string description) =>
        WriteAsync(context, 400, new JsonObject { ["error"] = error, ["error_description"] = description });

    private static Task WriteAsync(HttpContext context, int status, JsonObject body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync(Protocol.McpProtocol.Serialize(body));
    }

    private static string NewSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
