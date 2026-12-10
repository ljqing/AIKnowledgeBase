namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;

/// <summary>
/// 长期记忆（情景 / 语义 / 感知）的统一检索器。
/// 三类共用 SQLite 存储，评分按类型定制：
/// - 相关性 = max(词法相关, 向量相关)，词法用双字词命中率 + TF-IDF，向量按余弦门槛归一
/// - 情景：相关性 × 0.8 + 近因 × 0.2；语义 / 感知只取相关性
/// - 再乘重要性权重，并做相关性门槛（<see cref="MemoryQuery.MinScore"/>）
/// 向量不可用时自动降级为词法评分，不阻断检索。
/// </summary>
public sealed class LongTermMemory
{
    private readonly SqliteMemoryStore _store;
    private readonly MemoryConfig _config;

    public LongTermMemory(SqliteMemoryStore store, MemoryConfig? config = null)
    {
        _store = store;
        _config = config ?? new MemoryConfig();
    }

    /// <summary>检索某类长期记忆。queryVector 为空则走纯词法。</summary>
    public async Task<IReadOnlyList<MemoryHit>> RetrieveAsync(
        MemoryKind kind, MemoryQuery query, float[]? queryVector = null,
        DateTimeOffset? now = null, CancellationToken ct = default)
    {
        // 过滤条件下推到 SQL：只取够重要、未被整合的候选
        var items = await _store.ListAsync(kind, query.MinImportance,
            excludeConsolidated: true, ct: ct).ConfigureAwait(false);
        if (items.Count == 0) return Array.Empty<MemoryHit>();

        var queryTokens = LexicalScorer.Tokenize(query.Query);
        var docs = items.Select(i => (IReadOnlyList<string>)LexicalScorer.Tokenize(i.Content)).ToList();
        var idf = LexicalScorer.BuildIdf(docs);

        var hits = new List<MemoryHit>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (query.Modality is not null &&
                !string.Equals(item.Modality, query.Modality, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.KnowledgeType is not null &&
                !string.Equals(item.KnowledgeType, query.KnowledgeType, StringComparison.OrdinalIgnoreCase)) continue;

            var lexical = queryTokens.Count > 0
                ? LexicalScorer.Relevance(queryTokens, docs[i], idf) : 0;
            var semantic = VectorRelevance(item.Vector, queryVector, query.MinVectorSimilarity);

            // 无任何相关性信号：既没有词法重叠、向量也低于门槛 → 不召回。
            // 旧实现靠"近因加成"保证 relevance > 0，导致任何新记忆都会被塞进提示词。
            if (lexical <= 0 && semantic <= 0) continue;

            var relevance = Math.Max(lexical, semantic);
            if (kind == MemoryKind.Episodic)
                relevance = relevance * 0.8 +
                    LexicalScorer.Recency(item.CreatedAt, _config.EpisodicHalfLifeDays, now) * 0.2;

            // 同会话记忆在排序上微微优先，但不做硬隔离
            if (query.SessionId.HasValue && item.SessionId == query.SessionId)
                relevance = Math.Min(1.0, relevance * _config.SameSessionBoost);

            if (relevance < query.MinScore) continue;

            var score = relevance * LexicalScorer.ImportanceWeight(item.Importance);
            hits.Add(new MemoryHit { Item = item.Touch(now ?? DateTimeOffset.Now), Score = score });
        }

        var top = hits.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
        if (top.Count > 0)
        {
            // 只刷新真正返回给调用方的记忆；旧实现把全部候选都 +1，
            // 访问次数被检索本身污染，重要度信号失真且每轮产生 N 次写库
            await _store.TouchManyAsync(top.Select(h => h.Item.Id).ToList(), ct).ConfigureAwait(false);
        }
        return top;
    }

    /// <summary>向量相关性：维度不一致或低于门槛都按 0 处理。</summary>
    private static double VectorRelevance(float[]? itemVector, float[]? queryVector, double gate)
    {
        if (itemVector is not { Length: > 0 } || queryVector is not { Length: > 0 }) return 0;
        if (itemVector.Length != queryVector.Length) return 0;
        var cosine = SqliteVectorStore.CosineSimilarity(queryVector, itemVector);
        return LexicalScorer.NormalizeCosine(cosine, gate);
    }
}