namespace AIKnowledgeBase.Core.Abstractions;

using System.Runtime.CompilerServices;
using AIKnowledgeBase.Core.Models;

/// <summary>推理引擎。本地 Ollama 与在线 API 各自实现，流式返回 token。</summary>
public interface IInferenceEngine
{
    EngineKind Kind { get; }

    IAsyncEnumerable<string> GenerateAsync(ChatRequest request, CancellationToken ct);

    /// <summary>
    /// 结构化流式事件：普通文本增量与原生函数调用请求。
    /// 默认实现把非结构化引擎的 token 包装成文本增量，保持旧引擎兼容。
    /// </summary>
    async IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var token in GenerateAsync(request, ct).ConfigureAwait(false))
            yield return new InferenceTextDelta(token);
    }
}

/// <summary>系统凭据存储，用于加密保存 API Key。</summary>
public interface ICredentialStore
{
    Task SaveAsync(string key, string value, CancellationToken ct);

    Task<string?> GetAsync(string key, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);
}
