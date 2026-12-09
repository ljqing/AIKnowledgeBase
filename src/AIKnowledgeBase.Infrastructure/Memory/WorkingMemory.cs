namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Models;

/// <summary>
/// 工作记忆：纯内存、容量有限、TTL 自动清理。
/// 检索采用教程的"词法混合评分"：TF-IDF(0.7) + 关键词(0.3)，再乘时间衰减与重要性权重。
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

        var hits = new List<MemoryHit>();
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Importance < query.MinImportance) continue;
            if (reference.HasValue && item.SessionId.HasValue && item.SessionId != reference) continue;
            if (query.Kinds is { Count: > 0 } && !query.Kinds.Contains(item.Kind)) continue;

            var tfidf = LexicalScorer.TfidfCosine(queryTokens, docs[i], idf);
            var keyword = LexicalScorer.KeywordCoverage(queryTokens, docs[i]);
            var baseRelevance = tfidf > 0 ? tfidf * 0.7 + keyword * 0.3 : keyword;
            if (baseRelevance <= 0) continue;

            var decay = LexicalScorer.TimeDecay(item.CreatedAt, _config.WorkingHalfLifeMinutes, now);
            var score = baseRelevance * decay * LexicalScorer.ImportanceWeight(item.Importance);
            hits.Add(new MemoryHit { Item = item.Touch(), Score = score });
        }

        return hits.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
    }

    public IReadOnlyList<MemoryItem> ListExpired(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.Now).AddMinutes(-_config.WorkingMemoryTtlMinutes);
        return _items.Where(i => i.CreatedAt < cutoff).ToList();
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
