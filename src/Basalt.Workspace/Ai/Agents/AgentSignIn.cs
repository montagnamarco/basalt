namespace Basalt.Workspace.Ai.Agents;

/// <summary>A sign-in the agent's own program is running: the page to open, and how it ended.</summary>
internal sealed class AgentSignInFlow(string url, Task<string?> completion, Func<Task> cancel)
{
    public string Url { get; } = url;

    /// <summary>Completes with null when signed in, or with the reason it was not.</summary>
    public Task<string?> Completion { get; } = completion;

    public Task CancelAsync() => cancel();
}

/// <summary>A session whose agent can sign the user in from the panel.</summary>
internal interface IAgentSignInProvider
{
    Task<AgentSignInFlow> BeginSignInAsync(CancellationToken cancellation);
}
