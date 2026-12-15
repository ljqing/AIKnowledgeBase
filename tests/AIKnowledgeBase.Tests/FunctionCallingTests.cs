namespace AIKnowledgeBase.Tests;

using System.Runtime.CompilerServices;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Mcp;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Tools;
using Xunit;

/// <summary>原生函数调用（Function Calling）的工具定义、参数归一化、MCP 转发与编排循环测试。</summary>
public class FunctionCallingTests
{
    // ---- 工具定义与参数归一化 ----

    [Fact]
    public void ToolManager_GetDefinitions_OnlyReturnsEnabledToolsWithSchemas()
    {
        var tools = new ToolManager();
        tools.Register(new KnowledgeSearchTool(new StubRetrieval()));
        tools.Register(new TimeTool());
        tools.Register(new WeatherTool());
        tools.Register(new IpLookupTool());
        var request = new AgentRequest
        {
            Question = "q",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true,
            UseTime = true,
            UseWeather = false,
            UseIpLookup = false
        };

        var definitions = tools.GetDefinitions(request, direct: false);

        Assert.Equal(new[] { "search", "time" },
            definitions.Select(d => d.Name).OrderBy(n => n).ToArray());
        foreach (var definition in definitions)
        {
            Assert.False(string.IsNullOrWhiteSpace(definition.Description));
            using var schema = JsonDocument.Parse(definition.ParametersJson);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Object,
                schema.RootElement.GetProperty("properties").ValueKind);
        }

        var search = definitions.Single(d => d.Name == "search");
        using (var schema = JsonDocument.Parse(search.ParametersJson))
        {
            Assert.Equal("query",
                Assert.Single(schema.RootElement.GetProperty("required").EnumerateArray()).GetString());
        }

        var direct = tools.GetDefinitions(request, direct: true);
        Assert.Equal(2, direct.Count);
        Assert.NotEqual(search.Description,
            direct.Single(d => d.Name == "search").Description);
    }

    [Fact]
    public void BuiltInTools_NormalizeArguments_ForNativeJsonArguments()
    {
        var search = new KnowledgeSearchTool(new StubRetrieval());
        Assert.Equal("Avalonia 经验", search.NormalizeArguments("{\"query\":\"Avalonia 经验\"}"));
        Assert.Equal("备用词", search.NormalizeArguments("{\"Q\":\"备用词\"}"));
        Assert.Equal("裸文本", search.NormalizeArguments("\"裸文本\""));

        var weather = new WeatherTool();
        Assert.Equal("北京", weather.NormalizeArguments("{\"city\":\"北京\"}"));
        Assert.Equal("上海", weather.NormalizeArguments("{\"地址\":\"上海\"}"));
        Assert.Equal("", weather.NormalizeArguments("{}"));

        var ip = new IpLookupTool();
        Assert.Equal("", ip.NormalizeArguments("{}"));
        Assert.Equal("8.8.8.8", ip.NormalizeArguments("{\"ip\":\"8.8.8.8\"}"));

        var time = new TimeTool();
        Assert.Equal("", time.NormalizeArguments("{}"));
        Assert.Equal("{\"timezone\":\"UTC\"}", time.NormalizeArguments("{\"timezone\":\"UTC\"}"));

        var memory = new MemoryTool(null!);
        Assert.Equal("{}", memory.NormalizeArguments(""));
        Assert.Equal("{\"action\":\"search\"}", memory.NormalizeArguments(" {\"action\":\"search\"} "));
        using var memorySchema = JsonDocument.Parse(memory.GetDefinition(false).ParametersJson);
        Assert.Contains("search", memorySchema.RootElement.GetProperty("properties")
            .GetProperty("action").GetProperty("enum").EnumerateArray()
            .Select(e => e.GetString()));
    }

    [Fact]
    public void McpToolAdapter_GetDefinition_ForwardsSchemaAndNormalizesArguments()
    {
        var connection = new McpConnection(
            new McpServerDefinition { Name = "演示", Command = "python" },
            new McpClient(new QueueTransport()),
            Array.Empty<McpToolInfo>(), null);
        const string schema =
            """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""";
        var adapter = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "回显输入", schema);

        var definition = adapter.GetDefinition(direct: true);

        Assert.Equal("mcp_demo_echo", definition.Name);
        Assert.Equal("回显输入", definition.Description);
        Assert.Equal(schema, definition.ParametersJson);
        Assert.Equal("{}", adapter.NormalizeArguments(""));
        Assert.Equal("{\"text\":\"hi\"}", adapter.NormalizeArguments(" {\"text\":\"hi\"} "));

        var noSchema = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "回显输入");
        Assert.Equal(ToolDefinition.DefaultParametersJson, noSchema.GetDefinition(false).ParametersJson);
        var badSchema = new McpToolAdapter("mcp_demo_echo", connection, "演示", "echo", "回显输入", "[1,2]");
        Assert.Equal(ToolDefinition.DefaultParametersJson, badSchema.GetDefinition(false).ParametersJson);
    }

    [Fact]
    public async Task McpClient_ListTools_PreservesInputSchemaJson()
    {
        var transport = new QueueTransport(
            """{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"echo","description":"Echo","inputSchema":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}}]}}""");
        var client = new McpClient(transport);

        var tools = await client.ListToolsAsync(CancellationToken.None);

        var tool = Assert.Single(tools);
        using var schema = JsonDocument.Parse(tool.InputSchemaJson);
        Assert.Equal("text",
            Assert.Single(schema.RootElement.GetProperty("required").EnumerateArray()).GetString());
    }

    // ---- 编排器原生 Function Calling ----

    [Fact]
    public async Task Orchestrator_ReAct_NativeToolCall_ExecutesAndWritesToolHistory()
    {
        var weather = new FakeWeatherTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("weather", "{\"city\":\"北京\"}", "call_1")),
            new NativeTurn("北京今天晴，26°C。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(weather: weather)).RunAsync(new AgentRequest
        {
            Question = "北京天气怎么样？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseWeather = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        var first = engine.Requests[0];
        Assert.Contains(first.Tools, t => t.Name == "weather");
        Assert.Equal("auto", first.ToolChoice);
        Assert.Contains("原生函数调用", first.SystemPrompt);

        var second = engine.Requests[1];
        Assert.Equal("", second.Question);
        Assert.Equal(3, second.History.Count);
        Assert.Equal(MessageRole.User, second.History[0].Role);
        Assert.Equal("北京天气怎么样？", second.History[0].Content);
        Assert.Equal(MessageRole.Assistant, second.History[1].Role);
        var call = Assert.Single(second.History[1].ToolCalls);
        Assert.Equal("call_1", call.Id);
        Assert.Equal("weather", call.Name);
        Assert.Equal("{\"city\":\"北京\"}", call.ArgumentsJson);
        Assert.Equal(MessageRole.Tool, second.History[2].Role);
        Assert.Equal("call_1", second.History[2].ToolCallId);
        Assert.Equal("weather", second.History[2].ToolName);
        Assert.Contains("26°C", second.History[2].Content);

        Assert.Equal(new[] { "北京" }, weather.Arguments);
        Assert.Contains(events, e => e is AgentStatus status &&
                                     status.Message.Contains("正在查询「北京」的天气"));
        var action = Assert.Single(events.OfType<AgentStepAdded>(),
            e => e.Step.Kind == AgentStepKind.Action);
        Assert.Equal("weather(北京)", string.Concat(events.OfType<AgentStepDelta>()
            .Where(d => d.StepId == action.Step.Id).Select(d => d.Delta)));
        Assert.Contains(events, e => e is AgentStepAdded
        {
            Step.Kind: AgentStepKind.Observation
        });
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal("北京今天晴，26°C。", finished.Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Direct_NativeToolCall_StreamsAnswerAndDropsPreloadedContext()
    {
        var time = new FakeTimeTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("time", "{}", "call_time")),
            new NativeTurn("现在是 2026 年 12 月。"));
        var preloaded = new[]
        {
            new SearchResult
            {
                Score = 0.2,
                Chunk = new TextChunk
                {
                    Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(),
                    KnowledgeBaseId = Guid.NewGuid(), Content = "无关片段",
                    TokenCount = 10, DocumentName = "旧资料.pdf"
                }
            }
        };
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time)).RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true,
            PreloadedContext = preloaded
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Single(engine.Contexts[0]);
        Assert.Empty(engine.Contexts[1]);
        var first = engine.Requests[0];
        Assert.Contains(first.Tools, t => t.Name == "time");
        Assert.Equal("auto", first.ToolChoice);
        Assert.Contains("原生函数调用", first.SystemPrompt);

        Assert.Equal(1, time.Calls);
        Assert.Equal("", time.LastArguments);
        var second = engine.Requests[1];
        Assert.Equal("", second.Question);
        Assert.Equal(3, second.History.Count);
        Assert.Equal(MessageRole.User, second.History[0].Role);
        Assert.Equal(MessageRole.Assistant, second.History[1].Role);
        Assert.Equal("call_time", Assert.Single(second.History[1].ToolCalls).Id);
        Assert.Equal(MessageRole.Tool, second.History[2].Role);
        Assert.Equal("call_time", second.History[2].ToolCallId);
        Assert.Equal("time", second.History[2].ToolName);
        Assert.Contains("当前时间：12:00", second.History[2].Content);

        Assert.Contains(events, e => e is AgentStatus { Message: "正在获取当前时间" });
        Assert.DoesNotContain(events, e => e is AgentStepAdded);
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Equal("现在是 2026 年 12 月。", streamed);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal(streamed, finished.Result.Answer);
        Assert.Empty(finished.Result.Context);
    }

    [Fact]
    public async Task Orchestrator_Native_MultipleCallsInOneTurn_ExecutesAllAndCorrelatesIds()
    {
        var time = new FakeTimeTool();
        var weather = new FakeWeatherTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("",
                Call("time", "{}", "call_time"),
                Call("weather", "{\"city\":\"上海\"}", "call_weather")),
            new NativeTurn("Answer: 上海晴，时间已知。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time, weather: weather))
            .RunAsync(new AgentRequest
            {
                Question = "现在时间和上海天气？",
                History = Array.Empty<ChatMessage>(),
                Mode = AgentMode.ReAct,
                UseTime = true,
                UseWeather = true
            }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Equal(1, time.Calls);
        Assert.Equal(new[] { "上海" }, weather.Arguments);
        var second = engine.Requests[1];
        Assert.Equal("", second.Question);
        Assert.Equal(4, second.History.Count);
        var assistant = second.History[1];
        Assert.Equal(new[] { "call_time", "call_weather" },
            assistant.ToolCalls.Select(c => c.Id).ToArray());
        Assert.Equal("call_time", second.History[2].ToolCallId);
        Assert.Equal("time", second.History[2].ToolName);
        Assert.Contains("当前时间：12:00", second.History[2].Content);
        Assert.Equal("call_weather", second.History[3].ToolCallId);
        Assert.Equal("weather", second.History[3].ToolName);
        Assert.Contains("26°C", second.History[3].Content);

        var actionIds = events.OfType<AgentStepAdded>()
            .Where(e => e.Step.Kind == AgentStepKind.Action)
            .Select(e => e.Step.Id)
            .ToList();
        Assert.Equal(2, actionIds.Count);
        var actions = actionIds.Select(id => string.Concat(events.OfType<AgentStepDelta>()
            .Where(d => d.StepId == id).Select(d => d.Delta))).ToArray();
        Assert.Equal(new[] { "time()", "weather(上海)" }, actions);
        Assert.Equal("上海晴，时间已知。", events.OfType<AgentFinished>().Single().Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Native_DisabledAndUnknownTools_ReturnToolErrorAndContinue()
    {
        var time = new FakeTimeTool();
        var weather = new FakeWeatherTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("",
                Call("weather", "{\"city\":\"北京\"}", "call_disabled"),
                Call("no_such_tool", "{}", "call_unknown")),
            new NativeTurn("无法查询天气。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time, weather: weather))
            .RunAsync(new AgentRequest
            {
                Question = "北京天气？",
                History = Array.Empty<ChatMessage>(),
                Mode = AgentMode.Direct,
                UseTime = true,
                UseWeather = false
            }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Equal(0, time.Calls);
        Assert.Empty(weather.Arguments);
        Assert.DoesNotContain(engine.Requests[0].Tools, t => t.Name == "weather");

        var toolMessages = engine.Requests[1].History
            .Where(m => m.Role == MessageRole.Tool)
            .ToList();
        Assert.Equal(2, toolMessages.Count);
        Assert.Equal("call_disabled", toolMessages[0].ToolCallId);
        Assert.Equal("weather", toolMessages[0].ToolName);
        Assert.Contains("不可用", toolMessages[0].Content);
        Assert.Equal("call_unknown", toolMessages[1].ToolCallId);
        Assert.Equal("no_such_tool", toolMessages[1].ToolName);
        Assert.Contains("不可用", toolMessages[1].Content);
        Assert.Equal("无法查询天气。", events.OfType<AgentFinished>().Single().Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_FunctionCallingDisabled_UsesLegacyPromptAndNoTools()
    {
        var time = new FakeTimeTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("Action: time()"),
            new NativeTurn("Answer: 已获取时间。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time)).RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseTime = true,
            EnableFunctionCalling = false
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Equal(1, time.Calls);
        var first = engine.Requests[0];
        Assert.Empty(first.Tools);
        Assert.Null(first.ToolChoice);
        Assert.DoesNotContain("原生函数调用", first.SystemPrompt);
        var action = Assert.Single(events.OfType<AgentStepAdded>(),
            e => e.Step.Kind == AgentStepKind.Action);
        Assert.Equal("time()", string.Concat(events.OfType<AgentStepDelta>()
            .Where(d => d.StepId == action.Step.Id).Select(d => d.Delta)));
        Assert.Equal("已获取时间。", events.OfType<AgentFinished>().Single().Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Native_NormalizesMissingCallIdAndArguments()
    {
        var time = new FakeTimeTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", new ToolInvocation { Name = "time", ArgumentsJson = "" }),
            new NativeTurn("完成"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time)).RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Equal("", time.LastArguments);
        var second = engine.Requests[1];
        var assistant = second.History.Single(m => m.Role == MessageRole.Assistant);
        var call = Assert.Single(assistant.ToolCalls);
        Assert.Equal("call_1_1", call.Id);
        Assert.Equal("{}", call.ArgumentsJson);
        var toolMessage = second.History.Single(m => m.Role == MessageRole.Tool);
        Assert.Equal("call_1_1", toolMessage.ToolCallId);
        Assert.Equal("完成", events.OfType<AgentFinished>().Single().Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Direct_NativeSearchTool_UsesStructuredQueryAndKeepsSources()
    {
        var retrieval = new StubRetrieval();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("search", "{\"query\":\"Avalonia 经验\"}", "call_search")),
            new NativeTurn("使用 Avalonia。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(retrieval)).RunAsync(new AgentRequest
        {
            Question = "有什么桌面端经验？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        Assert.Equal(new[] { "Avalonia 经验" }, retrieval.Calls);
        var toolMessage = engine.Requests[1].History.Single(m => m.Role == MessageRole.Tool);
        Assert.Equal("call_search", toolMessage.ToolCallId);
        Assert.Contains("Avalonia", toolMessage.Content);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Contains(finished.Result.Context, r => r.Chunk.Content.Contains("Avalonia"));
    }

    [Fact]
    public async Task Orchestrator_ReAct_NativePlainAnswer_FinishesWithoutLabel()
    {
        var engine = new NativeScriptedEngine(new NativeTurn("这是直接回答。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools()).RunAsync(new AgentRequest
        {
            Question = "问题",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseTime = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(1, engine.CallCount);
        Assert.Contains("原生函数调用", engine.Requests[0].SystemPrompt);
        Assert.Equal("这是直接回答。", events.OfType<AgentFinished>().Single().Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_ReAct_NativeThoughtOnly_ContinuesUntilAnswer()
    {
        var engine = new NativeScriptedEngine(
            new NativeTurn("Thought: 我需要更多信息"),
            new NativeTurn("Answer: 最终答案"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools()).RunAsync(new AgentRequest
        {
            Question = "问题",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseTime = true,
            MaxRounds = 2
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(2, engine.CallCount);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal("最终答案", finished.Result.Answer);
        Assert.DoesNotContain("Thought: 我需要更多信息", finished.Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Direct_NativeRepeatedToolCall_SkipsDuplicateAndForcesAnswer()
    {
        var time = new FakeTimeTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("time", "{}", "call_1")),
            new NativeTurn("", Call("time", "{}", "call_2")),
            new NativeTurn("现在是 12:00。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time)).RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(3, engine.CallCount);
        Assert.Equal(1, time.Calls);
        var closing = engine.Requests[2];
        Assert.Empty(closing.Tools);
        Assert.Null(closing.ToolChoice);
        Assert.Equal("", closing.Question);
        Assert.Contains("工具调用阶段已结束", closing.SystemPrompt);

        var toolMessages = closing.History.Where(m => m.Role == MessageRole.Tool).ToList();
        Assert.Equal(2, toolMessages.Count);
        Assert.Equal("call_1", toolMessages[0].ToolCallId);
        Assert.Contains("当前时间：12:00", toolMessages[0].Content);
        Assert.Equal("call_2", toolMessages[1].ToolCallId);
        Assert.Contains("重复", toolMessages[1].Content);

        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal("现在是 12:00。", finished.Result.Answer);
        Assert.Equal("现在是 12:00。",
            string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta)));
    }

    [Fact]
    public async Task Orchestrator_Direct_NativeExhaustsRounds_ForcesNoToolClosingAnswer()
    {
        var retrieval = new StubRetrieval();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("search", "{\"query\":\"资料1\"}", "c1")),
            new NativeTurn("", Call("search", "{\"query\":\"资料2\"}", "c2")),
            new NativeTurn("", Call("search", "{\"query\":\"资料3\"}", "c3")),
            new NativeTurn("", Call("search", "{\"query\":\"资料4\"}", "c4")),
            new NativeTurn("根据资料整理的最终答案。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(retrieval)).RunAsync(new AgentRequest
        {
            Question = "本地有哪些资料",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(5, engine.CallCount);
        Assert.Equal(new[] { "资料1", "资料2", "资料3", "资料4" }, retrieval.Calls);
        var closing = engine.Requests[4];
        Assert.Empty(closing.Tools);
        Assert.Contains("工具调用阶段已结束", closing.SystemPrompt);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal("根据资料整理的最终答案。", finished.Result.Answer);
        Assert.DoesNotContain("已达到最大工具调用轮数", finished.Result.Answer);
        Assert.Contains(finished.Result.Context, r => r.Chunk.Content.Contains("Avalonia"));
    }

    [Fact]
    public async Task Orchestrator_ReAct_NativeRepeatedToolCall_SkipsDuplicateAndForcesAnswer()
    {
        var time = new FakeTimeTool();
        var engine = new NativeScriptedEngine(
            new NativeTurn("", Call("time", "{}", "call_1")),
            new NativeTurn("", Call("time", "{}", "call_2")),
            new NativeTurn("当前时间已获取。"));
        var events = new List<AgentEvent>();

        await foreach (var ev in new AgentOrchestrator(MakeTools(time: time)).RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseTime = true
        }, engine, CancellationToken.None))
            events.Add(ev);

        Assert.Equal(3, engine.CallCount);
        Assert.Equal(1, time.Calls);
        var closing = engine.Requests[2];
        Assert.Empty(closing.Tools);
        Assert.Contains("工具调用阶段已结束", closing.SystemPrompt);
        Assert.Equal("当前时间已获取。", events.OfType<AgentFinished>().Single().Result.Answer);
        Assert.Equal(2, events.OfType<AgentStepAdded>()
            .Count(e => e.Step.Kind == AgentStepKind.Observation));
    }

    // ---- 测试替身 ----

    private static ToolInvocation Call(string name, string argumentsJson, string id) => new()
    {
        Id = id, Name = name, ArgumentsJson = argumentsJson
    };

    private static ToolManager MakeTools(StubRetrieval? retrieval = null,
        FakeTimeTool? time = null, FakeWeatherTool? weather = null)
    {
        var tools = new ToolManager();
        tools.Register(new KnowledgeSearchTool(retrieval ?? new StubRetrieval()));
        tools.Register(time ?? new FakeTimeTool());
        tools.Register(weather ?? new FakeWeatherTool());
        return tools;
    }

    private sealed record NativeTurn(string Text, params ToolInvocation[] Calls);

    private sealed class NativeScriptedEngine : IInferenceEngine
    {
        private readonly Queue<NativeTurn> _turns;

        public NativeScriptedEngine(params NativeTurn[] turns) => _turns = new Queue<NativeTurn>(turns);

        public int CallCount { get; private set; }
        public List<ChatRequest> Requests { get; } = new();
        public List<IReadOnlyList<SearchResult>> Contexts { get; } = new();
        public EngineKind Kind => EngineKind.Online;

        public async IAsyncEnumerable<string> GenerateAsync(ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var ev in GenerateEventsAsync(request, ct))
                if (ev is InferenceTextDelta delta)
                    yield return delta.Text;
        }

        public async IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            CallCount++;
            Contexts.Add(request.Context);
            Requests.Add(new ChatRequest
            {
                Question = request.Question,
                History = request.History.ToList(),
                Context = request.Context,
                SystemPrompt = request.SystemPrompt,
                Tools = request.Tools.ToList(),
                ToolChoice = request.ToolChoice
            });
            var turn = _turns.Count > 0 ? _turns.Dequeue() : new NativeTurn("");
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            if (!string.IsNullOrEmpty(turn.Text))
                yield return new InferenceTextDelta(turn.Text);
            foreach (var call in turn.Calls)
                yield return new InferenceToolCall(call);
        }
    }

    private sealed class FakeTimeTool : IAgentTool
    {
        public int Calls { get; private set; }
        public string LastArguments { get; private set; } = "";
        public string Name => "time";
        public string PromptLine(bool direct) => "time";
        public ToolDefinition GetDefinition(bool direct) => new()
        {
            Name = Name,
            Description = "获取当前时间",
            ParametersJson = """{"type":"object","properties":{}}"""
        };
        public string NormalizeArguments(string argumentsJson)
        {
            var text = argumentsJson?.Trim() ?? "";
            return text is "" or "{}" ? "" : text;
        }
        public bool IsEnabled(AgentRequest request) => request.UseTime;
        public string StatusText(string input) => "正在获取当前时间";

        public Task<ToolExecutionResult> ExecuteAsync(string input, AgentRequest request, CancellationToken ct)
        {
            Calls++;
            LastArguments = input;
            return Task.FromResult(new ToolExecutionResult { Observation = "当前时间：12:00" });
        }
    }

    private sealed class FakeWeatherTool : WeatherTool
    {
        public List<string> Arguments { get; } = new();

        public override Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
        {
            Arguments.Add(arguments);
            return Task.FromResult($"天气：晴，26°C（{arguments}）");
        }
    }

    private sealed class StubRetrieval : IRetrievalService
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
                        KnowledgeBaseId = Guid.NewGuid(),
                        Content = "资料：Avalonia 跨平台桌面开发",
                        TokenCount = 10, DocumentName = "简历.pdf"
                    }
                }
            };
            return Task.FromResult(result);
        }
    }

    private sealed class QueueTransport : IMcpTransport
    {
        private readonly Queue<string> _lines;

        public QueueTransport(params string[] lines) => _lines = new Queue<string>(lines);

        public Task SendAsync(string line, CancellationToken ct) => Task.CompletedTask;

        public Task<string?> ReadLineAsync(CancellationToken ct)
            => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
