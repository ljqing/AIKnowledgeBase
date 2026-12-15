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
    private readonly string _parametersJson;

    public McpToolAdapter(string name, McpConnection connection, string serverName, string toolName,
        string description, string? inputSchemaJson = null)
    {
        Name = name;
        _connection = connection;
        _serverName = serverName;
        _toolName = toolName;
        Description = description ?? "";
        _parametersJson = NormalizeSchema(inputSchemaJson);
    }

    public string Name { get; }

    public string Description { get; }

    public string PromptLine(bool direct)
        => Texts.Format("mcp.promptLine", Name, Truncate(Description), _serverName);

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = string.IsNullOrWhiteSpace(Description) ? PromptLine(direct) : Description,
        ParametersJson = _parametersJson
    };

    public string NormalizeArguments(string argumentsJson)
        => string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson.Trim();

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

    private static string NormalizeSchema(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson)) return ToolDefinition.DefaultParametersJson;
        var text = schemaJson.Trim();
        if (!text.StartsWith('{')) return ToolDefinition.DefaultParametersJson;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                ? text
                : ToolDefinition.DefaultParametersJson;
        }
        catch (System.Text.Json.JsonException)
        {
            return ToolDefinition.DefaultParametersJson;
        }
    }

    private static string Truncate(string text)
        => string.IsNullOrEmpty(text) || text.Length <= MaxDescriptionChars
            ? text
            : text[..MaxDescriptionChars] + "…";
}