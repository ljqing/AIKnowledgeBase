namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core.Models;

/// <summary>会话与消息持久化边界，便于测试时用内存实现替换。</summary>
public interface IChatStore
{
    Task<IReadOnlyList<Conversation>> ListConversationsAsync(CancellationToken ct);

    Task<Conversation?> GetConversationAsync(Guid id, CancellationToken ct);

    Task CreateConversationAsync(Conversation conversation, CancellationToken ct);

    /// <summary>更新标题 / 引擎 / 更新时间（追加消息时由 AppendMessage 自动更新时间）。</summary>
    Task UpdateConversationAsync(Conversation conversation, CancellationToken ct);

    /// <summary>删除会话及其全部消息。</summary>
    Task DeleteConversationAsync(Guid id, CancellationToken ct);

    Task<IReadOnlyList<Message>> GetMessagesAsync(Guid conversationId, CancellationToken ct);

    Task AppendMessageAsync(Message message, CancellationToken ct);

    /// <summary>清空某会话的全部消息（保留会话本身）。</summary>
    Task ClearMessagesAsync(Guid conversationId, CancellationToken ct);
}
