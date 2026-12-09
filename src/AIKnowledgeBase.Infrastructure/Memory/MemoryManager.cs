namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 记忆管理器：统一调度四种记忆类型的增删查、整合与遗忘。
/// - 工作记忆写入内存；情景/语义/感知写入 SQLite。
/// - 检索跨类型汇总后按分数统一排序。
/// - 整合把高重要性记忆提升到更高层并打标记；遗忘支持三种策略。
/// </summary>
public sealed class MemoryManager : IMemoryManager
{
    private readonly MemoryConfig _config;
    private readonly WorkingMemory _working;
    private readonly SqliteMemoryStore _store;
    private readonly LongTermMemory _longTerm;

    public MemoryManager(SqliteMemoryStore store, MemoryConfig? config = null)
    {
        _config = config ?? new MemoryConfig();
        _store = store;
        _working = new WorkingMemory(_config);
        _longTerm = new LongTermMemory(store);
    }

    /// <summary>供测试/诊断访问工作记忆内部。</summary>
    internal WorkingMemory Working => _working;

    public Task<Guid> AddAsync(MemoryItem item, CancellationToken ct = default)
    {
        if (item.Kind == MemoryKind.Working)
        {
            _working.Add(item);
            return Task.FromResult(item.Id);
        }
        return _store.AddAsync(item, ct);
    }

    public async Task<IReadOnlyList<MemoryHit>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
    {
        var results = new List<MemoryHit>();

        var wantsWorking = query.Kinds is null || query.Kinds.Count == 0 || query.Kinds.Contains(MemoryKind.Working);
        if (wantsWorking)
            results.AddRange(_working.Retrieve(query));

        foreach (var kind in new[] { MemoryKind.Episodic, MemoryKind.Semantic, MemoryKind.Perceptual })
        {
            if (query.Kinds is { Count: > 0 } && !query.Kinds.Contains(kind)) continue;
            results.AddRange(await _longTerm.RetrieveAsync(kind, query, ct: ct).ConfigureAwait(false));
        }

        return results.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
    }

    public async Task<int> ConsolidateAsync(
        MemoryKind from, MemoryKind to, double threshold, CancellationToken ct = default)
    {
        if (to <= from) return 0; // 只能向上提升：working→episodic→semantic

        var count = 0;
        if (from == MemoryKind.Working)
        {
            var candidates = _working.ListAll()
                .Where(i => i.Importance >= threshold && !i.ConsolidatedTo.HasValue)
                .ToList();
            foreach (var item in candidates)
            {
                var promoted = item with
                {
                    Id = Guid.NewGuid(),
                    Kind = to,
                    CreatedAt = DateTimeOffset.Now,
                    LastAccessedAt = DateTimeOffset.Now,
                    AccessCount = 0,
                    ConsolidatedTo = null,
                    Metadata = new Dictionary<string, string>(item.Metadata)
                };
                await _store.AddAsync(promoted, ct).ConfigureAwait(false);
                _working.RemoveById(item.Id);
                count++;
            }
            return count;
        }

        // 长期记忆之间提升（episodic→semantic）：打标记避免重复，原记录保留
        var longTerm = await _store.ListAsync(from, ct).ConfigureAwait(false);
        foreach (var item in longTerm.Where(i => i.Importance >= threshold && !i.ConsolidatedTo.HasValue))
        {
            var promoted = item with
            {
                Id = Guid.NewGuid(),
                Kind = to,
                CreatedAt = DateTimeOffset.Now,
                ConsolidatedTo = null,
                Metadata = new Dictionary<string, string>(item.Metadata)
            };
            await _store.AddAsync(promoted, ct).ConfigureAwait(false);
            await _store.MarkConsolidatedAsync(item.Id, to, ct).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    public async Task<int> ForgetAsync(ForgetStrategy strategy, double threshold = 0.1,
        int maxAgeDays = 30, int capacity = 1000, CancellationToken ct = default)
    {
        var removed = 0;
        var now = DateTimeOffset.Now;

        // 工作记忆
        if (strategy == ForgetStrategy.TimeBased)
            removed += _working.Remove(i => (now - i.CreatedAt).TotalDays > maxAgeDays).Count;
        else if (strategy == ForgetStrategy.ImportanceBased)
            removed += _working.Remove(i => i.Importance < threshold).Count;
        else if (strategy == ForgetStrategy.CapacityBased)
        {
            var all = _working.ListAll().OrderBy(i => i.Importance).ThenBy(i => i.CreatedAt).ToList();
            var excess = Math.Max(0, all.Count - capacity);
            foreach (var item in all.Take(excess)) { _working.RemoveById(item.Id); removed++; }
        }

        // 长期记忆
        switch (strategy)
        {
            case ForgetStrategy.ImportanceBased:
                removed += await _store.DeleteAsync(i => i.Importance < threshold, ct).ConfigureAwait(false);
                break;
            case ForgetStrategy.TimeBased:
                removed += await _store.DeleteAsync(i => (now - i.CreatedAt).TotalDays > maxAgeDays, ct).ConfigureAwait(false);
                break;
            case ForgetStrategy.CapacityBased:
                var all = await _store.ListAsync(null, ct).ConfigureAwait(false);
                var victimIds = all.OrderBy(i => i.Importance).ThenBy(i => i.CreatedAt)
                    .Take(Math.Max(0, all.Count - capacity)).Select(i => i.Id).ToHashSet();
                removed += await _store.DeleteAsync(i => victimIds.Contains(i.Id), ct).ConfigureAwait(false);
                break;
        }
        return removed;
    }

    public Task ClearWorkingAsync(Guid? sessionId, CancellationToken ct = default)
    {
        if (sessionId.HasValue)
            _working.Remove(i => i.SessionId == sessionId);
        else
            _working.Clear();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyDictionary<MemoryKind, int>> GetCountsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<MemoryKind, int>
        {
            [MemoryKind.Working] = _working.Count
        };
        foreach (var kind in new[] { MemoryKind.Episodic, MemoryKind.Semantic, MemoryKind.Perceptual })
            result[kind] = (await _store.ListAsync(kind, ct).ConfigureAwait(false)).Count;
        return result;
    }
}
