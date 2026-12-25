using System.Text.Json.Nodes;

namespace Basalt.Workspace.Ai.Copilot;

/// <summary>Who is asking, as the language server wants to be told in <c>initialize</c>.</summary>
/// <param name="EditorName">The editor, as it appears in GitHub's records.</param>
/// <param name="EditorVersion">The editor's version.</param>
/// <param name="PluginName">The integration, which is this code.</param>
/// <param name="PluginVersion">The integration's version.</param>
public sealed record CopilotClientInfo(
    string EditorName, string EditorVersion, string PluginName, string PluginVersion)
{
    /// <summary>Basalt, at the given version.</summary>
    public static CopilotClientInfo ForBasalt(string version) =>
        new("Basalt", version, "basalt-copilot", version);
}

/// <summary>The kinds of state the account can be in.</summary>
public enum CopilotAuthKind
{
    /// <summary>Not asked yet.</summary>
    Unknown,

    /// <summary>Signed in and entitled to Copilot.</summary>
    SignedIn,

    /// <summary>No account is signed in.</summary>
    SignedOut,

    /// <summary>Signed in, but the account has no Copilot access.</summary>
    NotAuthorized,

    /// <summary>The server reported a problem it could not classify.</summary>
    Error
}

/// <summary>Whether Copilot may be used, and by whom.</summary>
/// <param name="Kind">The state.</param>
/// <param name="User">The GitHub login, when known.</param>
/// <param name="Message">What the server said, in its words, for display.</param>
public sealed record CopilotAuthStatus(CopilotAuthKind Kind, string? User = null, string? Message = null)
{
    /// <summary>Nothing known yet.</summary>
    public static CopilotAuthStatus Unknown { get; } = new(CopilotAuthKind.Unknown);

    /// <summary>Whether completions can be asked for.</summary>
    public bool IsSignedIn => Kind == CopilotAuthKind.SignedIn;
}

/// <summary>What <c>signIn</c> returns: the code the user types on GitHub and the command that opens the page.</summary>
/// <param name="UserCode">The device code to show, such as <c>ABCD-EFGH</c>.</param>
/// <param name="Command">The command to run, through <c>workspace/executeCommand</c>, when the user is ready.</param>
public sealed record CopilotSignInChallenge(string UserCode, JsonObject Command);

/// <summary>One suggestion as the server sent it.</summary>
/// <param name="InsertText">What replaces <paramref name="Range"/>.</param>
/// <param name="Range">The span replaced, or null when the server gave none.</param>
/// <param name="Raw">
/// The whole item exactly as received: the shown and partial-accept
/// notifications must carry it back unchanged, including fields this code
/// does not know.
/// </param>
public sealed record CopilotCompletionItem(string InsertText, LspRange? Range, JsonObject Raw)
{
    /// <summary>The command to run once the user accepts the item, or null.</summary>
    public JsonObject? AcceptCommand => Raw["command"] as JsonObject;
}

/// <summary>Why a completion is being asked for; the numbers are the protocol's.</summary>
public enum CopilotTriggerKind
{
    /// <summary>The user asked: the server may answer with several alternatives.</summary>
    Invoked = 1,

    /// <summary>The user paused while typing.</summary>
    Automatic = 2
}

/// <summary>A running language server, as far as the client needs to know.</summary>
public interface ICopilotTransport : IDisposable
{
    /// <summary>What the server writes (its standard output); the client reads it.</summary>
    Stream ReadFromServer { get; }

    /// <summary>What the server reads (its standard input); the client writes it.</summary>
    Stream WriteToServer { get; }

    /// <summary>Completes when the server is gone, however it ended.</summary>
    Task Exited { get; }
}
