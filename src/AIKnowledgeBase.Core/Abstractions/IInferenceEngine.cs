namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>推理引擎。本地 Ollama 与在线 API 各自实现，流式返回 token。</summary>
public interface IInferenceEngine
{
    EngineKind Kind { get; }

    IAsyncEnumerable<string> GenerateAsync(ChatRequest request, CancellationToken ct);
}

/// <summary>系统凭据存储，用于加密保存 API Key。</summary>
public interface ICredentialStore
{
    Task SaveAsync(string key, string value, CancellationToken ct);

    Task<string?> GetAsync(string key, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);
}
