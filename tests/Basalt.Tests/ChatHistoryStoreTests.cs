using Basalt.Workspace.Ai;

namespace Basalt.Tests;

/// <summary>The conversations of a solution, kept in a bounded file.</summary>
public sealed class ChatHistoryStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("basalt-chat-history-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static ChatStoredConversation Conversation(string id, int minutes, string text = "hello") =>
        new(id, "Title " + id, new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero).AddMinutes(minutes), "claude", "session-1",
            [new ChatStoredTurn("user", text), new ChatStoredTurn("assistant", "hi")]);

    [Fact]
    public void SavesAndListsTheNewestFirst()
    {
        var store = new ChatHistoryStore(_folder, "/work/App.sln");

        store.Save(Conversation("a", 1));
        store.Save(Conversation("b", 5));
        store.Save(Conversation("a", 9, "changed"));

        Assert.Equal(["a", "b"], store.List().Select(conversation => conversation.Id));
        Assert.Equal("changed", store.Get("a")!.Turns[0].Text);
        Assert.Equal("session-1", store.Get("a")!.AgentSessionId);
    }

    [Fact]
    public void KeepsOneFilePerSolution()
    {
        var first = new ChatHistoryStore(_folder, "/work/One.sln");
        var second = new ChatHistoryStore(_folder, "/work/Two.sln");

        first.Save(Conversation("a", 1));

        Assert.NotEqual(first.FilePath, second.FilePath);
        Assert.Empty(second.List());
    }

    [Fact]
    public void BoundsTheCountTheTurnsAndTheirLength()
    {
        var store = new ChatHistoryStore(_folder, "/work/App.sln");

        for (var index = 0; index < ChatHistoryStore.MaxConversations + 10; index++) store.Save(Conversation("c" + index, index));

        var long_ = new ChatStoredConversation("long", new string('t', 500), DateTimeOffset.UtcNow.AddDays(1), null, null,
            [.. Enumerable.Repeat(new ChatStoredTurn("user", new string('x', ChatHistoryStore.MaxCharactersPerTurn * 2)), ChatHistoryStore.MaxTurnsPerConversation + 5)]);

        store.Save(long_);

        var saved = store.Get("long")!;

        Assert.Equal(ChatHistoryStore.MaxConversations, store.List().Count);
        Assert.Equal(ChatHistoryStore.MaxTurnsPerConversation, saved.Turns.Count);
        Assert.Equal(ChatHistoryStore.MaxCharactersPerTurn, saved.Turns[0].Text.Length);
        Assert.True(saved.Title.Length <= ChatHistoryStore.MaxTitleLength);
        Assert.Null(store.Get("c0"));
    }

    [Fact]
    public void ReadsACorruptOrAlienFileAsAnEmptyHistoryAndRecovers()
    {
        var store = new ChatHistoryStore(_folder, "/work/App.sln");

        File.WriteAllText(store.FilePath, "{ not json");
        Assert.Empty(store.List());

        File.WriteAllText(store.FilePath, "[{\"Id\":\"x\",\"Title\":null,\"Turns\":[{\"Role\":\"system\",\"Text\":\"y\"}]}, 7]");
        Assert.Empty(store.List());

        store.Save(Conversation("fresh", 1));

        Assert.Single(store.List());
    }

    [Fact]
    public void WritesAtomicallyAndDeletes()
    {
        var store = new ChatHistoryStore(_folder, "/work/App.sln");

        store.Save(Conversation("a", 1));
        store.Save(Conversation("b", 2));
        store.Delete("a");

        Assert.Equal(["b"], store.List().Select(conversation => conversation.Id));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void StoresOnlyDisplayedTextNeverAnythingResemblingAKey()
    {
        var store = new ChatHistoryStore(_folder, "/work/App.sln");

        store.Save(Conversation("a", 1));

        var json = File.ReadAllText(store.FilePath);

        Assert.DoesNotContain("apikey", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }
}
