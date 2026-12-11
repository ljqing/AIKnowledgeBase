namespace AIKnowledgeBase.Infrastructure.Mcp;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 最小可用的 MCP 客户端：initialize 握手 → tools/list 发现工具 → tools/call 调用。
/// 请求串行发出（同一子进程的 stdio 不支持并发请求），按 id 匹配响应，
/// 期间收到的通知类报文直接跳过。
/// </summary>
public sealed class McpClient
{
    private readonly IMcpTransport _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _nextId;

    public McpClient(IMcpTransport transport) => _transport = transport;

    /// <summary>服务器上报的名称与版本，连接成功后用于状态展示。</summary>
    public string ServerName { get; private set; } = "";
    public string ServerVersion { get; private set; } = "";

    public async Task InitializeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = ++_nextId;
            var parameters = new JsonObject
            {
                ["protocolVersion"] = McpJson.ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "AIKnowledgeBase",
                    ["version"] = "1.0"
                }
            };
            await _transport.SendAsync(McpJson.Request(id, "initialize", parameters), ct).ConfigureAwait(false);

            var result = await AwaitResultAsync(id, ct).ConfigureAwait(false);
            if (result["serverInfo"] is JsonObject info)
            {
                ServerName = info["name"]?.GetValue<string>() ?? "";
                ServerVersion = info["version"]?.GetValue<string>() ?? "";
            }

            await _transport.SendAsync(
                McpJson.Notification("notifications/initialized"), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();
        try
        {
            string? cursor = null;
            for (var page = 0; page < 10; page++)
            {
                var id = ++_nextId;
                var parameters = new JsonObject();
                if (!string.IsNullOrEmpty(cursor)) parameters["cursor"] = cursor;

                await _transport.SendAsync(McpJson.Request(id, "tools/list", parameters), ct)
                    .ConfigureAwait(false);
                var result = await AwaitResultAsync(id, ct).ConfigureAwait(false);

                if (result["tools"] is JsonArray array)
                {
                    foreach (var node in array)
                    {
                        if (node is not JsonObject tool) continue;
                        var name = tool["name"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        tools.Add(new McpToolInfo
                        {
                            Name = name,
                            Description = tool["description"]?.GetValue<string>() ?? "",
                            InputSchemaJson = tool["inputSchema"]?.ToJsonString() ?? "{}"
                        });
                    }
                }

                cursor = result["nextCursor"]?.GetValue<string>();
                if (string.IsNullOrEmpty(cursor)) break;
            }
        }
        finally
        {
            _gate.Release();
        }
        return tools;
    }

    /// <summary>
    /// 调用服务器上的一个工具。argumentsJson 必须是 JSON 对象文本；
    /// 解析失败时按 {"input": 原文} 兜底，尽量让调用能执行而不是直接报错。
    /// </summary>
    public async Task<McpCallResult> CallToolAsync(
        string toolName, string argumentsJson, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = ++_nextId;
            var parameters = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = ParseArguments(argumentsJson)
            };
            await _transport.SendAsync(McpJson.Request(id, "tools/call", parameters), ct)
                .ConfigureAwait(false);

            var result = await AwaitResultAsync(id, ct).ConfigureAwait(false);
            var isError = result["isError"]?.GetValue<bool>() ?? false;
            var text = ExtractText(result);
            return new McpCallResult(string.IsNullOrWhiteSpace(text) ? "{}" : text, isError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把 content 数组里的文本片段拼起来；只有结构化结果时退化为 JSON 原文。</summary>
    private static string ExtractText(JsonObject result)
    {
        var sb = new StringBuilder();
        if (result["content"] is JsonArray content)
        {
            foreach (var node in content)
            {
                if (node is not JsonObject item) continue;
                if (item["type"]?.GetValue<string>() == "text")
                {
                    var text = item["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(text);
                    }
                }
            }
        }
        if (sb.Length > 0) return sb.ToString();
        return result["structuredContent"]?.ToJsonString() ?? "";
    }

    private static JsonObject ParseArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return new JsonObject();
        var text = argumentsJson.Trim();
        if (text.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject obj) return obj;
            }
            catch (JsonException)
            {
                // 落到下面的字符串兜底
            }
        }
        return new JsonObject { ["input"] = text };
    }

    /// <summary>读到 id 匹配的响应为止；服务器返回 error 时抛异常。</summary>
    private async Task<JsonObject> AwaitResultAsync(int id, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var line = await _transport.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) throw new McpException("server closed the stream");
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue; // 服务器往 stdout 打了非 JSON 日志，忽略
            }
            if (message is null) continue;

            var messageId = message["id"];
            if (messageId is null) continue; // 通知
            if (!int.TryParse(messageId.ToString(), out var responseId) || responseId != id) continue;

            if (message["error"] is JsonObject error)
            {
                var text = error["message"]?.GetValue<string>() ?? error.ToJsonString();
                throw new McpException(text);
            }

            return message["result"] as JsonObject ?? new JsonObject();
        }
        throw new McpException("no response for id " + id);
    }
}