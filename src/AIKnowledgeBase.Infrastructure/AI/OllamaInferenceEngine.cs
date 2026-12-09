namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 本地推理引擎：走 Ollama /api/chat 流式接口，模型由 appsettings 的 inference:localModel 指定。
/// 与 OnlineInferenceEngine 共用 IInferenceEngine 接口，供对话页一键切换。
/// </summary>
public sealed class OllamaInferenceEngine : IInferenceEngine
{
    private readonly OllamaClient _client;
    private readonly string _modelTag;

    public EngineKind Kind => EngineKind.Local;

    public OllamaInferenceEngine(OllamaClient client, string modelTag)
    {
        _client = client;
        _modelTag = modelTag;
    }

    public async IAsyncEnumerable<string> GenerateAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_modelTag))
            throw new InvalidOperationException("未配置本地模型，请在 appsettings.json 设置 inference:localModel");

        var system = BuildSystemPrompt(request);
        var messages = new List<ChatMessage>(request.History)
        {
            new() { Role = MessageRole.User, Content = request.Question }
        };

        await foreach (var token in _client.ChatAsync(_modelTag, messages, ct, system).ConfigureAwait(false))
            yield return token;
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
            system.AppendLine("以下是从知识库检索到的参考资料，请据此回答；若资料不足以回答，请如实说明。");
            for (var i = 0; i < request.Context.Count; i++)
            {
                var chunk = request.Context[i].Chunk;
                var loc = string.IsNullOrWhiteSpace(chunk.SourceLocation) ? "" : $"（{chunk.SourceLocation}）";
                system.AppendLine($"[{i + 1}] {chunk.DocumentName ?? "文档"}{loc}：{chunk.Content}");
            }
        }
        return system.Length > 0 ? system.ToString().TrimEnd() : null;
    }
}
