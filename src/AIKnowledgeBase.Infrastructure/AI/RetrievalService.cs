namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Core;

/// <summary>
/// 检索编排（教程 8.3 升级版 + 多级召回降级）：
/// - 常规路径：向量优先、按门槛过滤，全部不达标时降级关键词；开启 MQE/HyDE 时做 RRF 融合。
/// - 降级阶梯：常规零命中时，放宽门槛 + 向量/关键词双路候选融合 + 查询精简变体，
///   必要时借用查询扩展器再召回一轮，显著提高长问句/弱相关向量的召回率。
/// - 全程仍要求 score &gt; 0 且达到（放宽后的）门槛，无关问题不会误报来源。
/// Embedding 不可用或网络断开时降级词法检索，不阻断问答。
/// </summary>
public sealed class RetrievalService : IRetrievalService
{
    /// <summary>向量余弦相似度默认门槛：低于此值视为无关，不进入上下文。</summary>
    public const double DefaultVectorMinScore = 0.35;

    /// <summary>关键词命中率默认门槛：低于此值视为无关，不进入上下文。</summary>
    public const double DefaultKeywordMinScore = 0.35;

    /// <summary>降级阶梯的默认放宽门槛（仍要求 score &gt; 0）。</summary>
    public const double DefaultRelaxedMinScore = 0.15;

    /// <summary>
    /// 可展示为"来源"的门槛。降级召回（0.15）命中只作为模型参考上下文，
    /// 分数低于常规门槛时不足以称为引用，避免无关问题下方出现误导性来源。
    /// </summary>
    public const double CitationMinScore = DefaultKeywordMinScore;

    /// <summary>
    /// 过滤出够格作为引用来源的命中。检索可放宽到 0.15 提高召回，
    /// 但来源标注必须达到 0.35，防止弱相关片段冒充引用。
    /// </summary>
    public static IReadOnlyList<SearchResult> Citable(IEnumerable<SearchResult> results)
        => results.Where(r => r.Score >= CitationMinScore).ToList();

    /// <summary>RRF 平滑常数（教程常用 60）。</summary>
    public const int RrfK = 60;

    /// <summary>查询精简时剔除的疑问词/礼貌词/标点；保留"的/是/有"等虚词以免破坏词元。</summary>
    private static readonly string[] QueryNoise =
    {
        "请问", "帮我", "告诉我", "我想知道", "能不能", "可不可以", "麻烦", "一下", "关于",
        "怎么", "怎样", "如何", "什么", "哪些", "哪个", "为什么", "是否", "有没有",
        "吗", "呢", "啊",
        "？", "?", "，", ",", "、", "。", ".", " ", "\t", "\n", "\r"
    };

    private readonly IVectorStore _vectors;
    private readonly IDocumentStore _store;
    private readonly IEmbeddingProvider? _embedding;
    private readonly QueryExpander? _expander;
    private readonly int _topK;
    private readonly IAppLogger _log;
    private readonly bool _fallbackEnabled;
    private readonly double _relaxedMinScore;
    private readonly bool _autoExpansion;

    public RetrievalService(
        IVectorStore vectors,
        IDocumentStore store,
        IEmbeddingProvider? embedding = null,
        int topK = 5,
        QueryExpander? expander = null,
        IAppLogger? logger = null,
        bool fallbackEnabled = true,
        double relaxedMinScore = DefaultRelaxedMinScore,
        bool autoExpansion = true)
    {
        _vectors = vectors;
        _store = store;
        _embedding = embedding;
        _expander = expander;
        _topK = topK;
        _log = logger ?? NullAppLogger.Instance;
        _fallbackEnabled = fallbackEnabled;
        _relaxedMinScore = relaxedMinScore > 0 ? relaxedMinScore : DefaultRelaxedMinScore;
        _autoExpansion = autoExpansion;
    }

    public async Task<IReadOnlyList<SearchResult>> RetrieveAsync(
        string question,
        RetrievalScope scope,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(question)) return Array.Empty<SearchResult>();

        var kbId = scope.KnowledgeBaseIds.Count == 1 ? scope.KnowledgeBaseIds[0] : (Guid?)null;
        var topK = scope.TopK > 0 ? scope.TopK : _topK;

        var primary = await RetrievePrimaryAsync(question, scope, kbId, topK, ct).ConfigureAwait(false);
        if (primary.Count > 0 || !_fallbackEnabled || !scope.AllowFallback || scope.MinScore == 0)
        {
            _log.Debug("Retrieval", Texts.Format("log.retrieval.done", primary.Count));
            return primary;
        }

        var relaxed = await RetrieveRelaxedAsync(question, scope, kbId, topK, ct).ConfigureAwait(false);
        _log.Info("Retrieval", Texts.Format("log.retrieval.fallback", relaxed.Count));
        return relaxed;
    }

    /// <summary>常规检索：原查询走向量优先；显式开启 MQE/HyDE 时做多查询 RRF 融合。</summary>
    private async Task<IReadOnlyList<SearchResult>> RetrievePrimaryAsync(
        string question, RetrievalScope scope, Guid? kbId, int topK, CancellationToken ct)
    {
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

        var fused = new Dictionary<Guid, (double Rrf, double Raw, SearchResult Result)>();
        foreach (var q in queries)
        {
            ct.ThrowIfCancellationRequested();
            var (vectorHits, keywordHits) = await CollectCandidatesAsync(q, scope, kbId, poolSize, ct);
            Fuse(vectorHits, fused);
            Fuse(keywordHits, fused);
        }

        var minScore = scope.MinScore ?? DefaultKeywordMinScore;
        return ApplyTagFilter(fused.Values
            .Where(x => x.Raw >= minScore)
            .OrderByDescending(x => x.Rrf)
            .ThenByDescending(x => x.Raw)
            .Take(topK)
            .Select(x => x.Result with { Score = x.Raw })
            .ToList(), scope.Tags);
    }

    /// <summary>
    /// 降级阶梯：常规零命中时启动。放宽门槛、双路召回并 RRF 融合，
    /// 同时加入"去疑问词后的精简查询"与可选查询扩展，专治长问句命中率被稀释的问题。
    /// </summary>
    private async Task<IReadOnlyList<SearchResult>> RetrieveRelaxedAsync(
        string question, RetrievalScope scope, Guid? kbId, int topK, CancellationToken ct)
    {
        var minScore = scope.RelaxedMinScore ?? _relaxedMinScore;
        var poolSize = Math.Max(topK * Math.Max(2, scope.CandidatePoolMultiplier), 20);
        var relaxedScope = scope with { MinScore = minScore };

        var queries = new List<string> { question };
        var trimmed = TrimQuery(question);
        if (!string.IsNullOrWhiteSpace(trimmed) &&
            !string.Equals(trimmed, question, StringComparison.Ordinal))
            queries.Add(trimmed);

        if (_autoExpansion && scope.AllowAutoExpansion && _expander?.IsAvailable == true)
        {
            try
            {
                var expansions = await _expander.ExpandAsync(question, 2, ct).ConfigureAwait(false);
                foreach (var q in expansions.Where(q => !string.IsNullOrWhiteSpace(q)).Take(2))
                    queries.Add(q.Trim());
            }
            catch (Exception ex)
            {
                // 查询扩展失败不影响本地双路召回
                _log.Debug("Retrieval", Texts.Get("log.retrieval.expansionFailed"), ex);
            }
        }

        queries = queries.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList();

        var fused = new Dictionary<Guid, (double Rrf, double Raw, SearchResult Result)>();
        foreach (var q in queries)
        {
            ct.ThrowIfCancellationRequested();
            var (vectorHits, keywordHits) =
                await CollectCandidatesAsync(q, relaxedScope, kbId, poolSize, ct).ConfigureAwait(false);
            Fuse(vectorHits, fused);
            Fuse(keywordHits, fused);
        }

        return ApplyTagFilter(fused.Values
            .Where(x => x.Raw > 0 && x.Raw >= minScore)
            .OrderByDescending(x => x.Rrf)
            .ThenByDescending(x => x.Raw)
            .Take(topK)
            .Select(x => x.Result with { Score = x.Raw })
            .ToList(), scope.Tags);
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
            catch (Exception ex)
            {
                // Embedding 不可用 → 降级关键词检索
                _log.Warn("Retrieval", Texts.Get("log.retrieval.embeddingFallback"), ex);
            }
        }

        return await KeywordSearchAsync(question, kbId, scope, topK, ct);
    }

    /// <summary>为一个查询分别收集向量候选与关键词候选（扩展/降级检索共用）。</summary>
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
            catch (Exception ex)
            {
                _log.Debug("Retrieval", Texts.Get("log.retrieval.embeddingFallback"), ex);
            }
        }
        var keywordHits = await KeywordSearchAsync(query, kbId, scope, poolSize, ct);
        return (vectorHits, keywordHits);
    }

    private async Task<IReadOnlyList<SearchResult>> KeywordSearchAsync(
        string question, Guid? kbId, RetrievalScope scope, int topK, CancellationToken ct)
    {
        var tokens = Tokenize(question);
        if (tokens.Count == 0) return Array.Empty<SearchResult>();

        // 优先走 FTS5：先按 bm25 取一批候选，再用同一套 Score 口径重排并卡阈值，
        // 这样命中判定与阈值语义保持不变，只是不再对全表逐块现场分词。
        var candidates = await SearchCandidatesAsync(question, kbId, topK, ct);

        var scored = new List<SearchResult>();
        foreach (var chunk in candidates)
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

    /// <summary>
    /// 关键词候选集：FTS 索引可用时取排序后的前若干条，否则退回全表扫描。
    /// 候选数取 topK 的 40 倍（下限 200），给重排和阈值过滤留出余量。
    /// </summary>
    private async Task<IReadOnlyList<TextChunk>> SearchCandidatesAsync(
        string question, Guid? kbId, int topK, CancellationToken ct)
    {
        var limit = Math.Max(200, topK * 40);
        var match = TextTokenizer.BuildMatchQuery(question);
        if (match is not null)
        {
            try
            {
                var hits = await _store.SearchChunksByKeywordsAsync(match, kbId, limit, ct);
                if (hits is not null) return hits;
            }
            catch (Exception ex)
            {
                _log.Debug("Retrieval", Texts.Get("log.retrieval.ftsFallback"), ex);
            }
        }

        var chunks = await _store.ListChunksAsync(kbId ?? Guid.Empty, ct);
        if (chunks.Count == 0 && kbId is null)
        {
            var kbs = await _store.ListKnowledgeBasesAsync(ct);
            var all = new List<TextChunk>();
            foreach (var kb in kbs)
                all.AddRange(await _store.ListChunksAsync(kb.Id, ct));
            chunks = all;
        }
        return chunks;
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

    /// <summary>去掉疑问词与标点，得到更贴近文档措辞的第二路查询。</summary>
    public static string TrimQuery(string question)
    {
        var text = question;
        foreach (var noise in QueryNoise)
            text = text.Replace(noise, "");
        return text.Trim();
    }

    /// <summary>中文 bigram + 英文词元切分。公开便于回归验证。</summary>
    public static List<string> Tokenize(string text) => TextTokenizer.Tokenize(text);

    /// <summary>查询词元在文档词元中的命中率（带词频饱和，避免长文档刷分）。公开便于回归验证。</summary>
    public static double Score(List<string> queryTokens, List<string> contentTokens)
    {
        var querySet = queryTokens.Distinct().ToList();
        var contentSet = new HashSet<string>(contentTokens);
        var hits = querySet.Count(t => contentSet.Contains(t));
        if (hits == 0) return 0;

        var frequencyBoost = Math.Min(1.0, querySet.Sum(t => contentTokens.Count(x => x == t)) / (double)(querySet.Count * 5));
        return hits / (double)querySet.Count + frequencyBoost * 0.1;
    }
}
