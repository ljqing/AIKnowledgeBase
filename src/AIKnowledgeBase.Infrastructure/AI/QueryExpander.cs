namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 查询扩展器：MQE（多查询扩展）与 HyDE（假设文档嵌入）。
/// 教程 8.3.5 的实现：用 LLM 生成等价表述/假设答案，提高检索召回与语义匹配。
/// 任何失败都降级为原查询，不阻断主检索流程。
/// </summary>
public sealed class QueryExpander
{
    private readonly IInferenceEngine? _engine;

    public QueryExpander(IInferenceEngine? engine) => _engine = engine;

    /// <summary>是否可用（注入了推理引擎）。</summary>
    public bool IsAvailable => _engine is not null;

    /// <summary>MQE：生成 n 个语义等价的不同表述。</summary>
    public async Task<IReadOnlyList<string>> ExpandAsync(
        string query, int n, CancellationToken ct = default)
    {
        if (_engine is null || n <= 0) return Array.Empty<string>();
        try
        {
            var prompt = $"原始查询：{query}\n请给出{n}个不同表述的查询，每行一个。";
            var text = await CompleteAsync(
                "你是检索查询扩展助手。生成语义等价或互补的多样化查询。使用中文，简短，避免标点。",
                prompt, ct);
            var lines = (text ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim().TrimStart('-', ' ', '\t'))
                .Where(l => l.Length > 0)
                .Distinct()
                .Take(n)
                .ToList();
            return lines;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>HyDE：生成一段假设性答案文档用于检索。</summary>
    public async Task<string?> HypotheticalDocumentAsync(string query, CancellationToken ct = default)
    {
        if (_engine is null) return null;
        try
        {
            var text = await CompleteAsync(
                "根据用户问题，先写一段可能的答案性段落，用于向量检索的查询文档（不要分析过程）。",
                $"问题：{query}\n请直接写一段中等长度、客观、包含关键术语的段落。", ct);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> CompleteAsync(string system, string user, CancellationToken ct)
    {
        if (_engine is null) return null;
        var request = new ChatRequest
        {
            Question = user,
            History = Array.Empty<ChatMessage>(),
            Context = Array.Empty<SearchResult>(),
            SystemPrompt = system
        };
        var sb = new StringBuilder();
        await foreach (var piece in _engine.GenerateAsync(request, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            sb.Append(piece);
        }
        return sb.ToString();
    }
}
