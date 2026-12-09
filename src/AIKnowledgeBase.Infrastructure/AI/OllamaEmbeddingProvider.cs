namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>本地 Embedding：走 Ollama /api/embed，模型默认 bge-m3（可由配置覆盖）。</summary>
public sealed class OllamaEmbeddingProvider : IEmbeddingProvider
{
    private readonly OllamaClient _client;
    private readonly string _model;

    public EmbeddingKind Kind => EmbeddingKind.Local;

    public OllamaEmbeddingProvider(OllamaClient client, string model = "bge-m3:latest")
    {
        _client = client;
        _model = model;
    }

    public Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
        => _client.EmbedAsync(_model, texts as IReadOnlyList<string> ?? texts.ToList(), ct);
}
