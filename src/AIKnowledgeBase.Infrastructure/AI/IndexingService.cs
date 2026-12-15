namespace AIKnowledgeBase.Infrastructure.AI;

using System.Security.Cryptography;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Core;

/// <summary>
/// 索引编排：解析 → 切分 → 向量化 → 落库，逐步上报状态。
/// 单文档失败被隔离并写入 ErrorMessage，不抛出中断批量流程。
/// 向量化失败时降级为"仅文本索引"（关键词检索仍可用），文档标记为 Indexed。
/// </summary>
public sealed class IndexingService
{
    /// <summary>单次向量化请求的分块条数上限。</summary>
    private const int EmbedBatchSize = 16;

    private readonly IDocumentParser _parser;
    private readonly ITextChunker _chunker;
    private readonly IEmbeddingProvider? _embedding;
    private readonly IDocumentStore _store;
    private readonly IVectorStore _vectors;
    private readonly ChunkOptions _options;
    private readonly IAppLogger _log;

    public IndexingService(
        IDocumentParser parser,
        ITextChunker chunker,
        IDocumentStore store,
        IVectorStore vectors,
        IEmbeddingProvider? embedding = null,
        ChunkOptions? options = null,
        IAppLogger? logger = null)
    {
        _parser = parser;
        _chunker = chunker;
        _store = store;
        _vectors = vectors;
        _embedding = embedding;
        _options = options ?? new ChunkOptions();
        _log = logger ?? NullAppLogger.Instance;
    }

    /// <summary>进度回调：状态 + 说明，供 UI 实时展示。</summary>
    public async Task<Document> IndexAsync(
        string filePath,
        Guid knowledgeBaseId,
        IProgress<(DocumentStatus Status, string Message)>? progress = null,
        CancellationToken ct = default,
        bool force = false)
    {
        var fileName = Path.GetFileName(filePath);
        _log.Info("Indexing", Texts.Format("log.index.start", fileName));
        var document = new Document
        {
            KnowledgeBaseId = knowledgeBaseId,
            FileName = fileName,
            FilePath = filePath,
            Status = DocumentStatus.Pending
        };

        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_parser.CanParse(Path.GetExtension(filePath)))
                throw new NotSupportedException(Texts.Format("indexing.0196", Path.GetExtension(filePath)));

            document.FileHash = await ComputeHashAsync(filePath, ct);

            // 增量去重：同知识库内哈希一致则复用旧记录
            var existing = await _store.FindByHashAsync(knowledgeBaseId, document.FileHash, ct);
            if (!force && existing is not null && existing.Status == DocumentStatus.Indexed)
            {
                progress?.Report((DocumentStatus.Indexed, Texts.Get("indexing.0197")));
                return existing;
            }
            if (existing is not null)
            {
                document = existing with { FilePath = filePath, FileName = fileName, ErrorMessage = null };
                await _store.UpdateDocumentAsync(document, ct);
            }
            else
            {
                await _store.CreateDocumentAsync(document, ct);
            }

            progress?.Report((DocumentStatus.Parsing, Texts.Get("indexing.0198")));
            document.Status = DocumentStatus.Parsing;
            await _store.UpdateDocumentAsync(document, ct);
            var parsed = await _parser.ParseAsync(filePath, ct);

            progress?.Report((DocumentStatus.Chunking, Texts.Get("indexing.0199")));
            document.Status = DocumentStatus.Chunking;
            await _store.UpdateDocumentAsync(document, ct);
            var chunks = _chunker.Chunk(parsed, _options);
            var bound = chunks.Select(c => c with
            {
                DocumentId = document.Id,
                KnowledgeBaseId = knowledgeBaseId,
                DocumentName = fileName
            }).ToList();

            // 复用旧记录时，等解析/切分成功后再清旧向量并替换分块：
            // 解析失败时旧分块与向量保持原样，文档仍可检索，不会变成"文本在、向量没了"的半成品
            if (existing is not null)
            {
                // 向量库中的旧向量不会随 SQLite 分块删除，不清理会留下指向已不存在分块的孤儿行
                await _vectors.DeleteByDocumentAsync(document.Id, ct);
            }

            await _store.ReplaceChunksAsync(document.Id, knowledgeBaseId, bound, ct);

            // 向量化失败不阻断：保留文本索引供关键词检索
            progress?.Report((DocumentStatus.Embedding, Texts.Get("indexing.0200")));
            document.Status = DocumentStatus.Embedding;
            await _store.UpdateDocumentAsync(document, ct);

            if (_embedding is not null && bound.Count > 0)
            {
                try
                {
                    // 分批向量化：一篇 150 分块的文档一次性送进模型容易把服务端（Ollama）打挂，
                    // 分批后单次请求体积可控，也能在长文档上尽快产出进度。
                    var vectors = new List<float[]>(bound.Count);
                    for (var start = 0; start < bound.Count; start += EmbedBatchSize)
                    {
                        var slice = bound
                            .Skip(start)
                            .Take(Math.Min(EmbedBatchSize, bound.Count - start))
                            .Select(c => c.Content)
                            .ToList();

                        var part = await _embedding.EmbedAsync(slice, ct);
                        if (part.Length != slice.Count)
                            throw new InvalidOperationException(
                                Texts.Format("indexing.0204", slice.Count, part.Length));

                        vectors.AddRange(part);
                        progress?.Report((DocumentStatus.Embedding,
                            Texts.Format("indexing.0205", Math.Min(start + EmbedBatchSize, bound.Count),
                                bound.Count)));
                    }

                    if (vectors.Count == bound.Count)
                        await _vectors.UpsertAsync(bound, vectors, ct);
                }
                catch (Exception ex)
                {
                    document.ErrorMessage = Texts.Format("indexing.0201", ex.Message);
                    _log.Warn("Indexing", Texts.Get("log.index.embeddingFallback"), ex);
                }
            }
            else
            {
                document.ErrorMessage = Texts.Get("indexing.0202");
            }

            document.Status = DocumentStatus.Indexed;
            document.ChunkCount = bound.Count;
            document.IndexedAt = DateTimeOffset.Now;
            await _store.UpdateDocumentAsync(document, ct);
            progress?.Report((DocumentStatus.Indexed, Texts.Format("indexing.0203", bound.Count)));
            _log.Info("Indexing", Texts.Format("log.index.done", fileName, bound.Count));
            return document;
        }
        catch (Exception ex)
        {
            _log.Error("Indexing", Texts.Format("log.index.failed", fileName), ex);
            document.Status = DocumentStatus.Failed;
            document.ErrorMessage = ex.Message;
            document.IndexedAt = DateTimeOffset.Now;
            try { await _store.UpdateDocumentAsync(document, ct); } catch { /* 隔离次生错误 */ }
            progress?.Report((DocumentStatus.Failed, ex.Message));
            return document;
        }
    }

    public async Task ReindexAsync(Document document,
        IProgress<(DocumentStatus Status, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        _log.Info("Indexing", Texts.Format("log.index.reindex", document.FileName));
        // 先清理旧分块与向量，再走完整索引流程
        await _vectors.DeleteByDocumentAsync(document.Id, ct);
        await _store.DeleteChunksAsync(document.Id, ct);
        // 必须强制重建：否则哈希去重会命中已索引记录并提前返回，导致分块被清空后不再写回
        await IndexAsync(document.FilePath, document.KnowledgeBaseId, progress, ct, force: true);
    }

    private static async Task<string> ComputeHashAsync(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }
}
