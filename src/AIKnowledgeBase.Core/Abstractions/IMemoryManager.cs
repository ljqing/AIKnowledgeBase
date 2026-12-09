namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>记忆的统一操作契约（MemoryTool 与对话/Agent 共用）。</summary>
public interface IMemoryManager
{
    /// <summary>写入一条记忆，返回其 Id。</summary>
    Task<Guid> AddAsync(MemoryItem item, CancellationToken ct = default);

    /// <summary>按查询检索记忆，跨类型汇总并统一排序。</summary>
    Task<IReadOnlyList<MemoryHit>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default);

    /// <summary>整合：把高重要性的短期记忆提升为长期记忆，返回提升条数。</summary>
    Task<int> ConsolidateAsync(MemoryKind from, MemoryKind to, double threshold, CancellationToken ct = default);

    /// <summary>遗忘：按策略删除记忆，返回删除条数。</summary>
    Task<int> ForgetAsync(ForgetStrategy strategy, double threshold = 0.1,
        int maxAgeDays = 30, int capacity = 1000, CancellationToken ct = default);

    /// <summary>会话结束时清理工作记忆。</summary>
    Task ClearWorkingAsync(Guid? sessionId, CancellationToken ct = default);

    /// <summary>获取各类记忆的数量统计。</summary>
    Task<IReadOnlyDictionary<MemoryKind, int>> GetCountsAsync(CancellationToken ct = default);
}
