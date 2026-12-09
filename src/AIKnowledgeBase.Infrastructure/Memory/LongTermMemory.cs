namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;

/// <summary>
/// 长期记忆（情景 / 语义 / 感知）的统一检索器。
/// 三类共用 SQLite 存储，评分公式按教程为各类型定制：
/// - 情景：(向量×0.8 + 近因×0.2) × 重要性权重
/// - 语义：max(向量, 关键词) × 重要性权重
/// - 感知：与语义相同，额外按 modality 过滤（OCR 文本已写入 Content）
/// 向量不可用时自动降级为词法评分，不阻断检索。
/// </summary>
public sealed class LongTermMemory
{
    private readonly SqliteMemoryStore _store;

    public LongTermMemory(SqliteMemoryStore store) => _store = store;

    /// <summary>检索某类长期记忆。queryVector 为空则走纯词法。</summary>
    public async Task<IReadOnlyList<MemoryHit>> RetrieveAsync(
        MemoryKind kind, MemoryQuery query, float[]? queryVector = null,
        DateTimeOffset? now = null, CancellationToken ct = default)
    {
        var items = await _store.ListAsync(kind, ct);
        if (items.Count == 0) return Array.Empty<MemoryHit>();

        var queryTokens = LexicalScorer.Tokenize(query.Query);
        var docs = items.Select(i => (IReadOnlyList<string>)LexicalScorer.Tokenize(i.Content)).ToList();
        var idf = LexicalScorer.BuildIdf(docs);

        // 向量与词法分数分别算，取较高者（兼容只有其中一种数据的记忆）
        var vectorBlobByIndex = items.Select(i => i.Metadata.TryGetValue("vector", out var v)
            ? TryDecode(v) : Array.Empty<float>()).ToList();

        var hits = new List<MemoryHit>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Importance < query.MinImportance) continue;
            if (item.ConsolidatedTo.HasValue) continue; // 已提升为更高层的记忆不再重复出现在源层
            if (query.SessionId.HasValue && item.SessionId.HasValue && item.SessionId != query.SessionId) continue;
            if (query.Modality is not null &&
                !string.Equals(item.Modality, query.Modality, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.KnowledgeType is not null &&
                !string.Equals(item.KnowledgeType, query.KnowledgeType, StringComparison.OrdinalIgnoreCase)) continue;

            var keyword = queryTokens.Count > 0
                ? LexicalScorer.KeywordCoverage(queryTokens, docs[i]) : 0;
            var tfidf = queryTokens.Count > 0
                ? LexicalScorer.TfidfCosine(queryTokens, docs[i], idf) : 0;
            var lexical = Math.Max(keyword, tfidf);

            var vector = queryVector is { Length: > 0 } && vectorBlobByIndex[i].Length > 0
                ? (float)SqliteVectorStore.CosineSimilarity(queryVector, vectorBlobByIndex[i])
                : 0;

            double relevance;
            if (kind == MemoryKind.Episodic)
            {
                var recency = LexicalScorer.Recency(item.CreatedAt, now: now);
                relevance = (Math.Max(lexical, vector) * 0.8 + recency * 0.2);
            }
            else
            {
                relevance = Math.Max(lexical, vector);
            }
            if (relevance <= 0) continue;

            var score = relevance * LexicalScorer.ImportanceWeight(item.Importance);
            hits.Add(new MemoryHit { Item = item.Touch(), Score = score });
        }

        foreach (var hit in hits) await _store.TouchAsync(hit.Item.Id, ct);
        return hits.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
    }

    private static float[] TryDecode(string base64)
    {
        try { return SqliteVectorStore.Deserialize(Convert.FromBase64String(base64)); }
        catch (FormatException) { return Array.Empty<float>(); }
    }
}
