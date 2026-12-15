namespace AIKnowledgeBase.Infrastructure.Mcp;

using System.Text;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>一次活着的 MCP 连接：子进程传输 + 客户端 + 发现到的工具。</summary>
public sealed class McpConnection : IAsyncDisposable
{
    private readonly StdioMcpTransport? _stdio;

    public McpConnection(McpServerDefinition server, McpClient client, IReadOnlyList<McpToolInfo> tools,
        StdioMcpTransport? stdio)
    {
        Server = server;
        Client = client;
        Tools = tools;
        _stdio = stdio;
    }

    public McpServerDefinition Server { get; }
    public McpClient Client { get; }
    public IReadOnlyList<McpToolInfo> Tools { get; set; }
    public bool Alive { get; set; } = true;

    /// <summary>服务器上报的名称/版本，用于状态栏展示。</summary>
    public string ServerInfoText => string.IsNullOrWhiteSpace(Client.ServerName)
        ? ""
        : $"{Client.ServerName} {Client.ServerVersion}".Trim();

    /// <summary>连接是否仍可用：标记为断开，或子进程已退出，都算失效。</summary>
    public bool IsAlive => Alive && (_stdio is null || !_stdio.HasExited);

    public async ValueTask DisposeAsync()
    {
        Alive = false;
        if (_stdio is not null) await _stdio.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// MCP 运行时：负责连接/断开服务器，并把发现到的工具注册进 Agent 工具管理器。
/// 注册是"覆盖式"的：重连时同名工具被新适配器替换，旧适配器因连接失效自动停用。
/// </summary>
public sealed class McpRuntime : IAsyncDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);

    private readonly IToolManager _tools;
    private readonly IAppLogger _log;
    private readonly Dictionary<Guid, McpConnection> _connections = new();

    public McpRuntime(IToolManager tools, IAppLogger? logger = null)
    {
        _tools = tools;
        _log = logger ?? NullAppLogger.Instance;
    }

    /// <summary>连接或断开后触发，界面据此刷新状态。</summary>
    public event Action? Changed;

    public McpConnection? Get(Guid id) => _connections.TryGetValue(id, out var c) ? c : null;

    public IReadOnlyCollection<Guid> ConnectedIds => _connections.Keys;

    public int ConnectedToolCount => _connections.Values.Sum(c => c.Tools.Count);

    /// <summary>连接一个服务器并注册其工具；失败抛 <see cref="McpException"/>，消息里带 stderr 摘要。</summary>
    public async Task<McpConnection> ConnectAsync(McpServerDefinition server, CancellationToken ct = default)
    {
        await DisconnectAsync(server.Id, ct).ConfigureAwait(false);

        StdioMcpTransport? transport = null;
        try
        {
            transport = StdioMcpTransport.Start(server.Command, server.Arguments);
            var client = new McpClient(transport);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(StartupTimeout);

            await client.InitializeAsync(timeout.Token).ConfigureAwait(false);
            var tools = await client.ListToolsAsync(timeout.Token).ConfigureAwait(false);

            var connection = new McpConnection(server, client, tools, transport);
            _connections[server.Id] = connection;

            foreach (var tool in tools)
            {
                var name = MakeToolName(server, tool);
                _tools.Register(new McpToolAdapter(name, connection, server.Name, tool.Name, tool.Description,
                    tool.InputSchemaJson));
            }

            _log.Info("Mcp", Texts.Format("log.mcp.connected", server.Name, tools.Count));
            Changed?.Invoke();
            return connection;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var detail = transport?.ErrorOutput ?? "";
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            throw new McpException(Texts.Format("mcp.timeout", server.Name,
                (int)StartupTimeout.TotalSeconds) + Suffix(detail));
        }
        catch (Exception ex) when (ex is not McpException)
        {
            var detail = transport?.ErrorOutput ?? "";
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            throw new McpException(ex.Message + Suffix(detail), ex);
        }
        catch (McpException ex)
        {
            var detail = transport?.ErrorOutput ?? "";
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            throw new McpException(ex.Message + Suffix(detail), ex);
        }
    }

    public async Task DisconnectAsync(Guid id, CancellationToken ct = default)
    {
        if (!_connections.Remove(id, out var connection)) return;
        connection.Alive = false;
        _log.Info("Mcp", Texts.Format("log.mcp.disconnected", connection.Server.Name));
        Changed?.Invoke();
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>断开全部连接，应用退出或用户关闭 MCP 支持时调用。</summary>
    public async Task DisconnectAllAsync(CancellationToken ct = default)
    {
        foreach (var id in _connections.Keys.ToList())
            await DisconnectAsync(id, ct).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync() => await DisconnectAllAsync().ConfigureAwait(false);

    /// <summary>
    /// 生成工具名：mcp_ + 服务器名 + 工具名，只保留 [a-z0-9_]，
    /// 与 AgentOutputParser 的通用工具语法保持一致；重名时追加序号。
    /// </summary>
    internal string MakeToolName(McpServerDefinition server, McpToolInfo tool)
    {
        var builder = new StringBuilder("mcp_");
        AppendSanitized(builder, server.Name);
        builder.Append('_');
        AppendSanitized(builder, tool.Name);

        var name = builder.ToString().TrimEnd('_');
        if (name.Length > 48) name = name[..48].TrimEnd('_');
        if (name.Length <= 4) name = "mcp_tool";

        var candidate = name;
        for (var i = 2; _tools.Find(candidate) is not null && i < 100; i++)
            candidate = name + "_" + i;
        return candidate;
    }

    private static void AppendSanitized(StringBuilder builder, string text)
    {
        var lastUnderscore = false;
        foreach (var ch in text ?? "")
        {
            var normalized = char.ToLowerInvariant(ch);
            var ok = (normalized >= 'a' && normalized <= 'z') || (normalized >= '0' && normalized <= '9');
            if (!ok)
            {
                if (lastUnderscore) continue;
                builder.Append('_');
                lastUnderscore = true;
                continue;
            }
            builder.Append(normalized);
            lastUnderscore = false;
        }
    }

    private static string Suffix(string detail)
        => string.IsNullOrWhiteSpace(detail) ? "" : "\n" + detail;
}