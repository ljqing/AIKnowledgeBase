namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>文本向量化，本地 Ollama、内置 ONNX 与在线 Provider 各自实现。</summary>
public interface IEmbeddingProvider
{
    EmbeddingKind Kind { get; }

    /// <summary>
    /// 当前向量维度；还没出过向量时为 0。维度只增不减地"读自实际输出"，
    /// 上层据此判断历史向量是否需要重建（不同模型的维度互不兼容）。
    /// </summary>
    int Dimensions => 0;

    Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct);
}
