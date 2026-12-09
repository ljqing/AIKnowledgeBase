namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;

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

    public static string BuildSystemPrompt(AgentMode mode, bool hasKnowledgeBase, bool hasMemory = false)
    {
        var tools = new List<string>();
        if (hasKnowledgeBase)
            tools.Add("Action: search(检索关键词) — 检索知识库文档");
        if (hasMemory)
            tools.Add("Action: memory({\"action\":\"search\",\"query\":\"关键词\"}) — 检索过往记忆；" +
                      "也可用 \"add\" 记住重要信息（参数 content/memoryType/importance）");
        var tool = tools.Count > 0
            ? "你可以调用以下工具（单独一行）：\n" + string.Join("\n", tools) +
              "\n系统会返回：\nObservation: 工具结果"
            : "当前没有可用的工具，请直接依据问题推理并给出答案。";

        return mode switch
        {
            AgentMode.ReAct => BuildReAct(tool, hasKnowledgeBase || hasMemory),
            AgentMode.PlanAndSolve => BuildPlanAndSolve(tool, hasKnowledgeBase || hasMemory),
            _ => ""
        };
    }

    private static string BuildReAct(string tool, bool hasKnowledgeBase)
    {
        var evidence = hasKnowledgeBase
            ? "回答必须优先依据 Observation 中的资料；资料不足时如实说明，不要编造。"
            : "直接依据问题推理作答。";
        return $"""
            你是一个严谨的问答助手，必须使用 ReAct（推理-行动）范式解决问题。

            严格按下面的格式输出，每一步独占一行，不要输出格式之外的解释：
            {Thought} 你的思考：分析问题、回顾已知信息、决定下一步
            {Action} search(检索关键词)   ← 需要查资料时输出这一行
            {Observation} 上一步工具返回的资料（由系统提供，你不要自己编造）
            …… 上述 Thought / Action / Observation 可以重复多轮……
            {Answer} 最终答案（Markdown 格式）

            工具：
            {tool}

            重要规则：
            1. 每次只输出「一步」：要么一个 Thought，要么一个 Action，要么最终的 Answer。不要一次输出整套流程。
            2. 需要事实时先输出 Action 检索，等系统给出 Observation 后再继续 Thought。
            3. 认为信息已充分时，直接输出 {Answer} 后给出完整答案。
            4. {evidence}
            5. Action 的检索关键词要具体、贴合问题，不要填写「无关」「无」之类内容。
            6. 若连续多次检索仍无结果，停止检索，基于已有信息给出 Answer，并说明资料有限。
            """;
    }

    private static string BuildPlanAndSolve(string tool, bool hasKnowledgeBase)
    {
        var evidence = hasKnowledgeBase
            ? "求解每一步时优先依据 Observation 中的资料；资料不足时如实说明，不要编造。"
            : "直接依据问题推理作答。";
        return $"""
            你是一个严谨的问答助手，必须使用 Plan-and-Solve（先规划后求解）范式解决问题。

            严格按下面的格式输出，每一步独占一行，不要输出格式之外的解释：
            {Plan} 简要说明解题计划
            {Step} 1: 执行第 1 步的推理或求解
            {Step} 2: 执行第 2 步的推理或求解
            …… 按需列出更多步骤……
            {Answer} 最终答案（Markdown 格式，综合各步骤结论）

            工具：
            {tool}

            重要规则：
            1. 先输出 {Plan} 及各 {Step}，不要立刻给出 Answer。
            2. 某一步需要事实时，在该 {Step} 之后单独输出一行 {Action} search(检索关键词)，系统会返回 {Observation}；收到后再继续下一步。
            3. 所有步骤完成后，输出 {Answer} 给出完整答案。
            4. {evidence}
            5. 每次只输出「一步」：一个 Plan、一个 Step、一个 Action 或一个 Answer，不要一次输出全部。
            6. Action 的检索关键词要具体、贴合当前步骤。
            """;
    }

    /// <summary>把检索结果格式化成注入下一轮的 Observation 文本。</summary>
    public static string FormatObservation(
        IReadOnlyList<SearchResult> results,
        int maxChars = 6000)
    {
        if (results.Count == 0)
            return "检索未命中任何资料，请基于已有信息回答或说明资料不足。";

        var sb = new System.Text.StringBuilder();
        foreach (var r in results)
        {
            var chunk = r.Chunk;
            var loc = string.IsNullOrWhiteSpace(chunk.SourceLocation) ? "" : $"（{chunk.SourceLocation}）";
            sb.AppendLine($"[{chunk.DocumentName ?? "文档"}{loc}] {chunk.Content}");
            if (sb.Length > maxChars) break;
        }
        if (sb.Length > maxChars)
        {
            sb.Length = maxChars;
            sb.AppendLine("…（资料已截断）");
        }
        return sb.ToString().TrimEnd();
    }
}
