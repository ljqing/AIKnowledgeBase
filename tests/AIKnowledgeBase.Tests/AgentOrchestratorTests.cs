namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Tools;
using Xunit;

/// <summary>Agent 解析器与多轮编排的单元测试。用假引擎/假检索验证循环链路，不依赖真实 API。</summary>
public class AgentOrchestratorTests
{
    [Fact]
    public void Parser_SplitsReActTrace_IntoSteps()
    {
        const string text = """
            Thought: 需要查一下用户的经历
            Action: search(柳军庆 .NET 经验)
            Observation: 10 年以上 .NET 开发
            Answer: **结论**：资深 .NET 工程师。
            """;

        var output = AgentOutputParser.Parse(text, 1);

        Assert.Equal(4, output.Steps.Count);
        Assert.Equal(AgentStepKind.Thought, output.Steps[0].Kind);
        Assert.Equal(AgentStepKind.Action, output.Steps[1].Kind);
        Assert.Equal(AgentStepKind.Observation, output.Steps[2].Kind);
        Assert.Equal(AgentStepKind.Answer, output.Steps[3].Kind);
        Assert.NotNull(output.Action);
        Assert.Equal("search", output.Action!.ToolName);
        Assert.Contains("柳军庆", output.Action.Input);
        Assert.Contains("资深", output.Answer!);
    }

    [Fact]
    public void Parser_SplitsPlanAndSolve_WithNumberedSteps()
    {
        const string text = """
            计划: 先确定技术栈，再总结年限
            Step 1: 分析技术栈
            Step 2: 统计项目年限
            答案: 完成
            """;

        var output = AgentOutputParser.Parse(text, 1);

        Assert.Contains(output.Steps, s => s.Kind == AgentStepKind.Plan);
        Assert.Equal(2, output.Steps.Count(s => s.Kind == AgentStepKind.Step));
        Assert.Equal("完成", output.Answer);
    }

    [Fact]
    public void Parser_ParseAction_HandlesChineseAndQuotes()
    {
        var a = AgentOutputParser.ParseAction("检索(\"知识库 检索 原理\")");
        Assert.NotNull(a);
        Assert.Equal("知识库 检索 原理", a!.Input);

        Assert.Null(AgentOutputParser.ParseAction("search(无)"));
        Assert.Null(AgentOutputParser.ParseAction("随便说说"));
    }

    [Fact]
    public async Task Orchestrator_ReAct_RetrievesThenAnswers()
    {
        var engine = new ScriptedEngine(
            "Thought: 需要检索\nAction: search(Avalonia 经验)",
            "Thought: 已获得资料\nAnswer: 使用 Avalonia 开发跨平台桌面端。");
        var retrieval = new RecordingRetrieval();
        var orchestrator = new AgentOrchestrator(MakeTools(retrieval));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "有什么桌面端经验？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseKnowledgeBase = true
        }, engine, CancellationToken.None))
            events.Add(e);

        var finished = events.OfType<AgentFinished>().Single();
        Assert.Contains("Avalonia", finished.Result.Answer);
        Assert.Single(retrieval.Calls);
        Assert.Equal("Avalonia 经验", retrieval.Calls[0]);
        Assert.NotEmpty(finished.Result.Context);
        Assert.Contains(events, e => e is AgentStepAdded { Step.Kind: AgentStepKind.Observation });
        Assert.Equal(2, engine.CallCount); // 两轮推理
    }

    [Fact]
    public async Task Orchestrator_StepText_NotDuplicatedBetweenAddedAndDelta()
    {
        // 回归：Added 事件若携带 step 引用，delta 累加后 UI 再叠加会显示成两遍（ip()ip()）。
        const string actionLine = "Action: ip()";
        var engine = new ScriptedEngine(
            $"Thought: 需要查询\n{actionLine}",
            "Answer: 完成");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "查一下 IP",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseKnowledgeBase = false
        }, engine, CancellationToken.None))
            events.Add(e);

        var added = events.OfType<AgentStepAdded>()
            .Where(a => a.Step.Kind == AgentStepKind.Thought || a.Step.Kind == AgentStepKind.Action)
            .ToList();
        Assert.NotEmpty(added);
        // Added 必须是初始空快照，完整文本由 delta 逐步送达；两者都不能为空串以外的重复
        foreach (var a in added)
            Assert.Equal("", a.Step.Text);

        var deltas = events.OfType<AgentStepDelta>().ToList();
        Assert.NotEmpty(deltas);
        foreach (var a in added)
        {
            // delta 拼接后恰好是原文一次，UI 从空快照叠加才不会出现 ip()ip()
            var joined = string.Concat(deltas.Where(d => d.StepId == a.Step.Id).Select(d => d.Delta));
            Assert.False(string.IsNullOrEmpty(joined));
            Assert.DoesNotContain(joined + joined, joined);
        }
        var actionAdded = added.Single(a => a.Step.Kind == AgentStepKind.Action);
        var actionText = string.Concat(deltas.Where(d => d.StepId == actionAdded.Step.Id).Select(d => d.Delta));
        Assert.Equal("ip()", actionText);
    }

    [Fact]
    public async Task Orchestrator_RespectsMaxRounds_WhenNoAnswer()
    {
        var engine = new ScriptedEngine(Enumerable.Repeat(
            "Thought: 继续思考", 10).ToArray());
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "问题",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseKnowledgeBase = false,
            MaxRounds = 3
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(3, engine.CallCount);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Contains("最大推理轮数", finished.Result.Answer);
    }

    [Fact]
    public async Task Orchestrator_Cancellation_YieldsErrorStep()
    {
        var engine = new ScriptedEngine("Thought: 慢速输出");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "问题",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseKnowledgeBase = false
        }, engine, cts.Token))
            events.Add(e);

        Assert.Contains(events, e => e is AgentStepAdded { Step.Kind: AgentStepKind.Error });
        Assert.DoesNotContain(events, e => e is AgentFinished);
    }

    // ---- Direct 模式的工具调用 ----

    [Fact]
    public void ParseDirect_PlainText_IsAnswer()
    {
        const string text = "今天是周三，适合学习 Avalonia。";
        var output = AgentOutputParser.ParseDirect(text, 1);

        Assert.Equal(text, output.Answer);
        Assert.Null(output.Action);
    }

    [Fact]
    public void ParseDirect_AnswerLabel_Stripped()
    {
        var output = AgentOutputParser.ParseDirect("Answer: **结论**：可用。", 1);

        Assert.Equal("**结论**：可用。", output.Answer);
        Assert.Null(output.Action);
    }

    [Fact]
    public void ParseDirect_SingleLineAction_IsToolCall()
    {
        var output = AgentOutputParser.ParseDirect("time()", 1);

        Assert.NotNull(output.Action);
        Assert.Equal("time", output.Action!.ToolName);
        Assert.Null(output.Answer);
    }

    [Fact]
    public void ParseDirect_MultilineAnswerWithTimeWord_IsNotToolCall()
    {
        const string text = "当前时间是什么？\n这个问题需要看上下文，不能简单回答。";
        var output = AgentOutputParser.ParseDirect(text, 1);

        Assert.Null(output.Action);
        Assert.Equal(text, output.Answer);
    }

    [Fact]
    public async Task Orchestrator_Direct_CallsTimeTool_ThenStreamsAnswer()
    {
        var engine = new ScriptedEngine(
            "Action: time()",
            "现在是 2026 年 12 月 9 日。");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "现在几点？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(2, engine.CallCount);
        Assert.Contains(events, e => e is AgentStatus { Message: "正在获取当前时间" });
        Assert.DoesNotContain(events, e => e is AgentStepAdded); // 直接回答不展示推理轨迹
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Contains("2026", streamed);
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Equal(streamed, finished.Result.Answer);
        Assert.Empty(finished.Result.Steps);
    }

    [Fact]
    public async Task Orchestrator_Direct_MultipleTools_AccumulatesObservations()
    {
        // 一次运行里连调两个工具：第 3 轮必须同时看到两次工具结果，不能只留最新一次。
        var engine = new ScriptedEngine(
            "Action: time()",
            "Action: weather(北京)",
            "现在时间已知，北京晴 26°C。");
        var tools = MakeTools(new RecordingRetrieval(), weather: new FakeWeatherTool());
        var orchestrator = new AgentOrchestrator(tools);

        await foreach (var _ in orchestrator.RunAsync(new AgentRequest
        {
            Question = "现在几点？北京天气怎么样？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true,
            UseWeather = true
        }, engine, CancellationToken.None))
        {
        }

        Assert.Equal(3, engine.CallCount);
        var round2 = engine.Requests[1].Question;
        var round3 = engine.Requests[2].Question;

        Assert.StartsWith("Observation:\n", round2);          // 单个观察保持原形状
        Assert.Contains("Observation 1:", round3);
        Assert.Contains("Observation 2:", round3);
        Assert.Contains("26°C", round3);                      // 第二次工具结果
        // 第一次工具结果（去掉第二轮的收尾提示后）仍然在第三轮里
        var firstObservation = round2["Observation:\n".Length..];
        firstObservation = firstObservation[..firstObservation.IndexOf('\n')];
        Assert.Contains(firstObservation, round3);
    }

    [Fact]
    public async Task Orchestrator_Direct_FirstTurn_KeepsUserQuestionAfterToolCall()
    {
        // 首轮调用工具后，第二轮请求必须同时带上"用户问题"和"工具结果"，
        // 否则模型只会看到 Observation，回答"没看到问题"。
        var engine = new ScriptedEngine(
            "Action: time()",
            "距离过年还有 51 天。");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        await foreach (var _ in orchestrator.RunAsync(new AgentRequest
        {
            Question = "现在离过年还有多长时间",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseTime = true
        }, engine, CancellationToken.None))
        {
        }

        Assert.Equal(2, engine.CallCount);
        var second = engine.Requests[1];
        // 第二轮 Question 是 Observation，用户问题必须在 History 里
        Assert.Contains("Observation", second.Question);
        var userTurn = Assert.Single(second.History, m => m.Role == MessageRole.User);
        Assert.Equal("现在离过年还有多长时间", userTurn.Content);
        // 且历史里保留第一轮的 assistant 工具调用，保持对话交替
        Assert.Contains(second.History, m => m.Role == MessageRole.Assistant && m.Content.Contains("time"));
    }

    [Fact]
    public async Task Orchestrator_ReAct_FirstTurn_KeepsUserQuestionAfterToolCall()
    {
        var engine = new ScriptedEngine(
            "Thought: 需要查时间\nAction: time()",
            "Answer: 距离过年还有 51 天。");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        await foreach (var _ in orchestrator.RunAsync(new AgentRequest
        {
            Question = "现在离过年还有多长时间",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.ReAct,
            UseTime = true
        }, engine, CancellationToken.None))
        {
        }

        Assert.Equal(2, engine.CallCount);
        var second = engine.Requests[1];
        Assert.Contains("Observation", second.Question);
        var userTurn = Assert.Single(second.History, m => m.Role == MessageRole.User);
        Assert.Equal("现在离过年还有多长时间", userTurn.Content);
    }

    [Fact]
    public async Task Orchestrator_Direct_UsesPreloadedContextAndSearchTool()
    {
        var engine = new ScriptedEngine(
            "Action: search(Avalonia 经验)",
            "Answer: 使用 Avalonia 开发。");
        var retrieval = new RecordingRetrieval();
        IReadOnlyList<SearchResult> preloaded = new[]
        {
            new SearchResult
            {
                Score = 0.9,
                Chunk = new TextChunk
                {
                    Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(),
                    KnowledgeBaseId = Guid.NewGuid(), Content = "预加载资料",
                    TokenCount = 10, DocumentName = "预载.pdf"
                }
            }
        };
        var orchestrator = new AgentOrchestrator(MakeTools(retrieval));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "有什么桌面端经验？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true,
            PreloadedContext = preloaded
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(2, engine.CallCount);
        Assert.Single(retrieval.Calls);
        Assert.Equal("Avalonia 经验", retrieval.Calls[0]);
        Assert.Contains(engine.Contexts[0], r => r.Chunk.Content == "预加载资料");
        var finished = events.OfType<AgentFinished>().Single();
        Assert.Contains(finished.Result.Context, r => r.Chunk.Content == "预加载资料");
        Assert.Contains(finished.Result.Context, r => r.Chunk.Content.Contains("Avalonia"));
    }

    [Fact]
    public async Task Orchestrator_Direct_TimeTool_DropsIrrelevantPreloadedSources()
    {
        // 时间问题由 time 工具作答；预加载的知识库弱命中不应冒充引用来源。
        var engine = new ScriptedEngine(
            "Action: time()",
            "距离过年还有 58 天。");
        IReadOnlyList<SearchResult> preloaded = new[]
        {
            new SearchResult
            {
                Score = 0.2,
                Chunk = new TextChunk
                {
                    Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(),
                    KnowledgeBaseId = Guid.NewGuid(), Content = "春节的由来",
                    TokenCount = 10, DocumentName = "初见中国.pdf"
                }
            }
        };
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "还有多少天过年？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true,
            UseTime = true,
            PreloadedContext = preloaded
        }, engine, CancellationToken.None))
            events.Add(e);

        var finished = events.OfType<AgentFinished>().Single();
        Assert.Empty(finished.Result.Context);
        Assert.Contains(engine.Contexts[0], r => r.Chunk.Content == "春节的由来"); // 首轮仍把资料交给模型参考
    }

    [Fact]
    public async Task Orchestrator_Direct_NoTool_KeepsPreloadedSources()
    {
        // 未调用任何工具、直接依据预加载资料作答时，来源应保留。
        var engine = new ScriptedEngine("Answer: 根据资料，春节在二月。");
        IReadOnlyList<SearchResult> preloaded = new[]
        {
            new SearchResult
            {
                Score = 0.8,
                Chunk = new TextChunk
                {
                    Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(),
                    KnowledgeBaseId = Guid.NewGuid(), Content = "春节在二月",
                    TokenCount = 10, DocumentName = "初见中国.pdf"
                }
            }
        };
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "春节在几月？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseKnowledgeBase = true,
            PreloadedContext = preloaded
        }, engine, CancellationToken.None))
            events.Add(e);

        var finished = events.OfType<AgentFinished>().Single();
        Assert.Contains(finished.Result.Context, r => r.Chunk.Content == "春节在二月");
    }

    [Fact]
    public async Task Orchestrator_Direct_DisabledTool_DoesNotLeakActionText()
    {
        var engine = new ScriptedEngine(
            "Action: web_search(今天天气)",
            "基于已有信息回答。");
        var orchestrator = new AgentOrchestrator(MakeTools(new RecordingRetrieval()));

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "今天天气？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseWebSearch = false
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(2, engine.CallCount);
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Equal("基于已有信息回答。", streamed);
        Assert.DoesNotContain("Action:", streamed);
    }

    [Fact]
    public async Task Orchestrator_Direct_CallsWeatherTool_ThenAnswers()
    {
        var engine = new ScriptedEngine(
            "Action: weather(北京)",
            "北京今天 26°C。");
        var tools = MakeTools(new RecordingRetrieval(), weather: new FakeWeatherTool());
        var orchestrator = new AgentOrchestrator(tools);

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "北京天气？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseWeather = true
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(2, engine.CallCount);
        Assert.Contains(events, e => e is AgentStatus { Message: "正在查询「北京」的天气" });
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Contains("26°C", streamed);
    }

    [Fact]
    public async Task Orchestrator_Direct_CallsIpTool_ThenAnswers()
    {
        var engine = new ScriptedEngine(
            "Action: ip()",
            "IP 归属地是美国。");
        var tools = MakeTools(new RecordingRetrieval(), ipLookup: new FakeIpLookupTool());
        var orchestrator = new AgentOrchestrator(tools);

        var events = new List<AgentEvent>();
        await foreach (var e in orchestrator.RunAsync(new AgentRequest
        {
            Question = "我的 IP 在哪里？",
            History = Array.Empty<ChatMessage>(),
            Mode = AgentMode.Direct,
            UseIpLookup = true
        }, engine, CancellationToken.None))
            events.Add(e);

        Assert.Equal(2, engine.CallCount);
        Assert.Contains(events, e => e is AgentStatus { Message: "正在查询 IP 归属地" });
        var streamed = string.Concat(events.OfType<AgentAnswerDelta>().Select(d => d.Delta));
        Assert.Contains("美国", streamed);
    }

    private static ToolManager MakeTools(IRetrievalService retrieval,
        WeatherTool? weather = null, IpLookupTool? ipLookup = null)
    {
        var tools = new ToolManager();
        tools.Register(new KnowledgeSearchTool(retrieval));
        tools.Register(new TimeTool());
        tools.Register(weather ?? new WeatherTool());
        tools.Register(ipLookup ?? new IpLookupTool());
        return tools;
    }

    // ---- 测试替身 ----

    private sealed class FakeWeatherTool : WeatherTool
    {
        public override Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
            => Task.FromResult($"天气：晴，26°C（{arguments}）");
    }

    private sealed class FakeIpLookupTool : IpLookupTool
    {
        public override Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
            => Task.FromResult($"IP 归属地：美国（{arguments}）");
    }

    private sealed class ScriptedEngine : IInferenceEngine
    {
        private readonly Queue<string> _scripts;
        public int CallCount { get; private set; }
        public List<IReadOnlyList<SearchResult>> Contexts { get; } = new();
        public List<ChatRequest> Requests { get; } = new();
        public EngineKind Kind => EngineKind.Online;

        public ScriptedEngine(params string[] scripts) => _scripts = new Queue<string>(scripts);

        public async IAsyncEnumerable<string> GenerateAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            CallCount++;
            Contexts.Add(request.Context);
            Requests.Add(new ChatRequest
            {
                Question = request.Question,
                History = request.History.ToList(),
                Context = request.Context
            });
            var text = _scripts.Count > 0 ? _scripts.Dequeue() : "";
            ct.ThrowIfCancellationRequested();
            foreach (var chunk in Split(text, 7))
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return chunk;
            }
        }

        private static IEnumerable<string> Split(string s, int size)
        {
            for (var i = 0; i < s.Length; i += size)
                yield return s.Substring(i, Math.Min(size, s.Length - i));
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
                        KnowledgeBaseId = Guid.NewGuid(), Content = "资料：Avalonia 跨平台桌面开发",
                        TokenCount = 10, DocumentName = "简历.pdf"
                    }
                }
            };
            return Task.FromResult(result);
        }
    }
}
