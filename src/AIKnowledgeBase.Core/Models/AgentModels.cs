namespace AIKnowledgeBase.Core.Models;

using System.Collections.Generic;

/// <summary>回答范式。Direct 为原有单次 RAG；ReAct 与 PlanAndSolve 为多轮 Agent 循环。</summary>
public enum AgentMode
{
    Direct,
    ReAct,
    PlanAndSolve
}

/// <summary>Agent 轨迹中一步的类型。</summary>
public enum AgentStepKind
{
    Thought,
    Action,
    Observation,
    Plan,
    Step,
    Answer,
    Error
}

/// <summary>Agent 轨迹中的一步。Text 在流式过程中持续增长。</summary>
public sealed class AgentStep
{
    public int Id { get; set; }
    public AgentStepKind Kind { get; set; }
    public string Text { get; set; } = "";
    public int Round { get; set; }
    public bool IsStreaming { get; set; }
}

/// <summary>模型请求调用的工具调用。当前仅支持 search（知识库检索）。</summary>
public sealed record AgentAction(string ToolName, string Input);

/// <summary>一轮模型输出的解析结果。</summary>
public sealed record AgentTurnOutput
{
    public List<AgentStep> Steps { get; } = new();
    public AgentAction? Action { get; set; }
    public string? Answer { get; set; }
    public string RawText { get; set; } = "";
}

/// <summary>Agent 编排请求。</summary>
public sealed record AgentRequest
{
    public required string Question { get; init; }
    public required IReadOnlyList<ChatMessage> History { get; init; }
    public required AgentMode Mode { get; init; }
    /// <summary>当前会话 Id：记忆工具据此隔离工作记忆、标注记忆归属。</summary>
    public Guid? SessionId { get; init; }
    /// <summary>为空表示检索全部知识库。</summary>
    public Guid? KnowledgeBaseId { get; init; }
    /// <summary>关闭后模型不再获得 search 工具，按通用知识推理。</summary>
    public bool UseKnowledgeBase { get; init; } = true;
    /// <summary>是否向模型开放 memory 工具（检索/写入过往记忆）。</summary>
    public bool UseMemory { get; init; }
    /// <summary>是否向模型开放 time 工具（获取当前时间）。</summary>
    public bool UseTime { get; init; }
    /// <summary>是否向模型开放 web_search 工具（无头浏览器联网搜索）。</summary>
    public bool UseWebSearch { get; init; }
    /// <summary>是否向模型开放 ip 工具（查询 IP 归属地）。</summary>
    public bool UseIpLookup { get; init; }
    /// <summary>是否向模型开放 weather 工具（城市/地址查天气）。</summary>
    public bool UseWeather { get; init; }
    /// <summary>是否向模型开放 generate_ppt 工具（把结构化大纲生成 .pptx 文件）。</summary>
    public bool UsePpt { get; init; }
    /// <summary>检索到的相关记忆，作为背景注入每轮 system prompt。</summary>
    public string? MemoryPrompt { get; init; }
    /// <summary>启用技能的提示词片段，注入 system prompt 最前面；为空表示没有启用任何技能。</summary>
    public string? SkillPrompt { get; init; }
    /// <summary>
    /// 调用前已完成的知识库检索结果。Direct 模式保留"输入即自动检索"的体验，
    /// 首轮直接注入上下文并计入来源；后续仍可通过 search 工具追加检索。
    /// </summary>
    public IReadOnlyList<SearchResult>? PreloadedContext { get; init; }
    /// <summary>检索时是否启用 MQE / HyDE 扩展。</summary>
    public bool EnableMqe { get; init; }
    public bool EnableHyde { get; init; }
    public int MaxRounds { get; init; } = 6;
    public int TopK { get; init; } = 5;
    /// <summary>是否启用模型原生 Function Calling；关闭后仅使用提示词文本协议。</summary>
    public bool EnableFunctionCalling { get; init; } = true;
}

/// <summary>Agent 编排最终结果。</summary>
public sealed record AgentResult
{
    public required string Answer { get; init; }
    public required IReadOnlyList<AgentStep> Steps { get; init; }
    /// <summary>所有轮次检索命中的并集，用于回答下方的来源标注。</summary>
    public required IReadOnlyList<SearchResult> Context { get; init; }
}

/// <summary>步骤的持久化形式（避免序列化可变 AgentStep 与运行时状态）。</summary>
public sealed record AgentStepDto
{
    public AgentStepKind Kind { get; init; }
    public string Text { get; init; } = "";
    public int Round { get; init; }
}

/// <summary>Agent 编排过程事件，供 UI 实时渲染轨迹。</summary>
public abstract record AgentEvent;

public sealed record AgentStepAdded(AgentStep Step) : AgentEvent;
public sealed record AgentStepDelta(int StepId, string Delta) : AgentEvent;
public sealed record AgentStepFinished(int StepId) : AgentEvent;
public sealed record AgentStatus(string Message) : AgentEvent;
/// <summary>Direct 模式的答案流式片段：不生成推理轨迹，直接写入回答气泡。</summary>
public sealed record AgentAnswerDelta(string Delta) : AgentEvent;
public sealed record AgentFinished(AgentResult Result) : AgentEvent;
