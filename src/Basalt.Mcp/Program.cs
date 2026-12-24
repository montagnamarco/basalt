using System.Globalization;
using Basalt.Mcp;
using Basalt.Mcp.Protocol;
using Basalt.Mcp.Tools;
using Basalt.Mcp.Workspace;
using Basalt.Workspace.Ai;

if (args.Contains("--help"))
{
    Console.WriteLine(McpServerOptions.Usage);
    return 0;
}

if (args.Contains("--version"))
{
    Console.WriteLine(McpDispatcher.Version);
    return 0;
}

// Standard output belongs to the protocol. Taken here, before anything else
// runs, so that a stray Console.WriteLine in a library lands in the log
// instead of in the middle of a message.
var output = Console.OpenStandardOutput();
Console.SetOut(Console.Error);

// Numbers go to a model, not to a person: "1,5s" on an Italian machine reads as two values.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

McpServerOptions options;

try
{
    options = McpServerOptions.Parse(args, Environment.GetEnvironmentVariable(McpServerOptions.TokenVariable));
}
catch (ArgumentException error)
{
    Log(error.Message);
    Log("Run basalt-mcp --help for the options.");
    return 2;
}

// The programs started from here (builds, tests, the user's own) have no
// business knowing the token, and Git has nobody to ask for a password.
Environment.SetEnvironmentVariable(McpServerOptions.TokenVariable, null);
Environment.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");

using var stopping = new CancellationTokenSource();

Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    stopping.Cancel();
};

try
{
    using var session = new WorkspaceSession(options.Root, options.Solution);

    var dispatcher = new McpDispatcher(
        new ToolCatalog(session, options.Permissions, Log),
        new ResourceCatalog(session, options.Permissions),
        new PromptCatalog(),
        Log);

    if (options.UsesHttp)
        await new HttpTransport(dispatcher, options, Log).RunAsync(stopping.Token);
    else
        await new StdioTransport(dispatcher, Log).RunAsync(Console.OpenStandardInput(), output, stopping.Token);

    return 0;
}
catch (Exception error) when (error is AiToolException or IOException)
{
    Log(error.Message);
    return 1;
}

static void Log(string message) => Console.Error.WriteLine($"basalt-mcp: {message}");
