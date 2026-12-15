namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 本地推理引擎：走 Ollama /api/chat 流式接口，模型由 appsettings 的 inference:localModel 指定。
/// 与 OnlineInferenceEngine 共用 IInferenceEngine 接口，供对话页一键切换。
/// </summary>
public sealed class OllamaInferenceEngine : IInferenceEngine
{
    private readonly OllamaClient _client;
    private readonly string _modelTag;
    private readonly IAppLogger _log;

    public EngineKind Kind => EngineKind.Local;

    public OllamaInferenceEngine(OllamaClient client, string modelTag, IAppLogger? logger = null)
    {
        _client = client;
        _modelTag = modelTag;
        _log = logger ?? NullAppLogger.Instance;
    }

    public async IAsyncEnumerable<string> GenerateAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in GenerateEventsAsync(request, ct).ConfigureAwait(false))
        {
            if (ev is InferenceTextDelta delta)
                yield return delta.Text;
        }
    }

    public async IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_modelTag))
            throw new InvalidOperationException(Texts.Get("ollamainference.0208"));

        _log.Debug("Inference", Texts.Format("log.inference.local", _modelTag));
        var system = BuildSystemPrompt(request);
        var messages = new List<ChatMessage>(request.History);
        if (!string.IsNullOrEmpty(request.Question))
            messages.Add(new ChatMessage { Role = MessageRole.User, Content = request.Question });

        await foreach (var ev in _client.ChatEventsAsync(_modelTag, messages, ct, system, request.Tools)
                           .ConfigureAwait(false))
            yield return ev;
    }

    /// <summary>系统提示 + 检索片段，作为 Ollama system role 发送。</summary>
    private static string? BuildSystemPrompt(ChatRequest request)
    {
        var system = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            system.AppendLine(request.SystemPrompt);
        if (request.Context.Count > 0)
        {
            system.AppendLine();
            system.AppendLine(Texts.Get("ollamainference.0209"));
            for (var i = 0; i < request.Context.Count; i++)
            {
                var chunk = request.Context[i].Chunk;
                var loc = string.IsNullOrWhiteSpace(chunk.SourceLocation) ? "" : $"（{chunk.SourceLocation}）";
                system.AppendLine(Texts.Format("ollamainference.0210", i + 1, chunk.DocumentName ?? Texts.Get("common.defaultDocument"), loc, chunk.Content));
            }
        }
        return system.Length > 0 ? system.ToString().TrimEnd() : null;
    }
}
