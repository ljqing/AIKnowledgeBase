namespace AIKnowledgeBase.Infrastructure.Mcp;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 一个 MCP 服务器工具的 Agent 适配器：把服务器上的工具包装成本地工具，
/// 名字统一加 mcp_ 前缀（解析器只认 [a-z0-9_]），连接断开后自动从提示词里消失。
/// </summary>
public sealed class McpToolAdapter : IAgentTool
{
    private const int MaxDescriptionChars = 110;

    private readonly McpConnection _connection;
    private readonly string _serverName;
    private readonly string _toolName;

    public McpToolAdapter(string name, McpConnection connection, string serverName, string toolName,
        string description)
    {
        Name = name;
        _connection = connection;
        _serverName = serverName;
        _toolName = toolName;
        Description = description ?? "";
    }

    public string Name { get; }

    public string Description { get; }

    public string PromptLine(bool direct)
        => Texts.Format("mcp.promptLine", Name, Truncate(Description), _serverName);

    public bool IsEnabled(AgentRequest request) => _connection.IsAlive;

    public string StatusText(string input) => Texts.Format("mcp.status", _serverName, _toolName);

    public async Task<ToolExecutionResult> ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _connection.Client
                .CallToolAsync(_toolName, input, ct)
                .ConfigureAwait(false);
            return new ToolExecutionResult
            {
                Observation = TruncateObservation(result.Text),
                Failed = result.IsError
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolExecutionResult
            {
                Observation = Texts.Format("mcp.callFailed", _serverName, _toolName, ex.Message),
                Failed = true
            };
        }
    }

    /// <summary>回灌给模型的文本上限，防止一次调用把上下文塞满。</summary>
    private static string TruncateObservation(string text)
        => string.IsNullOrEmpty(text) ? "" :
           text.Length <= 4000 ? text : text[..4000] + "\n…";

    private static string Truncate(string text)
        => string.IsNullOrEmpty(text) || text.Length <= MaxDescriptionChars
            ? text
            : text[..MaxDescriptionChars] + "…";
}