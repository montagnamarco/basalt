using System.Net;

namespace Basalt.Mcp;

/// <summary>What the tools may do beyond reading the workspace.</summary>
[Flags]
internal enum McpPermissions
{
    None = 0,

    /// <summary>Change files and the local Git repository.</summary>
    Write = 1,

    /// <summary>Run code: builds, tests, the program itself, SQL.</summary>
    Execute = 2,

    /// <summary>Talk to other machines: NuGet and Git remotes.</summary>
    Network = 4,

    All = Write | Execute | Network
}

/// <summary>The command line, checked.</summary>
internal sealed record McpServerOptions
{
    /// <summary>
    /// The bearer token comes from the environment only: a command line is
    /// visible to every process on the machine.
    /// </summary>
    public const string TokenVariable = "BASALT_MCP_TOKEN";

    public const string Usage =
        """
        basalt-mcp: Model Context Protocol server for Visual Basic .NET workspaces

          --root <folder>          Workspace the tools are confined to (default: current folder)
          --solution <file>        .sln, .slnx or .vbproj to open (default: found in the root)
          --allow <list>           write, execute, network or all, comma separated (default: read only)
          --http [<host>:]<port>   Serve Streamable HTTP at /mcp instead of standard input/output
          --allowed-host <name>    Public host name accepted, when behind a tunnel or proxy (repeatable)
          --allowed-origin <url>   Browser origin accepted (repeatable)
          --public-url <https>     Turn on OAuth sign-in for ChatGPT and Claude on the web, at this address
          --no-auth                Serve remote HTTP clients without a token; read-only servers only
          --version, --help

        With --public-url, web clients sign in through a page where you type the token once.
        HTTP clients authenticate with the bearer token in BASALT_MCP_TOKEN. It may be left out only
        for a read-only server reachable from this machine alone.
        """;

    public required string Root { get; init; }

    public string? Solution { get; init; }

    public McpPermissions Permissions { get; init; }

    public bool UsesHttp { get; init; }

    public string HttpHost { get; init; } = "127.0.0.1";

    public int HttpPort { get; init; }

    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public string? Token { get; init; }

    /// <summary>The address clients reach the server by; when set, they may sign in with OAuth.</summary>
    public string? PublicUrl { get; init; }

    public bool IsLoopback =>
        HttpHost == "localhost" || (IPAddress.TryParse(HttpHost, out var address) && IPAddress.IsLoopback(address));

    /// <exception cref="ArgumentException">An option is unknown, incomplete or unsafe in combination.</exception>
    public static McpServerOptions Parse(IReadOnlyList<string> arguments, string? token)
    {
        var options = new McpServerOptions
        {
            Root = Directory.GetCurrentDirectory(),
            Token = string.IsNullOrWhiteSpace(token) ? null : token.Trim()
        };

        var allowedHosts = new List<string>();
        var allowedOrigins = new List<string>();
        var acceptsNoToken = false;

        for (var index = 0; index < arguments.Count; index++)
        {
            var name = arguments[index];

            switch (name)
            {
                case "--root": options = options with { Root = NextValue() }; break;
                case "--solution": options = options with { Solution = NextValue() }; break;
                case "--allow": options = options with { Permissions = options.Permissions | ParsePermissions(NextValue()) }; break;
                case "--http": options = WithEndpoint(options, NextValue()); break;
                case "--allowed-host": allowedHosts.Add(NextValue()); break;
                case "--allowed-origin": allowedOrigins.Add(NextValue().TrimEnd('/')); break;
                case "--public-url": options = options with { PublicUrl = ParsePublicUrl(NextValue()) }; break;
                case "--no-auth": acceptsNoToken = true; break;
                default: throw new ArgumentException($"Unknown option '{name}'.");
            }

            string NextValue()
            {
                index++;
                return index < arguments.Count
                    ? arguments[index]
                    : throw new ArgumentException($"{name} needs a value.");
            }
        }

        if (options.PublicUrl is { } publicUrl) allowedHosts.Add(new Uri(publicUrl).Host);

        options = options with { AllowedHosts = allowedHosts, AllowedOrigins = allowedOrigins };

        if (!Directory.Exists(options.Root))
            throw new ArgumentException($"The root folder '{options.Root}' does not exist.");

        if (options.PublicUrl is not null && (!options.UsesHttp || options.Token is null))
            throw new ArgumentException($"--public-url needs --http and a token in {TokenVariable}.");

        if (options.UsesHttp) RequireSafeAccess(options, acceptsNoToken);

        return options;
    }

    private static McpPermissions ParsePermissions(string list)
    {
        var permissions = McpPermissions.None;

        foreach (var name in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            permissions |= name.ToLowerInvariant() switch
            {
                "write" => McpPermissions.Write,
                "execute" => McpPermissions.Execute,
                "network" => McpPermissions.Network,
                "all" => McpPermissions.All,
                _ => throw new ArgumentException($"Unknown permission '{name}': use write, execute, network or all.")
            };
        }

        return permissions;
    }

    private static string ParsePublicUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        && uri.PathAndQuery == "/" && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : throw new ArgumentException($"'{value}' is not an https address without a path.");

    private static McpServerOptions WithEndpoint(McpServerOptions options, string value)
    {
        var separator = value.LastIndexOf(':');
        var host = separator < 0 ? "127.0.0.1" : value[..separator].Trim('[', ']');

        if (!int.TryParse(value[(separator + 1)..], out var port) || port is < 1 or > 65535)
            throw new ArgumentException($"'{value}' does not end in a port.");

        if (host != "localhost" && !IPAddress.TryParse(host, out _))
            throw new ArgumentException($"'{host}' is not an IP address or localhost.");

        return options with { UsesHttp = true, HttpHost = host, HttpPort = port };
    }

    private static void RequireSafeAccess(McpServerOptions options, bool acceptsNoToken)
    {
        if (options.Token is not null) return;

        // Even on this machine alone, whoever can connect could otherwise change files or run code.
        if (options.Permissions != McpPermissions.None)
            throw new ArgumentException($"--allow over HTTP needs a token in {TokenVariable}.");

        var isPrivate = options.IsLoopback && options.AllowedHosts.Count == 0;
        if (!isPrivate && !acceptsNoToken)
            throw new ArgumentException($"A server reachable from elsewhere needs a token in {TokenVariable}, or --no-auth.");
    }
}
