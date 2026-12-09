namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

public sealed class ChatStoreTests
{
    [Fact]
    public async Task CreateAndListConversations_RoundTrips()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteChatStore(db);
        var convo = new Conversation
        {
            Title = "测试会话",
            EngineKind = EngineKind.Online,
            CreatedAt = DateTimeOffset.Parse("2026-11-21T10:00:00+08:00"),
            UpdatedAt = DateTimeOffset.Parse("2026-11-21T10:05:00+08:00")
        };

        await store.CreateConversationAsync(convo, CancellationToken.None);
        var list = await store.ListConversationsAsync(CancellationToken.None);
        var loaded = await store.GetConversationAsync(convo.Id, CancellationToken.None);

        Assert.Single(list);
        Assert.NotNull(loaded);
        Assert.Equal(convo.Id, loaded!.Id);
        Assert.Equal("测试会话", loaded.Title);
        Assert.Equal(EngineKind.Online, loaded.EngineKind);
        Assert.Equal(convo.CreatedAt, loaded.CreatedAt);
        Assert.Equal(convo.UpdatedAt, loaded.UpdatedAt);
    }

    [Fact]
    public async Task AppendMessages_PreservesOrderAndFields()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteChatStore(db);
        var convo = new Conversation { Title = "顺序测试", EngineKind = EngineKind.Local };
        await store.CreateConversationAsync(convo, CancellationToken.None);

        await store.AppendMessageAsync(new Message
        {
            ConversationId = convo.Id, Role = MessageRole.User, Content = "问题一"
        }, CancellationToken.None);
        await store.AppendMessageAsync(new Message
        {
            ConversationId = convo.Id, Role = MessageRole.Assistant, Content = "回答一",
            CitationsJson = """[{"doc":"a.pdf"}]"""
        }, CancellationToken.None);

        var messages = await store.GetMessagesAsync(convo.Id, CancellationToken.None);

        Assert.Equal(2, messages.Count);
        Assert.Equal(MessageRole.User, messages[0].Role);
        Assert.Equal("问题一", messages[0].Content);
        Assert.Null(messages[0].CitationsJson);
        Assert.Equal(MessageRole.Assistant, messages[1].Role);
        Assert.Equal("回答一", messages[1].Content);
        Assert.Contains("a.pdf", messages[1].CitationsJson!);
    }

    [Fact]
    public async Task AppendMessage_TouchesConversationUpdatedAt()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteChatStore(db);
        var old = DateTimeOffset.Now.AddHours(-2);
        var convo = new Conversation { Title = "时间测试", EngineKind = EngineKind.Local, UpdatedAt = old };
        await store.CreateConversationAsync(convo, CancellationToken.None);

        await store.AppendMessageAsync(new Message
        {
            ConversationId = convo.Id, Role = MessageRole.User, Content = "新消息"
        }, CancellationToken.None);

        var loaded = await store.GetConversationAsync(convo.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.True(loaded!.UpdatedAt > old.AddHours(1));
    }

    [Fact]
    public async Task DeleteConversation_CascadesMessages()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteChatStore(db);
        var convo = new Conversation { Title = "待删除", EngineKind = EngineKind.Local };
        await store.CreateConversationAsync(convo, CancellationToken.None);
        await store.AppendMessageAsync(new Message
        {
            ConversationId = convo.Id, Role = MessageRole.User, Content = "内容"
        }, CancellationToken.None);

        await store.DeleteConversationAsync(convo.Id, CancellationToken.None);

        Assert.Empty(await store.ListConversationsAsync(CancellationToken.None));
        Assert.Empty(await store.GetMessagesAsync(convo.Id, CancellationToken.None));
    }

    [Fact]
    public async Task UpdateConversation_ChangesTitleAndEngine()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteChatStore(db);
        var convo = new Conversation { Title = "旧标题", EngineKind = EngineKind.Local };
        await store.CreateConversationAsync(convo, CancellationToken.None);

        var updated = convo with { Title = "新标题", EngineKind = EngineKind.Online };
        await store.UpdateConversationAsync(updated, CancellationToken.None);

        var loaded = await store.GetConversationAsync(convo.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("新标题", loaded!.Title);
        Assert.Equal(EngineKind.Online, loaded.EngineKind);
    }
}
