using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Basalt.Core.Settings;

namespace Basalt.Workspace.Ai;

/// <summary>One line of a stored conversation: what the panel showed, never what was sent to the provider.</summary>
/// <param name="Role">"user" or "assistant".</param>
public sealed record ChatStoredTurn(string Role, string Text);

/// <param name="AgentSessionId">The agent's own name for the conversation, which resuming it needs; null when it cannot be resumed.</param>
public sealed record ChatStoredConversation(
    string Id,
    string Title,
    DateTimeOffset Updated,
    string? AgentId,
    string? AgentSessionId,
    IReadOnlyList<ChatStoredTurn> Turns);

/// <summary>
/// The conversations of one solution, kept in a file of the IDE's data folder.
///
/// What is stored is the text the panel displayed, so a conversation can be read
/// again and resumed with the agent's session id; no key or token ever passes
/// through here. The file is bounded (a count of conversations, of turns and of
/// characters per turn), written whole to a temporary file and moved into place so
/// a crash cannot leave half of it, and a file that cannot be read is an empty
/// history: losing a conversation list must not stop the panel from opening.
/// </summary>
public sealed class ChatHistoryStore
{
    public const int MaxConversations = 40;
    public const int MaxTurnsPerConversation = 400;
    public const int MaxCharactersPerTurn = 20_000;
    public const int MaxTitleLength = 80;

    /// <summary>A file larger than this is not read: it was not written by this store.</summary>
    private const long MaxFileBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = false };

    private readonly object _gate = new();
    private readonly string _path;

    /// <param name="directory">The folder the history files live in.</param>
    /// <param name="solutionPath">The solution, or its folder; each gets a file of its own.</param>
    public ChatHistoryStore(string directory, string solutionPath) =>
        _path = Path.Combine(directory, "chat-" + KeyOf(solutionPath) + ".json");

    /// <summary>Beside the IDE settings, so BASALT_SETTINGS moves the history with them and a test has a history of its own.</summary>
    public static string DefaultDirectory =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(SettingsStore.DefaultPath)) ?? "", "chat-history");

    public string FilePath => _path;

    /// <summary>The stored conversations, the most recently updated first.</summary>
    public IReadOnlyList<ChatStoredConversation> List()
    {
        lock (_gate)
        {
            return [.. Read().OrderByDescending(conversation => conversation.Updated)];
        }
    }

    public ChatStoredConversation? Get(string id)
    {
        lock (_gate)
        {
            return Read().FirstOrDefault(conversation => conversation.Id == id);
        }
    }

    /// <summary>Adds the conversation or replaces the one with its id, then drops the oldest beyond the limit.</summary>
    public void Save(ChatStoredConversation conversation)
    {
        var bounded = Bound(conversation);

        lock (_gate)
        {
            var all = Read().Where(existing => existing.Id != bounded.Id).ToList();

            all.Add(bounded);

            var kept = all.OrderByDescending(existing => existing.Updated).Take(MaxConversations).ToList();

            Write(kept);
        }
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            var all = Read();

            if (all.RemoveAll(conversation => conversation.Id == id) > 0) Write(all);
        }
    }

    /// <summary>A short title from the first thing the user asked.</summary>
    public static string TitleFrom(string firstQuestion)
    {
        var line = firstQuestion.Trim().ReplaceLineEndings(" ");

        return line.Length <= MaxTitleLength ? line : line[..(MaxTitleLength - 1)] + "…";
    }

    private static ChatStoredConversation Bound(ChatStoredConversation conversation) => conversation with
    {
        Title = TitleFrom(conversation.Title),
        Turns = [.. conversation.Turns
            .TakeLast(MaxTurnsPerConversation)
            .Select(turn => turn with { Text = Clip(turn.Text) })]
    };

    private static string Clip(string text) =>
        text.Length <= MaxCharactersPerTurn ? text : text[..MaxCharactersPerTurn];

    private List<ChatStoredConversation> Read()
    {
        try
        {
            var info = new FileInfo(_path);

            if (!info.Exists || info.Length > MaxFileBytes) return [];

            var stored = JsonSerializer.Deserialize<List<ChatStoredConversation>>(File.ReadAllText(_path), Format);

            return [.. (stored ?? []).Where(IsUsable)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>A hand-edited or damaged entry is dropped rather than shown half empty.</summary>
    private static bool IsUsable(ChatStoredConversation? conversation) =>
        conversation is { Id.Length: > 0, Title: not null, Turns: not null }
        && conversation.Turns.All(turn => turn is { Role: "user" or "assistant", Text: not null });

    private void Write(List<ChatStoredConversation> conversations)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(conversations, Format), Encoding.UTF8);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The history is a convenience: a conversation that was not kept is
            // not worth an error in the middle of an answer.
            TryDelete(temporary);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind in the history folder; the next write uses another name.
        }
    }

    private static string KeyOf(string solutionPath)
    {
        string canonical;

        try
        {
            canonical = PathIdentity.Canonical(solutionPath);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            canonical = Path.GetFullPath(solutionPath);
        }

        // The disk's own case rules decide whether two spellings are one solution.
        var normalised = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? canonical.ToLowerInvariant() : canonical;

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)))[..16].ToLowerInvariant();
    }
}
