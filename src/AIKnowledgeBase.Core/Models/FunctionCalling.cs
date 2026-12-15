namespace AIKnowledgeBase.Core.Models;

/// <summary>供模型原生函数调用（Function Calling）使用的工具定义。</summary>
public sealed record ToolDefinition
{
    /// <summary>无参数工具使用的默认 JSON Schema。</summary>
    public const string DefaultParametersJson = """{"type":"object","properties":{}}""";

    public required string Name { get; init; }
    public string Description { get; init; } = "";
    /// <summary>JSON Schema 对象文本，描述工具参数。</summary>
    public string ParametersJson { get; init; } = DefaultParametersJson;
}

/// <summary>模型返回的一次工具调用请求。</summary>
public sealed record ToolInvocation
{
    public string Id { get; init; } = "";
    public required string Name { get; init; }
    public string ArgumentsJson { get; init; } = "{}";
}

/// <summary>推理引擎流式事件：文本增量或完整的工具调用。</summary>
public abstract record InferenceEvent;

public sealed record InferenceTextDelta(string Text) : InferenceEvent;

public sealed record InferenceToolCall(ToolInvocation Call) : InferenceEvent;
