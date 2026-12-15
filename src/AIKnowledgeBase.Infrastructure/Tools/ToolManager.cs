namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// Agent 工具统一管理器：只负责注册、开关判断、提示词生成、状态文案与统一执行。
/// 构造函数不注入任何工具、也不认识任何具体工具；工具由调用方通过 <see cref="Register"/> 注入。
/// 新增工具只需实现 <see cref="IAgentTool"/> 并在装配层注册，本类无需改动。
/// </summary>
public sealed class ToolManager : IToolManager
{
    private readonly Dictionary<string, IAgentTool> _tools = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>日志器由装配层属性注入：保持无参构造，不把任何依赖塞进构造函数。</summary>
    public IAppLogger Logger { get; set; } = NullAppLogger.Instance;

    public IReadOnlyList<IAgentTool> Tools => _tools.Values.ToList();

    public IAgentTool? Find(string name) => _tools.TryGetValue(name, out var tool) ? tool : null;

    public bool IsEnabled(string name, AgentRequest request)
        => _tools.TryGetValue(name, out var tool) && tool.IsEnabled(request);

    public bool AnyEnabled(AgentRequest request) => _tools.Values.Any(t => t.IsEnabled(request));

    public string StatusText(string name, string input)
        => _tools.TryGetValue(name, out var tool) ? tool.StatusText(input) : Texts.Get("tool.0316");

    public string BuildPrompt(AgentRequest request, bool direct)
    {
        var lines = _tools.Values
            .Where(t => t.IsEnabled(request))
            .Select(t => t.PromptLine(direct))
            .ToList();

        return lines.Count > 0
            ? Texts.Get("tool.0317") + string.Join("\n", lines) +
              Texts.Get("tool.0318")
            : Texts.Get("tool.0319");
    }

    public IReadOnlyList<ToolDefinition> GetDefinitions(AgentRequest request, bool direct)
        => _tools.Values
            .Where(t => t.IsEnabled(request))
            .Select(t => t.GetDefinition(direct))
            .ToList();

    public async Task<ToolExecutionResult> ExecuteAsync(
        AgentAction action, AgentRequest request, CancellationToken ct)
    {
        if (!_tools.TryGetValue(action.ToolName, out var tool))
        {
            Logger.Warn("Tools", Texts.Format("log.tool.unknown", action.ToolName));
            return new ToolExecutionResult
            {
                Observation = Texts.Get("tool.0320"),
                Failed = true
            };
        }

        try
        {
            var result = await tool.ExecuteAsync(action.Input, request, ct).ConfigureAwait(false);
            Logger.Debug("Tools", Texts.Format("log.tool.ok", action.ToolName));
            return result;
        }
        catch (OperationCanceledException)
        {
            throw; // 取消向上传播，由顶层结束生成
        }
        catch (Exception ex)
        {
            Logger.Error("Tools", Texts.Format("log.tool.failed", action.ToolName), ex);
            return new ToolExecutionResult
            {
                Observation = Texts.Format("tool.0321", ex.Message),
                Failed = true
            };
        }
    }

    /// <summary>注册或替换工具（同名覆盖）。</summary>
    public void Register(IAgentTool tool) => _tools[tool.Name] = tool;
}
