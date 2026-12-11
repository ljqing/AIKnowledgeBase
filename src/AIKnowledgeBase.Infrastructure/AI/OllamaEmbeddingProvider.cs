namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>本地 Embedding：走 Ollama /api/embed，模型默认 bge-m3（可由配置覆盖）。</summary>
public sealed class OllamaEmbeddingProvider : IEmbeddingProvider
{
    private readonly OllamaClient _client;
    private readonly string _model;
    private int _dimensions;

    public EmbeddingKind Kind => EmbeddingKind.Local;

    /// <summary>模型名（bge-m3 为 1024 维，日志与界面会显示）。</summary>
    public string ModelName => _model;

    public int Dimensions => _dimensions;

    public OllamaEmbeddingProvider(OllamaClient client, string model = "bge-m3:latest")
    {
        _client = client;
        _model = model;
    }

    public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var vectors = await _client.EmbedAsync(
            _model, texts as IReadOnlyList<string> ?? texts.ToList(), ct);

        var dim = vectors.FirstOrDefault(v => v is { Length: > 0 })?.Length ?? 0;
        if (dim > 0) _dimensions = dim;
        return vectors;
    }
}
