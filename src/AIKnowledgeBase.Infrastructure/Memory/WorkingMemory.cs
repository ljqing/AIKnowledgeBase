namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Models;

/// <summary>
/// 工作记忆：纯内存、容量有限、TTL 自动清理。
/// 检索采用词法混合评分（双字词命中 + TF-IDF），再乘时间衰减与重要性权重。
/// TTL 按"最后一次访问"计算：会话持续进行时，上下文不会因为超过固定时长被整段清空。
/// </summary>
public sealed class WorkingMemory
{
    private readonly MemoryConfig _config;
    private readonly List<MemoryItem> _items = new();

    public WorkingMemory(MemoryConfig? config = null) => _config = config ?? new MemoryConfig();

    public int Count { get { Expire(); return _items.Count; } }

    public Guid Add(MemoryItem item, DateTimeOffset? now = null)
    {
        Expire(now);
        if (_items.Count >= _config.WorkingMemoryCapacity)
        {
            // 淘汰优先级最低者：重要性最小，同分取最旧
            var victim = _items
                .OrderBy(i => i.Importance)
                .ThenBy(i => i.CreatedAt)
                .First();
            _items.Remove(victim);
        }
        _items.Add(item);
        return item.Id;
    }

    public IReadOnlyList<MemoryHit> Retrieve(MemoryQuery query, DateTimeOffset? now = null)
    {
        Expire(now);
        if (_items.Count == 0) return Array.Empty<MemoryHit>();

        var queryTokens = LexicalScorer.Tokenize(query.Query);
        if (queryTokens.Count == 0) return Array.Empty<MemoryHit>();

        var docs = _items.Select(i => (IReadOnlyList<string>)LexicalScorer.Tokenize(i.Content)).ToList();
        var idf = LexicalScorer.BuildIdf(docs);
        var reference = query.SessionId;
        var accessTime = now ?? DateTimeOffset.Now;

        var hits = new List<MemoryHit>();
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Importance < query.MinImportance) continue;
            if (query.Kinds is { Count: > 0 } && !query.Kinds.Contains(item.Kind)) continue;

            // 工作记忆按会话硬隔离：指定会话时只取本会话；未指定会话时只取会话无关的条目，
            // 避免一个没带会话的检索（如工具调用参数缺失）把别的会话内容捞出来
            if (reference.HasValue)
            {
                if (item.SessionId.HasValue && item.SessionId != reference) continue;
            }
            else if (item.SessionId.HasValue) continue;

            var baseRelevance = LexicalScorer.Relevance(queryTokens, docs[i], idf);
            if (baseRelevance <= 0 || baseRelevance < query.MinScore) continue;

            var decay = LexicalScorer.TimeDecay(item.LastAccessedAt,
                _config.WorkingHalfLifeMinutes, now);
            var score = baseRelevance * decay * LexicalScorer.ImportanceWeight(item.Importance);
            // 记录是不可变 record：必须把 Touch 结果写回列表，否则访问时间/次数只改了副本，
            // TTL 续期与衰减都看不到"刚被用过"
            var touched = item.Touch(accessTime);
            _items[i] = touched;
            hits.Add(new MemoryHit { Item = touched, Score = score });
        }

        return hits.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
    }

    /// <summary>按"最后一次访问"判断是否过期：仍在使用的会话不会被时间切断上下文。</summary>
    public IReadOnlyList<MemoryItem> ListExpired(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.Now).AddMinutes(-_config.WorkingMemoryTtlMinutes);
        return _items.Where(i => i.LastAccessedAt < cutoff).ToList();
    }

    public IReadOnlyList<MemoryItem> ListAll() => _items.ToList();

    public IReadOnlyList<MemoryItem> Remove(Func<MemoryItem, bool> predicate)
    {
        var removed = _items.Where(predicate).ToList();
        foreach (var item in removed) _items.Remove(item);
        return removed;
    }

    public bool RemoveById(Guid id)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        return item is not null && _items.Remove(item);
    }

    public MemoryItem? Get(Guid id) => _items.FirstOrDefault(i => i.Id == id);

    public void Clear() => _items.Clear();

    private void Expire(DateTimeOffset? now = null)
    {
        var expired = ListExpired(now);
        foreach (var item in expired) _items.Remove(item);
    }
}