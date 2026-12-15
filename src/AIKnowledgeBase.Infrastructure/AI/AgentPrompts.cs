namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>ReAct / Plan-and-Solve 的提示词模板与输出标签约定。</summary>
internal static class AgentPrompts
{
    // 输出标签：要求模型严格以此标记每一步，解析器据此切分轨迹
    public const string Thought = "Thought:";
    public const string Action = "Action:";
    public const string Observation = "Observation:";
    public const string Plan = "Plan:";
    public const string Step = "Step";
    public const string Answer = "Answer:";

    /// <summary>
    /// 工具清单由 IToolManager 统一生成，这里只负责按范式套模板。
    /// nativeTools 为 true 时使用原生 Function Calling 引导语（工具定义经 ChatRequest.Tools 下发）。
    /// </summary>
    public static string BuildSystemPrompt(AgentMode mode, string toolPrompt, bool hasEvidenceTools,
        bool nativeTools = false)
        => mode switch
        {
            AgentMode.ReAct => nativeTools
                ? BuildReActNative(hasEvidenceTools)
                : BuildReAct(toolPrompt, hasEvidenceTools),
            AgentMode.PlanAndSolve => nativeTools
                ? BuildPlanAndSolveNative(hasEvidenceTools)
                : BuildPlanAndSolve(toolPrompt, hasEvidenceTools),
            // Direct 由 BuildDirectSystemPrompt 单独构造，避免把 ReAct 轨迹格式带给直接回答
            _ => ""
        };

    /// <summary>
    /// 直接回答模式的 system prompt：不要求任何推理轨迹，答案直接输出；
    /// 但当问题需要实时信息或已有资料不足时，允许按需调用工具。
    /// </summary>
    public static string BuildDirectSystemPrompt(string toolPrompt, bool hasEvidenceTools,
        bool nativeTools = false)
    {
        var evidence = hasEvidenceTools
            ? Texts.Get("agentprompts.0187")
            : Texts.Get("agentprompts.0188");

        return nativeTools
            ? Texts.Render("prompt.direct.native", ("evidence", evidence))
            : Texts.Render("prompt.direct",
                ("toolPrompt", toolPrompt), ("evidence", evidence));
    }

    private static string BuildReActNative(bool hasEvidenceTools)
    {
        var evidence = hasEvidenceTools
            ? Texts.Get("agentprompts.0189")
            : Texts.Get("agentprompts.0190");
        return Texts.Render("prompt.react.native",
            ("Thought", Thought), ("Answer", Answer), ("evidence", evidence));
    }

    private static string BuildPlanAndSolveNative(bool hasEvidenceTools)
    {
        var evidence = hasEvidenceTools
            ? Texts.Get("agentprompts.0191")
            : Texts.Get("agentprompts.0192");
        return Texts.Render("prompt.plan.native",
            ("Plan", Plan), ("Step", Step), ("Answer", Answer), ("evidence", evidence));
    }

    private static string BuildReAct(string tool, bool hasKnowledgeBase)
    {
        var evidence = hasKnowledgeBase
            ? Texts.Get("agentprompts.0189")
            : Texts.Get("agentprompts.0190");
        return Texts.Render("prompt.react",
            ("Thought", Thought), ("Action", Action), ("Observation", Observation),
            ("Answer", Answer), ("tool", tool), ("evidence", evidence));
    }

    private static string BuildPlanAndSolve(string tool, bool hasKnowledgeBase)
    {
        var evidence = hasKnowledgeBase
            ? Texts.Get("agentprompts.0191")
            : Texts.Get("agentprompts.0192");
        return Texts.Render("prompt.plan",
            ("Plan", Plan), ("Step", Step), ("Action", Action), ("Observation", Observation),
            ("Answer", Answer), ("tool", tool), ("evidence", evidence));
    }

    /// <summary>把检索结果格式化成注入下一轮的 Observation 文本。</summary>
    public static string FormatObservation(
        IReadOnlyList<SearchResult> results,
        int maxChars = 6000)
    {
        if (results.Count == 0)
            return Texts.Get("agentprompts.0193");

        var sb = new System.Text.StringBuilder();
        foreach (var r in results)
        {
            var chunk = r.Chunk;
            var loc = string.IsNullOrWhiteSpace(chunk.SourceLocation) ? "" : $"（{chunk.SourceLocation}）";
            sb.AppendLine(Texts.Format("agentprompts.0194",
                chunk.DocumentName ?? Texts.Get("common.defaultDocument"), loc, chunk.Content));
            if (sb.Length > maxChars) break;
        }
        if (sb.Length > maxChars)
        {
            sb.Length = maxChars;
            sb.AppendLine(Texts.Get("agentprompts.0195"));
        }
        return sb.ToString().TrimEnd();
    }
}
