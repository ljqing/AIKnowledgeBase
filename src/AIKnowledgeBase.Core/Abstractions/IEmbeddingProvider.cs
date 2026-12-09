namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>文本向量化，本地 Ollama 与在线 Provider 各自实现。</summary>
public interface IEmbeddingProvider
{
    EmbeddingKind Kind { get; }

    Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct);
}
