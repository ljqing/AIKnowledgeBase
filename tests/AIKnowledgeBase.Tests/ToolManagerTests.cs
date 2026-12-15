namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Tools;
using Xunit;

/// <summary>工具统一管理器的注册、开关、提示词、执行与异常兜底测试。</summary>
public class ToolManagerTests
{
    private static AgentRequest Request(bool useKnowledgeBase = false) => new()
    {
        Question = "问题",
        History = Array.Empty<ChatMessage>(),
        Mode = AgentMode.Direct,
        UseKnowledgeBase = useKnowledgeBase
    };

    [Fact]
    public async Task EmptyConstructor_RegistersNothing()
    {
        var manager = new ToolManager();

        Assert.Empty(manager.Tools);
        Assert.False(manager.AnyEnabled(Request()));
        Assert.Contains("当前没有可用的工具", manager.BuildPrompt(Request(), direct: false));

        var result = await manager.ExecuteAsync(
            new AgentAction("time", ""), Request(), CancellationToken.None);
        Assert.True(result.Failed);
        Assert.Contains("不可用", result.Observation);
    }

    [Fact]
    public void RegistersAllBuiltinTools()
    {
        var manager = MakeTools(new RecordingRetrieval());

        Assert.Equal(7, manager.Tools.Count);
        foreach (var name in new[] { "search", "memory", "time", "web_search", "ip", "weather", "generate_ppt" })
            Assert.NotNull(manager.Find(name));
        Assert.Null(manager.Find("unknown"));
    }

    [Fact]
    public void BuildPrompt_OnlyListsEnabledTools()
    {
        var manager = MakeTools(new RecordingRetrieval());
        var request = new AgentRequest
        {
            Question = "问题", History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct, UseKnowledgeBase = false, UseTime = true
        };

        var prompt = manager.BuildPrompt(request, direct: false);

        Assert.Contains("Action: time()", prompt);
        Assert.DoesNotContain("Action: search", prompt);
        Assert.DoesNotContain("Action: weather", prompt);
        Assert.True(manager.AnyEnabled(request));
        Assert.True(manager.IsEnabled("time", request));
        Assert.False(manager.IsEnabled("search", request));

        var none = manager.BuildPrompt(Request(), direct: false);
        Assert.Contains("当前没有可用的工具", none);
        Assert.False(manager.AnyEnabled(Request()));
    }

    [Fact]
    public void BuildPrompt_DirectUsesSimplifiedSearchWording()
    {
        var manager = MakeTools(new RecordingRetrieval());
        var request = Request(useKnowledgeBase: true);

        Assert.Contains("已有资料不足时", manager.BuildPrompt(request, direct: true));
        Assert.Contains("检索知识库文档", manager.BuildPrompt(request, direct: false));
    }

    [Fact]
    public void StatusText_ComesFromManager()
    {
        var manager = MakeTools(new RecordingRetrieval());

        Assert.Equal("正在联网搜索「AI」", manager.StatusText("web_search", "AI"));
        Assert.Equal("正在查询 IP 归属地", manager.StatusText("ip", ""));
        Assert.Equal("正在调用工具", manager.StatusText("unknown", ""));
    }

    [Fact]
    public async Task ExecuteAsync_Search_CollectsSources()
    {
        var retrieval = new RecordingRetrieval();
        var manager = MakeTools(retrieval);

        var result = await manager.ExecuteAsync(
            new AgentAction("search", "Avalonia"), Request(), CancellationToken.None);

        Assert.False(result.Failed);
        Assert.True(result.IsRetrieval);
        Assert.Single(result.Sources);
        Assert.Contains("Avalonia", result.Observation);
        Assert.Equal("Avalonia", Assert.Single(retrieval.Calls));
    }

    [Fact]
    public async Task ExecuteAsync_UnknownOrFailingTool_ReturnsObservationInsteadOfThrowing()
    {
        var manager = MakeTools(new RecordingRetrieval());
        manager.Register(new StubTool { Name = "boom", Throw = true });

        var unknown = await manager.ExecuteAsync(
            new AgentAction("unknown", ""), Request(), CancellationToken.None);
        Assert.True(unknown.Failed);
        Assert.Contains("不可用", unknown.Observation);

        var failed = await manager.ExecuteAsync(
            new AgentAction("boom", "x"), Request(), CancellationToken.None);
        Assert.True(failed.Failed);
        Assert.Contains("boom", failed.Observation);
    }

    [Fact]
    public void Register_CanOverrideBuiltinTool()
    {
        var manager = MakeTools(new RecordingRetrieval());
        manager.Register(new StubTool { Name = "time" });

        Assert.Equal("正在执行自定义工具", manager.Find("time")!.StatusText(""));
    }

    [Fact]
    public async Task Orchestrator_DispatchesToolRegisteredInManager()
    {
        var manager = MakeTools(new RecordingRetrieval());
        manager.Register(new StubTool());
        var engine = new ScriptEngine("Action: custom_tool(hello)", "已完成自定义工具。");
        var orchestrator = new AgentOrchestrator(manager);

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "调用自定义工具", History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Contains(events, e => e is AgentStatus { Message: "正在执行自定义工具" });
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Contains("已完成自定义工具", streamed);
    }

    [Fact]
    public void ParseAction_GenericSyntax_RecognizesRegisteredToolName()
    {
        var action = AgentOutputParser.ParseAction("Action: custom_tool(hello)");

        Assert.NotNull(action);
        Assert.Equal("custom_tool", action!.ToolName);
        Assert.Equal("hello", action.Input);
    }

    private static ToolManager MakeTools(IRetrievalService retrieval)
    {
        var tools = new ToolManager();
        tools.Register(new KnowledgeSearchTool(retrieval));
        tools.Register(new MemoryTool(new MemoryManager(
            new SqliteMemoryStore(new AppDbContext(":memory:")))));
        tools.Register(new TimeTool());
        tools.Register(new WebSearchTool());
        tools.Register(new IpLookupTool());
        tools.Register(new WeatherTool());
        tools.Register(new PptTool());
        return tools;
    }

    // ---- 测试替身 ----

    private sealed class StubTool : IAgentTool
    {
        public string Name { get; set; } = "custom_tool";
        public bool Throw { get; init; }
        public string PromptLine(bool direct) => "Action: custom_tool(参数) — 自定义工具";
        public bool IsEnabled(AgentRequest request) => true;
        public string StatusText(string input) => "正在执行自定义工具";

        public Task<ToolExecutionResult> ExecuteAsync(
            string input, AgentRequest request, CancellationToken ct)
        {
            if (Throw) throw new InvalidOperationException("boom");
            return Task.FromResult(new ToolExecutionResult { Observation = $"custom:{input}" });
        }
    }

    private sealed class ScriptEngine : IInferenceEngine
    {
        private readonly Queue<string> _scripts;
        public EngineKind Kind => EngineKind.Online;
        public ScriptEngine(params string[] scripts) => _scripts = new Queue<string>(scripts);

        public async IAsyncEnumerable<string> GenerateAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var text = _scripts.Count > 0 ? _scripts.Dequeue() : "";
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return text;
        }
    }

    private sealed class RecordingRetrieval : IRetrievalService
    {
        public List<string> Calls { get; } = new();

        public Task<IReadOnlyList<SearchResult>> RetrieveAsync(
            string query, RetrievalScope scope, CancellationToken ct)
        {
            Calls.Add(query);
            IReadOnlyList<SearchResult> result = new[]
            {
                new SearchResult
                {
                    Score = 0.9,
                    Chunk = new TextChunk
                    {
                        Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(),
                        KnowledgeBaseId = Guid.NewGuid(), Content = "资料：" + query,
                        TokenCount = 5, DocumentName = "doc.pdf"
                    }
                }
            };
            return Task.FromResult(result);
        }
    }
}
