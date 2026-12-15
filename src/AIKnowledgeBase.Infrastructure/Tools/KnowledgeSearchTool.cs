namespace AIKnowledgeBase.Infrastructure.Tools;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Core;

/// <summary>
/// 知识库检索工具：供 Agent 通过 Action: search(关键词) 调用。
/// 检索命中作为 ToolExecutionResult.Sources 返回，供回答下方的来源标注使用。
/// </summary>
public sealed class KnowledgeSearchTool : IAgentTool
{
    private readonly IRetrievalService _retrieval;

    public KnowledgeSearchTool(IRetrievalService retrieval) => _retrieval = retrieval;

    public string Name => "search";

    public string PromptLine(bool direct) => direct
        ? Texts.Get("knowledgesearch.0306")
        : Texts.Get("knowledgesearch.0307");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get(direct ? "tooldesc.search.direct" : "tooldesc.search"),
        ParametersJson = """
            {"type":"object","properties":{"query":{"type":"string","description":"Search keywords or question"}},"required":["query"]}
            """
    };

    public string NormalizeArguments(string argumentsJson)
        => ToolArguments.ExtractText(argumentsJson, "query", "q", "question", "keyword", "keywords", "input");

    public bool IsEnabled(AgentRequest request) => request.UseKnowledgeBase;

    public string StatusText(string input) => Texts.Format("knowledgesearch.0308", input);

    public async Task<ToolExecutionResult> ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
    {
        var scope = new RetrievalScope
        {
            KnowledgeBaseIds = request.KnowledgeBaseId is { } id ? new[] { id } : Array.Empty<Guid>(),
            TopK = request.TopK,
            EnableMqe = request.EnableMqe,
            EnableHyde = request.EnableHyde
        };
        var hits = await _retrieval.RetrieveAsync(input, scope, ct).ConfigureAwait(false);
        return new ToolExecutionResult
        {
            Observation = AgentPrompts.FormatObservation(hits),
            Sources = hits,
            IsRetrieval = true
        };
    }
}
