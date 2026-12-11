namespace AIKnowledgeBase.Infrastructure.Mcp;

using System.Text.Json.Nodes;

/// <summary>MCP 调用失败（握手失败、服务器返回 error、进程已退出等）。</summary>
public sealed class McpException : Exception
{
    public McpException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>tools/call 的执行结果。</summary>
public sealed record McpCallResult(string Text, bool IsError);

/// <summary>
/// MCP stdio 传输：一行一条 JSON-RPC 报文（协议规定消息内不得含换行）。
/// 抽成接口是为了让客户端可以在不启动子进程的情况下用脚本化传输做单测。
/// </summary>
public interface IMcpTransport : IAsyncDisposable
{
    Task SendAsync(string line, CancellationToken ct);

    /// <summary>读一行；返回 null 表示服务器已关闭输出。</summary>
    Task<string?> ReadLineAsync(CancellationToken ct);
}

internal static class McpJson
{
    public const string ProtocolVersion = "2024-11-05";

    public static string Request(int id, string method, JsonObject? parameters)
    {
        var node = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null) node["params"] = parameters;
        return node.ToJsonString();
    }

    public static string Notification(string method)
        => new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }.ToJsonString();
}