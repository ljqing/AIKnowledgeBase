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
    Task DeleteChunksAsync(Guid documentId, CancellationToken ct);
}
