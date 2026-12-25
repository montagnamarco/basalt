namespace Basalt.Workspace.Ai.Agents;

/// <summary>
/// One conversation with an agent, whichever protocol the agent speaks.
///
/// A session belongs to one solution and answers one prompt at a time. Its
/// events arrive on any thread: the panel marshals them.
/// </summary>
public interface IAgentSession : IAsyncDisposable
{
    /// <summary>What the panel needs to know before the first prompt. Starting twice returns the same answer.</summary>
    Task<AgentSessionInfo> StartAsync(CancellationToken cancellation);

    /// <summary>
    /// Sends a prompt and reports the turn as it happens; the last event is always <see cref="AgentTurnEnded"/>.
    /// Cancelling interrupts the agent, and the session stays usable.
    /// </summary>
    IAsyncEnumerable<AgentEvent> PromptAsync(AgentPrompt prompt, CancellationToken cancellation);

    /// <summary>Chooses one of <see cref="AgentSessionInfo.Models"/> for the prompts that follow.</summary>
    Task SelectModelAsync(string modelId, CancellationToken cancellation);
}

/// <param name="SessionId">The agent's own name for the conversation, which resuming it needs; null when it cannot be resumed.</param>
/// <param name="CurrentModelId">The model in use, or null when the agent does not say.</param>
public sealed record AgentSessionInfo(
    string? SessionId,
    IReadOnlyList<AgentModel> Models,
    string? CurrentModelId);

public sealed record AgentModel(string Id, string DisplayName);

/// <param name="Text">What the user wrote.</param>
/// <param name="Context">What the IDE adds: the active file, the selection, the errors. May be empty.</param>
public sealed record AgentPrompt(string Text, string Context = "");

/// <summary>Something that happened during a turn.</summary>
public abstract record AgentEvent;

/// <summary>More of the answer, to add to what has arrived.</summary>
public sealed record AgentTextDelta(string Text) : AgentEvent;

/// <summary>More of the agent's reasoning, shown folded.</summary>
public sealed record AgentThoughtDelta(string Text) : AgentEvent;

public enum AgentActivityKind { Read, Edit, Search, Execute, Fetch, Tool }

public enum AgentActivityStatus { Running, Succeeded, Failed }

/// <summary>A tool or command, reported when it starts and again, with the same id, whenever it changes.</summary>
/// <param name="Detail">The whole of what is known so far, such as a command's output; replaces the earlier detail.</param>
public sealed record AgentActivity(
    string Id,
    AgentActivityKind Kind,
    string Title,
    AgentActivityStatus Status,
    string Detail = "") : AgentEvent;

public enum AgentPlanStepStatus { Pending, InProgress, Completed }

public sealed record AgentPlanStep(string Text, AgentPlanStepStatus Status);

/// <summary>The agent's plan as it stands; replaces the earlier one.</summary>
public sealed record AgentPlan(IReadOnlyList<AgentPlanStep> Steps) : AgentEvent;

public enum AgentPermission { AllowOnce, AllowForSession, Reject }

/// <summary>
/// The agent waits for the user. Exactly one answer is taken, and a turn that
/// ends or is cancelled while it is open answers <see cref="AgentPermission.Reject"/>.
/// </summary>
public sealed record AgentPermissionRequest(
    string Id,
    AgentActivityKind Kind,
    string Title,
    string Detail,
    IReadOnlyList<AgentPermission> Choices) : AgentEvent
{
    private readonly TaskCompletionSource<AgentPermission> _answer =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<AgentPermission> Answer => _answer.Task;

    /// <summary>Answers; false when the request was already answered.</summary>
    public bool TryAnswer(AgentPermission permission) => _answer.TrySetResult(permission);
}

public enum AgentTurnEnd { Completed, Cancelled, Failed }

/// <param name="Message">Why it failed, in words the user can act on; null otherwise.</param>
/// <param name="IsProgramStuck">
/// The agent ignored the request to stop and may still be working on the old turn: whatever it
/// says next cannot be told from the answer to a new question, so it has to be started again.
/// </param>
public sealed record AgentTurnEnded(AgentTurnEnd Reason, string? Message = null, bool IsProgramStuck = false) : AgentEvent;

/// <summary>The agent needs its user to sign in, which its own program does.</summary>
public sealed class AgentSignInRequiredException(string message) : Exception(message);
