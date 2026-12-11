namespace AIKnowledgeBase.Tests;

using System.Runtime.CompilerServices;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Mcp;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Skills;
using AIKnowledgeBase.Infrastructure.Tools;
using Xunit;

/// <summary>技能目录（提示词方法论）与 MCP 客户端（stdio JSON-RPC）的单元测试。</summary>
public class SkillAndMcpTests
{
    // ---------- 技能 ----------

    [Fact]
    public async Task SkillCatalog_SeedsBuiltIns_OnlyOnce()
    {
        using var db = new AppDbContext(":memory:");
        var catalog = new SqliteSkillCatalog(db);

        var first = await catalog.ListAsync();
        var second = await catalog.ListAsync();

        Assert.Equal(3, first.Count);
        Assert.Equal(3, second.Count);
        Assert.All(first, s => Assert.True(s.BuiltIn));
        // 内置技能默认关闭：不让升级悄悄改变模型行为
        Assert.All(first, s => Assert.False(s.Enabled));
    }

    [Fact]
    public async Task SkillPrompt_OnlyIncludesEnabledSkills()
    {
        using var db = new AppDbContext(":memory:");
        var catalog = new SqliteSkillCatalog(db);
        var skills = await catalog.ListAsync();

        Assert.Equal("", await catalog.BuildPromptAsync());

        var target = skills[0];
        await catalog.SaveAsync(target with { Enabled = true });
        var prompt = await catalog.BuildPromptAsync();

        Assert.Contains(target.Name, prompt);
        Assert.Contains(target.Instruction[..10], prompt);
        Assert.DoesNotContain(skills[1].Name, prompt);
    }

    [Fact]
    public async Task SkillCatalog_SaveUpdateDelete_RoundTrips()
    {
        using var db = new AppDbContext(":memory:");
        var catalog = new SqliteSkillCatalog(db);

        var skill = new SkillDefinition
        {
            Name = "周报",
            Description = "写周报",
            Instruction = "按项目分块，写进展与风险",
            Enabled = true
        };
        await catalog.SaveAsync(skill);
        Assert.Contains(await catalog.ListAsync(), s => s.Name == "周报" && s.Enabled);

        await catalog.SaveAsync(skill with { Instruction = "改成三段式" });
        var updated = (await catalog.ListAsync()).Single(s => s.Id == skill.Id);
        Assert.Equal("改成三段式", updated.Instruction);

        await catalog.DeleteAsync(skill.Id);
        Assert.DoesNotContain(await catalog.ListAsync(), s => s.Id == skill.Id);
    }

    [Fact]
    public async Task Orchestrator_InjectsSkillPrompt_IntoSystemPrompt()
    {
        var engine = new CapturingEngine("Answer: 好的");
        var orchestrator = new AgentOrchestrator(new ToolManager());

        await foreach (var _ in orchestrator.RunAsync(new AgentRequest
        {
            Question = "写一段周报",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            SkillPrompt = "【技能】周报：按项目分块。"
        }, engine, CancellationToken.None))
        {
        }

        Assert.Contains("【技能】周报", engine.SystemPrompts.Single());
    }

    // ---------- MCP ----------

    [Fact]
    public async Task McpClient_InitializeAndListTools()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2024-11-05","serverInfo":{"name":"demo","version":"0.1"},"capabilities":{}}}""",
            """{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"echo","description":"Echo text","inputSchema":{"type":"object"}}]}}""");
        var client = new McpClient(transport);

        await client.InitializeAsync(CancellationToken.None);
        var tools = await client.ListToolsAsync(CancellationToken.None);

        Assert.Equal("demo", client.ServerName);
        Assert.Equal("0.1", client.ServerVersion);
        Assert.Single(tools);
        Assert.Equal("echo", tools[0].Name);
        Assert.Contains("Echo", tools[0].Description);
        Assert.Contains("initialize", transport.Sent[0]);
        Assert.Contains("notifications/initialized", transport.Sent[1]);
    }

    [Fact]
    public async Task McpClient_SkipsNonJsonAndNotificationLines()
    {
        var transport = new ScriptedTransport(
            "starting server...",
            "",
            """{"jsonrpc":"2.0","method":"notifications/progress","params":{}}""",
            """{"jsonrpc":"2.0","id":1,"result":{"serverInfo":{"name":"demo"}}}""");
        var client = new McpClient(transport);

        await client.InitializeAsync(CancellationToken.None);

        Assert.Equal("demo", client.ServerName);
    }

    [Fact]
    public async Task McpClient_CallTool_JoinsTextContent()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"第一行"},{"type":"text","text":"第二行"}]}}""");
        var client = new McpClient(transport);

        var result = await client.CallToolAsync("echo", """{"text":"hi"}""", CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("第一行", result.Text);
        Assert.Contains("第二行", result.Text);
        Assert.Contains("\"echo\"", transport.Sent[0]);
        Assert.Contains("\"arguments\"", transport.Sent[0]);
    }

    [Fact]
    public async Task McpClient_CallTool_FlagsServerSideError()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"isError":true,"content":[{"type":"text","text":"文件不存在"}]}}""");
        var client = new McpClient(transport);

        var result = await client.CallToolAsync("read", "{}", CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("文件不存在", result.Text);
    }

    [Fact]
    public async Task McpClient_ErrorMessage_SurfacesAsException()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"error":{"code":-32601,"message":"Method not found"}}""");
        var client = new McpClient(transport);

        var ex = await Assert.ThrowsAsync<McpException>(
            () => client.InitializeAsync(CancellationToken.None));
        Assert.Contains("Method not found", ex.Message);
    }

    [Fact]
    public async Task McpClient_StreamClosed_Throws()
    {
        var client = new McpClient(new ScriptedTransport());

        await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task McpAdapter_PromptCarriesToolNameAndServer()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"serverInfo":{"name":"demo"}}}""",
            """{"jsonrpc":"2.0","id":2,"result":{"tools":[]}}""");
        var client = new McpClient(transport);
        await client.InitializeAsync(CancellationToken.None);

        var connection = new McpConnection(
            new McpServerDefinition { Name = "演示", Command = "python" }, client,
            Array.Empty<McpToolInfo>(), null);
        var adapter = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "回显输入");

        var prompt = adapter.PromptLine(direct: false);

        Assert.Contains("mcp_demo_echo", prompt);
        Assert.Contains("演示", prompt);
        Assert.Contains("回显输入", prompt);
        Assert.True(adapter.IsEnabled(EmptyRequest()));
    }

    [Fact]
    public async Task McpAdapter_ExecuteForwardsToServerTool()
    {
        var transport = new ScriptedTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"echo: hi"}]}}""");
        var client = new McpClient(transport);
        var connection = new McpConnection(
            new McpServerDefinition { Name = "演示", Command = "python" }, client,
            Array.Empty<McpToolInfo>(), null);
        var adapter = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "");

        var result = await adapter.ExecuteAsync("""{"text":"hi"}""", EmptyRequest(), CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Equal("echo: hi", result.Observation);
        Assert.Contains("\"echo\"", transport.Sent[0]);
    }

    [Fact]
    public async Task McpAdapter_DeadConnection_IsDisabled()
    {
        var client = new McpClient(new ScriptedTransport());
        var connection = new McpConnection(
            new McpServerDefinition { Name = "演示", Command = "python" }, client,
            Array.Empty<McpToolInfo>(), null);
        var adapter = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "");

        await connection.DisposeAsync();

        Assert.False(adapter.IsEnabled(EmptyRequest()));
    }

    // ---------- 测试替身 ----------

    private static AgentRequest EmptyRequest() => new()
    {
        Question = "q",
        History = Array.Empty<ChatMessage>(),
        Mode = AgentMode.Direct
    };

    /// <summary>按队列吐响应的传输；队列空时返回 null 模拟服务器关闭。</summary>
    private sealed class ScriptedTransport : IMcpTransport
    {
        private readonly Queue<string> _lines;

        public ScriptedTransport(params string[] lines) => _lines = new Queue<string>(lines);

        public List<string> Sent { get; } = new();

        public Task SendAsync(string line, CancellationToken ct)
        {
            Sent.Add(line);
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct)
            => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>记录 system prompt 的假引擎。</summary>
    private sealed class CapturingEngine : IInferenceEngine
    {
        private readonly string _response;

        public CapturingEngine(string response) => _response = response;

        public List<string> SystemPrompts { get; } = new();

        public EngineKind Kind => EngineKind.Online;

        public async IAsyncEnumerable<string> GenerateAsync(
            ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            SystemPrompts.Add(request.SystemPrompt ?? "");
            ct.ThrowIfCancellationRequested();
            foreach (var chunk in new[] { _response })
            {
                await Task.Yield();
                yield return chunk;
            }
        }
    }
}