namespace AIKnowledgeBase.Core.Abstractions;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 工具执行结果：Observation 文本 + 知识库命中（用于回答下方的来源标注）。
/// </summary>
public sealed record ToolExecutionResult
{
    /// <summary>回灌给模型的工具输出。</summary>
    public required string Observation { get; init; }

    /// <summary>检索类工具返回命中的资料块，其余工具为空。</summary>
    public IReadOnlyList<SearchResult> Sources { get; init; } = System.Array.Empty<SearchResult>();

    /// <summary>是否为知识库检索工具（决定是否触发"上一轮无命中"提示）。</summary>
    public bool IsRetrieval { get; init; }

    /// <summary>执行是否失败；失败时 Observation 已包含错误说明。</summary>
    public bool Failed { get; init; }
}

/// <summary>
/// 可被 Agent 统一调度的单个工具。工具自身只声明能力，不关心被哪种范式调用。
/// </summary>
public interface IAgentTool
{
    /// <summary>规范工具名，与 AgentAction.ToolName 对应（大小写不敏感）。</summary>
    string Name { get; }

    /// <summary>写入 system prompt 的一行说明；direct 为直接回答模式的简化措辞。</summary>
    string PromptLine(bool direct);

    /// <summary>供原生函数调用使用的工具定义（名称、描述与参数 JSON Schema）。</summary>
    ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = PromptLine(direct),
        ParametersJson = ToolDefinition.DefaultParametersJson
    };

    /// <summary>
    /// 把原生函数调用的 JSON 参数转换为现有 ExecuteAsync 接受的输入文本。
    /// 默认原样透传，工具可按自己的输入格式覆盖。
    /// </summary>
    string NormalizeArguments(string argumentsJson)
        => string.IsNullOrWhiteSpace(argumentsJson) ? "" : argumentsJson.Trim();

    /// <summary>当前请求是否开放该工具。</summary>
    bool IsEnabled(AgentRequest request);

    /// <summary>工具调用中显示在状态栏的文案。</summary>
    string StatusText(string input);

    /// <summary>执行工具并返回 Observation。</summary>
    Task<ToolExecutionResult> ExecuteAsync(string input, AgentRequest request, CancellationToken ct);
}

/// <summary>
/// 所有 Agent 工具的统一入口：注册、开关判断、提示词生成、状态文案与执行。
/// 新增工具只需注册实现，编排器与提示词无需改动。
/// </summary>
public interface IToolManager
{
    IReadOnlyList<IAgentTool> Tools { get; }

    /// <summary>按名称查找工具，未注册返回 null。</summary>
    IAgentTool? Find(string name);

    /// <summary>工具已注册且在当前请求中开放。</summary>
    bool IsEnabled(string name, AgentRequest request);

    /// <summary>当前请求是否至少开放了一个工具。</summary>
    bool AnyEnabled(AgentRequest request);

    /// <summary>获取调用状态文案。</summary>
    string StatusText(string name, string input);

    /// <summary>按当前请求生成工具清单文本，仅列出开放的工具。</summary>
    string BuildPrompt(AgentRequest request, bool direct);

    /// <summary>按当前请求生成原生函数调用工具定义，仅包含开放的工具。</summary>
    IReadOnlyList<ToolDefinition> GetDefinitions(AgentRequest request, bool direct);

    /// <summary>
    /// 统一执行入口。未注册工具、执行异常均转成 ToolExecutionResult，
    /// 不打断 Agent 循环；取消异常继续向上传播。
    /// </summary>
    Task<ToolExecutionResult> ExecuteAsync(AgentAction action, AgentRequest request, CancellationToken ct);

    /// <summary>注册或替换工具（同名覆盖），便于扩展与测试替身。</summary>
    void Register(IAgentTool tool);
}
