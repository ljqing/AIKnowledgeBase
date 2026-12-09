namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>向量索引存取。默认实现基于 SQLite + sqlite-vec，接口预留替换空间。</summary>
public interface IVectorStore
{
    Task UpsertAsync(
        IReadOnlyList<TextChunk> chunks,
        IReadOnlyList<float[]> vectors,
        CancellationToken ct);

    Task<IReadOnlyList<SearchResult>> SearchAsync(
        float[] query,
        int topK,
        Guid? knowledgeBaseId,
        CancellationToken ct);

    Task DeleteByDocumentAsync(Guid documentId, CancellationToken ct);
}
