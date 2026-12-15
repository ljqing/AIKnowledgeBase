namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core.Models;

/// <summary>知识库与文档的元数据 + 分块持久化。</summary>
public interface IDocumentStore
{
    // 知识库
    Task<IReadOnlyList<KnowledgeBase>> ListKnowledgeBasesAsync(CancellationToken ct);
    Task<KnowledgeBase?> GetKnowledgeBaseAsync(Guid id, CancellationToken ct);
    Task CreateKnowledgeBaseAsync(KnowledgeBase kb, CancellationToken ct);
    Task UpdateKnowledgeBaseAsync(KnowledgeBase kb, CancellationToken ct);
    Task DeleteKnowledgeBaseAsync(Guid id, CancellationToken ct);

    // 文档
    Task<IReadOnlyList<Document>> ListDocumentsAsync(Guid knowledgeBaseId, CancellationToken ct);
    Task<Document?> GetDocumentAsync(Guid id, CancellationToken ct);
    Task<Document?> FindByHashAsync(Guid knowledgeBaseId, string hash, CancellationToken ct);
    Task CreateDocumentAsync(Document document, CancellationToken ct);
    Task UpdateDocumentAsync(Document document, CancellationToken ct);
    Task DeleteDocumentAsync(Guid id, CancellationToken ct);

    // 分块
    Task ReplaceChunksAsync(Guid documentId, Guid knowledgeBaseId,
        IReadOnlyList<TextChunk> chunks, CancellationToken ct);
    Task<IReadOnlyList<TextChunk>> ListChunksAsync(Guid knowledgeBaseId, CancellationToken ct);
    /// <summary>列出还没有向量的分块（历史数据或曾向量化失败），用于回填。</summary>
    Task<IReadOnlyList<TextChunk>> ListChunksMissingVectorAsync(int limit, CancellationToken ct);
    /// <summary>
    /// 列出"需要重建向量"的分块：没有向量，或向量维度与当前嵌入模型不一致（换过模型）。
    /// 维度不一致的向量参与相似度计算只会得到无意义分数，必须按新维度重算。
    /// </summary>
    Task<IReadOnlyList<TextChunk>> ListChunksNeedingVectorAsync(
        int expectedDimensions, int limit, CancellationToken ct);
    /// <summary>统计"有向量但维度不是当前模型维度"的分块数（仅用于日志说明重建规模）。</summary>
    Task<int> CountChunksWithStaleVectorAsync(int expectedDimensions, CancellationToken ct);
    /// <summary>回填完成后清掉"向量化已跳过"的历史提示（对应文档现在已有向量）。返回清理条数。</summary>
    Task<int> ClearVectorWarningsAsync(CancellationToken ct);
    Task DeleteChunksAsync(Guid documentId, CancellationToken ct);

    /// <summary>
    /// 按 FTS5 MATCH 表达式取候选分块（bm25 排序）。
    /// 返回 null 表示关键词索引不可用，调用方应退回全表扫描；空列表表示确实没有命中。
    /// </summary>
    Task<IReadOnlyList<TextChunk>?> SearchChunksByKeywordsAsync(
        string matchQuery, Guid? knowledgeBaseId, int limit, CancellationToken ct);
}
