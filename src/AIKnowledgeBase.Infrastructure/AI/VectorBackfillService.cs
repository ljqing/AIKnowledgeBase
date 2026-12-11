namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Persistence;

/// <summary>
/// 向量回填：把「已索引但没有向量」的分块、以及没有向量的记忆补上向量。
/// 用于修复历史上向量化失败（例如本地嵌入服务不可用）留下的数据，
/// 幂等且只处理缺失项，可以每次启动都跑一次。
/// </summary>
public sealed class VectorBackfillService
{
    /// <summary>单批处理的分块 / 记忆条数。</summary>
    private const int BatchSize = 64;
    /// <summary>单次回填的条数上限，避免历史数据异常时占满启动时间。</summary>
    private const int MaxChunksPerRun = 4096;
    private const int MaxMemoriesPerRun = 512;

    /// <summary>维度探测用的短文本。</summary>
    private const string ProbeText = "维度探测";

    private readonly IDocumentStore _store;
    private readonly IVectorStore _vectors;
    private readonly IEmbeddingProvider _embedding;
    private readonly SqliteMemoryStore _memories;
    private readonly IAppLogger _log;

    public VectorBackfillService(
        IDocumentStore store,
        IVectorStore vectors,
        IEmbeddingProvider embedding,
        SqliteMemoryStore memories,
        IAppLogger? logger = null)
    {
        _store = store;
        _vectors = vectors;
        _embedding = embedding;
        _memories = memories;
        _log = logger ?? NullAppLogger.Instance;
    }

    /// <summary>执行一次回填，返回补上的向量条数（分块 + 记忆）。失败只记日志，不抛出。</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var total = 0;
        try
        {
            // 先探一次：既让降级链选出可用来源，也拿到本次会话的向量维度，
            // 后面才能识别"维度不一致的旧向量"（换过嵌入模型的情况）。
            await ProbeAsync(ct);

            total += await BackfillChunksAsync(ct);
            total += await BackfillMemoriesAsync(ct);

            if (total > 0)
                _log.Info("Embedding", Texts.Format("log.embedding.backfilled", total));
        }
        catch (OperationCanceledException)
        {
            // 退出时的取消，不算错误
        }
        catch (Exception ex)
        {
            _log.Warn("Embedding", Texts.Get("log.embedding.backfillFailed"), ex);
        }

        return total;
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        try
        {
            var vectors = await _embedding.EmbedAsync(new[] { ProbeText }, ct);
            if (vectors.Length > 0 && vectors[0].Length > 0)
                _log.Debug("Embedding", Texts.Format("log.embedding.dimensionProbed", vectors[0].Length));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 探测失败说明这一整条降级链都不可用：后面每一步都会抛，直接跳过
            _log.Warn("Embedding", Texts.Get("log.embedding.backfillFailed"), ex);
        }
    }

    private async Task<int> BackfillChunksAsync(CancellationToken ct)
    {
        var dims = _embedding.Dimensions;
        var stale = dims > 0 ? await _store.CountChunksWithStaleVectorAsync(dims, ct) : 0;
        if (stale > 0)
            _log.Info("Embedding", Texts.Format("log.embedding.dimensionRebuilt", stale, dims));

        var filled = 0;
        while (filled < MaxChunksPerRun)
        {
            ct.ThrowIfCancellationRequested();
            var chunks = await _store.ListChunksNeedingVectorAsync(dims, BatchSize, ct);
            if (chunks.Count == 0) break;

            var vectors = await _embedding.EmbedAsync(chunks.Select(c => c.Content), ct);
            if (vectors.Length != chunks.Count)
            {
                _log.Warn("Embedding", Texts.Format("indexing.0204", chunks.Count, vectors.Length));
                break;
            }

            dims = _embedding.Dimensions;
            await _vectors.UpsertAsync(chunks, vectors, ct);
            filled += chunks.Count;
            if (chunks.Count < BatchSize) break;
        }

        // 该文档分块已全部有向量时，「向量化已跳过」的旧提示应当消失。
        // 一条 UPDATE 就能判断，每次启动都跑，避免上次补完后提示还残留。
        var cleared = await _store.ClearVectorWarningsAsync(ct);
        if (cleared > 0)
            _log.Info("Embedding", Texts.Format("log.embedding.warningsCleared", cleared));

        return filled;
    }

    private async Task<int> BackfillMemoriesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var missing = await _memories.ListMissingVectorAsync(MaxMemoriesPerRun, ct);
        if (missing.Count == 0) return 0;

        var vectors = await _embedding.EmbedAsync(missing.Select(m => m.Content), ct);
        if (vectors.Length != missing.Count)
        {
            _log.Warn("Embedding", Texts.Format("indexing.0204", missing.Count, vectors.Length));
            return 0;
        }

        var filled = 0;
        for (var i = 0; i < missing.Count; i++)
        {
            if (await _memories.UpdateVectorAsync(missing[i].Id, vectors[i], ct))
                filled++;
        }
        return filled;
    }
}