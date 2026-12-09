namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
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
        var orchestrator = new AgentOrchestrator(retrieval);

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
    public async Task Orchestrator_RespectsMaxRounds_WhenNoAnswer()
    {
        var engine = new ScriptedEngine(Enumerable.Repeat(
            "Thought: 继续思考", 10).ToArray());
        var orchestrator = new AgentOrchestrator(new RecordingRetrieval());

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
        var orchestrator = new AgentOrchestrator(new RecordingRetrieval());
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

    // ---- 测试替身 ----

    private sealed class ScriptedEngine : IInferenceEngine
    {
        private readonly Queue<string> _scripts;
        public int CallCount { get; private set; }
        public EngineKind Kind => EngineKind.Online;

        public ScriptedEngine(params string[] scripts) => _scripts = new Queue<string>(scripts);

        public async IAsyncEnumerable<string> GenerateAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            CallCount++;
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
