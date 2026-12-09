namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;

/// <summary>
/// 检索编排（教程 8.3 升级版）：
/// - 默认路径与旧版一致：向量优先、按门槛过滤；全部不达标时降级关键词。
/// - 开启 MQE / HyDE 时：扩展查询 → 每个查询并行收集向量与关键词候选 →
///   RRF（Reciprocal Rank Fusion）融合 → 门槛过滤 → TopK 截断。
/// Embedding 不可用或网络断开时全程降级词法检索，不阻断问答。
/// </summary>
public sealed class RetrievalService : IRetrievalService
{
    /// <summary>向量余弦相似度默认门槛：低于此值视为无关，不进入上下文。</summary>
    public const double DefaultVectorMinScore = 0.35;

    /// <summary>关键词命中率默认门槛：低于此值视为无关，不进入上下文。</summary>
    public const double DefaultKeywordMinScore = 0.35;

    /// <summary>RRF 平滑常数（教程常用 60）。</summary>
    public const int RrfK = 60;

    private readonly IVectorStore _vectors;
    private readonly IDocumentStore _store;
    private readonly IEmbeddingProvider? _embedding;
    private readonly QueryExpander? _expander;
    private readonly int _topK;

    public RetrievalService(
        IVectorStore vectors,
        IDocumentStore store,
        IEmbeddingProvider? embedding = null,
        int topK = 5,
        QueryExpander? expander = null)
    {
        _vectors = vectors;
        _store = store;
        _embedding = embedding;
        _expander = expander;
        _topK = topK;
    }

    public async Task<IReadOnlyList<SearchResult>> RetrieveAsync(
        string question,
        RetrievalScope scope,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) return Array.Empty<SearchResult>();

        var kbId = scope.KnowledgeBaseIds.Count == 1 ? scope.KnowledgeBaseIds[0] : (Guid?)null;
        var topK = scope.TopK > 0 ? scope.TopK : _topK;
        var expand = (scope.EnableMqe || scope.EnableHyde) && _expander?.IsAvailable == true;

        if (!expand)
            return ApplyTagFilter(await RetrieveSingleAsync(question, scope, kbId, topK, ct), scope.Tags);

        // 扩展检索：原查询 + MQE 变体 + HyDE 假设文档
        var queries = new List<string> { question };
        if (scope.EnableMqe)
            queries.AddRange(await _expander!.ExpandAsync(question, scope.MqeExpansions, ct));
        if (scope.EnableHyde)
        {
            var hyde = await _expander!.HypotheticalDocumentAsync(question, ct);
            if (!string.IsNullOrWhiteSpace(hyde)) queries.Add(hyde);
        }
        queries = queries.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList();

        var multiplier = Math.Max(1, scope.CandidatePoolMultiplier);
        var poolSize = Math.Max(topK * multiplier, 20);

        // chunkId → (融合分, 最佳原始分, 结果)
        var fused = new Dictionary<Guid, (double Rrf, double Raw, SearchResult Result)>();
        foreach (var q in queries)
        {
            ct.ThrowIfCancellationRequested();
            var (vectorHits, keywordHits) = await CollectCandidatesAsync(q, scope, kbId, poolSize, ct);
            Fuse(vectorHits, fused);
            Fuse(keywordHits, fused);
        }

        var minScore = scope.MinScore ?? DefaultKeywordMinScore;
        var results = fused.Values
            .Where(x => x.Raw >= minScore)
            .OrderByDescending(x => x.Rrf)
            .ThenByDescending(x => x.Raw)
            .Take(topK)
            .Select(x => x.Result with { Score = x.Raw })
            .ToList();
        return ApplyTagFilter(results, scope.Tags);
    }

    /// <summary>单查询检索（旧行为）：向量命中门槛内则直接返回，否则降级关键词。</summary>
    private async Task<IReadOnlyList<SearchResult>> RetrieveSingleAsync(
        string question, RetrievalScope scope, Guid? kbId, int topK, CancellationToken ct)
    {
        if (_embedding is not null)
        {
            try
            {
                var queryVectors = await _embedding.EmbedAsync(new[] { question }, ct);
                if (queryVectors.Length > 0 && queryVectors[0].Length > 0)
                {
                    var vectorResults = await _vectors.SearchAsync(queryVectors[0], topK, kbId, ct);
                    // 向量库只会返回 TopK 个"最相似"片段，即使全部不相关也非零。
                    // 必须按相关性门槛过滤，否则无关问题也会带上来源。
                    var relevant = vectorResults
                        .Where(r => r.Score >= (scope.MinScore ?? DefaultVectorMinScore))
                        .ToList();
                    if (relevant.Count > 0) return relevant;
                    // 向量命中全部低于门槛：继续走关键词降级
                }
            }
            catch
            {
                // Embedding 不可用 → 降级关键词检索
            }
        }

        return await KeywordSearchAsync(question, kbId, scope, topK, ct);
    }

    /// <summary>为一个查询分别收集向量候选与关键词候选（扩展检索用）。</summary>
    private async Task<(IReadOnlyList<SearchResult> Vector, IReadOnlyList<SearchResult> Keyword)>
        CollectCandidatesAsync(string query, RetrievalScope scope, Guid? kbId, int poolSize, CancellationToken ct)
    {
        IReadOnlyList<SearchResult> vectorHits = Array.Empty<SearchResult>();
        if (_embedding is not null)
        {
            try
            {
                var vectors = await _embedding.EmbedAsync(new[] { query }, ct);
                if (vectors.Length > 0 && vectors[0].Length > 0)
                {
                    vectorHits = (await _vectors.SearchAsync(vectors[0], poolSize, kbId, ct))
                        .Where(r => r.Score >= (scope.MinScore ?? DefaultVectorMinScore))
                        .ToList();
                }
            }
            catch { /* 降级关键词 */ }
        }
        var keywordHits = await KeywordSearchAsync(query, kbId, scope, poolSize, ct);
        return (vectorHits, keywordHits);
    }

    private async Task<IReadOnlyList<SearchResult>> KeywordSearchAsync(
        string question, Guid? kbId, RetrievalScope scope, int topK, CancellationToken ct)
    {
        var chunks = await _store.ListChunksAsync(kbId ?? Guid.Empty, ct);
        if (chunks.Count == 0 && kbId is null)
        {
            var kbs = await _store.ListKnowledgeBasesAsync(ct);
            var all = new List<TextChunk>();
            foreach (var kb in kbs)
                all.AddRange(await _store.ListChunksAsync(kb.Id, ct));
            chunks = all;
        }

        var tokens = Tokenize(question);
        if (tokens.Count == 0) return Array.Empty<SearchResult>();

        var scored = new List<SearchResult>();
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            var contentTokens = Tokenize(chunk.Content);
            if (contentTokens.Count == 0) continue;
            var score = Score(tokens, contentTokens);
            if (score > 0 && score >= (scope.MinScore ?? DefaultKeywordMinScore))
                scored.Add(new SearchResult { Chunk = chunk, Score = score });
        }
        return scored.OrderByDescending(s => s.Score).Take(topK).ToList();
    }

    /// <summary>RRF 融合：score += 1/(k + rank)，rank 从 1 开始。</summary>
    private static void Fuse(IReadOnlyList<SearchResult> hits,
        Dictionary<Guid, (double Rrf, double Raw, SearchResult Result)> fused)
    {
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var contribution = 1.0 / (RrfK + i + 1);
            fused.TryGetValue(hit.Chunk.Id, out var current);
            fused[hit.Chunk.Id] = (
                current.Rrf + contribution,
                Math.Max(current.Raw, hit.Score),
                hit.Score >= current.Raw ? hit : current.Result);
        }
    }

    private static IReadOnlyList<SearchResult> ApplyTagFilter(
        IReadOnlyList<SearchResult> results, IReadOnlyList<string> tags)
    {
        // 当前 Document 未持久化标签（FR-KB-03 为 P1），标签过滤暂不生效，
        // 保留接口占位，待标签字段落地后按 DocumentId 关联过滤。
        if (tags.Count == 0) return results;
        return results;
    }

    /// <summary>中文 bigram + 英文词元切分。</summary>
    internal static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var buffer = new System.Text.StringBuilder();

        void FlushBuffer()
        {
            if (buffer.Length == 0) return;
            tokens.Add(buffer.ToString().ToLowerInvariant());
            buffer.Clear();
        }

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) && c < 0x4E00)
            {
                buffer.Append(c);
            }
            else
            {
                FlushBuffer();
                if (c >= 0x4E00 && c <= 0x9FFF)
                    tokens.Add(c.ToString()); // 单字作为兜底
            }
        }
        FlushBuffer();

        var cjkChars = text.Where(c => c >= 0x4E00 && c <= 0x9FFF).ToList();
        for (var i = 0; i < cjkChars.Count - 1; i++)
            tokens.Add(string.Concat(cjkChars[i], cjkChars[i + 1]));

        return tokens;
    }

    /// <summary>查询词元在文档词元中的命中率（带词频饱和，避免长文档刷分）。</summary>
    private static double Score(List<string> queryTokens, List<string> contentTokens)
    {
        var querySet = queryTokens.Distinct().ToList();
        var contentSet = new HashSet<string>(contentTokens);
        var hits = querySet.Count(t => contentSet.Contains(t));
        if (hits == 0) return 0;

        var frequencyBoost = Math.Min(1.0, querySet.Sum(t => contentTokens.Count(x => x == t)) / (double)(querySet.Count * 5));
        return hits / (double)querySet.Count + frequencyBoost * 0.1;
    }
}
