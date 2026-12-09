namespace AIKnowledgeBase.Infrastructure.AI;

using System.Runtime.CompilerServices;
using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Memory;

/// <summary>
/// 多轮 Agent 编排器。ReAct 与 Plan-and-Solve 共用同一循环：
/// 推理一轮 → 解析出 Action 则检索知识库或记忆 → 把 Observation 作为下一轮输入 → 直到给出 Answer。
/// 每轮以事件流输出结构化步骤，UI 可实时渲染轨迹。
/// </summary>
public sealed class AgentOrchestrator : IAgentOrchestrator
{
    private readonly IRetrievalService _retrieval;
    private readonly IMemoryManager _memory;
    private readonly MemoryTool _memoryTool;

    public AgentOrchestrator(IRetrievalService retrieval, IMemoryManager? memory = null)
    {
        _retrieval = retrieval;
        _memory = memory ?? new MemoryManager(new SqliteMemoryStore(
            new AIKnowledgeBase.Infrastructure.Persistence.AppDbContext(":memory:")));
        _memoryTool = new MemoryTool(_memory);
    }

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentRequest request,
        IInferenceEngine engine,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var workingHistory = new List<ChatMessage>(request.History);
        var collected = new Dictionary<Guid, SearchResult>();
        var nextQuestion = request.Question;
        var lastActionWasEmpty = false;
        var stepId = 1;

        yield return new AgentStatus(
            request.Mode == AgentMode.ReAct ? "ReAct 推理开始" : "Plan-and-Solve 规划开始");

        for (var round = 1; round <= request.MaxRounds; round++)
        {
            if (ct.IsCancellationRequested)
            {
                yield return MakeErrorStep(ref stepId, round, "[已停止生成]");
                yield break;
            }

            var system = AgentPrompts.BuildSystemPrompt(request.Mode, request.UseKnowledgeBase,
                hasMemory: request.UseMemory);
            if (!string.IsNullOrWhiteSpace(request.MemoryPrompt))
                system = request.MemoryPrompt + "\n\n" + system;
            if (round > 1 && lastActionWasEmpty)
                system += "\n\n注意：上一轮检索没有命中任何资料，请不要再次检索，直接基于已有信息给出最终 Answer。";
            if (round == request.MaxRounds)
                system += "\n\n注意：这是最后一轮，请立即给出 Answer，不要再输出 Action。";

            var chatRequest = new ChatRequest
            {
                Question = nextQuestion,
                History = workingHistory,
                Context = Array.Empty<SearchResult>(), // Agent 模式下资料通过 Observation 动态注入
                SystemPrompt = system
            };

            var raw = new StringBuilder();
            string? generationError = null;
            try
            {
                await foreach (var token in engine.GenerateAsync(chatRequest, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    raw.Append(token);
                }
            }
            catch (OperationCanceledException)
            {
                generationError = "[已停止生成]";
            }
            catch (Exception ex)
            {
                generationError = $"推理失败：{ex.Message}";
            }
            if (generationError is not null)
            {
                yield return MakeErrorStep(ref stepId, round, generationError);
                yield break;
            }

            var output = AgentOutputParser.Parse(raw.ToString(), round);
            var (stepEvents, nextStepId) = EmitSteps(output.Steps, round, stepId);
            stepId = nextStepId;
            foreach (var ev in stepEvents)
                yield return ev;

            // 记录本轮原文，供下一轮作为 assistant 消息回灌（保持对话交替）
            workingHistory.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = string.IsNullOrWhiteSpace(output.RawText) ? "（无输出）" : output.RawText.Trim()
            });

            if (output.Answer is { Length: > 0 })
            {
                var answer = output.Answer;
                yield return new AgentFinished(new AgentResult
                {
                    Answer = answer,
                    Steps = output.Steps,
                    Context = collected.Values.ToList()
                });
                yield break;
            }

            var action = output.Action;
            if (action is not null && request.UseKnowledgeBase &&
                action.ToolName.Equals("search", StringComparison.OrdinalIgnoreCase))
            {
                yield return new AgentStatus($"第 {round} 轮：检索知识库「{action.Input}」");
                IReadOnlyList<SearchResult> hits;
                string? retrievalError = null;
                try
                {
                    var scope = new RetrievalScope
                    {
                        KnowledgeBaseIds = request.KnowledgeBaseId is { } id
                            ? new[] { id } : Array.Empty<Guid>(),
                        TopK = request.TopK,
                        EnableMqe = request.EnableMqe,
                        EnableHyde = request.EnableHyde
                    };
                    hits = await _retrieval.RetrieveAsync(action.Input, scope, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    hits = Array.Empty<SearchResult>();
                    retrievalError = ex.Message;
                }
                if (retrievalError is not null)
                    yield return new AgentStatus($"检索失败：{retrievalError}");

                foreach (var hit in hits)
                    collected.TryAdd(hit.Chunk.Id, hit);

                lastActionWasEmpty = hits.Count == 0;
                var observationText = AgentPrompts.FormatObservation(hits);
                var observation = new AgentStep
                {
                    Id = stepId++, Kind = AgentStepKind.Observation, Round = round,
                    Text = observationText, IsStreaming = false
                };
                yield return new AgentStepAdded(observation);
                yield return new AgentStepFinished(observation.Id);

                nextQuestion =
                    "Observation:\n" + observationText +
                    "\n\n请基于以上观察继续推理，输出下一步（Thought / Step / Action）或最终 Answer。";
                continue;
            }

            if (action is not null && request.UseMemory &&
                action.ToolName.Equals("memory", StringComparison.OrdinalIgnoreCase))
            {
                yield return new AgentStatus($"第 {round} 轮：操作记忆");
                var observationText = await _memoryTool.ExecuteCombinedAsync(action.Input, ct)
                    .ConfigureAwait(false);
                var observation = new AgentStep
                {
                    Id = stepId++, Kind = AgentStepKind.Observation, Round = round,
                    Text = observationText, IsStreaming = false
                };
                yield return new AgentStepAdded(observation);
                yield return new AgentStepFinished(observation.Id);
                nextQuestion =
                    "Observation:\n" + observationText +
                    "\n\n请基于以上观察继续推理，输出下一步（Thought / Step / Action）或最终 Answer。";
                continue;
            }

            // 没有 Action 也没有 Answer：模型只输出了思考或计划，提示它继续
            yield return new AgentStatus($"第 {round} 轮：继续推理");
            nextQuestion = "请继续你的推理，输出下一步（Thought / Step / Action）或最终 Answer。";
        }

        // 轮数用尽仍未给出 Answer：兜底，避免空回答
        var fallback = collected.Count > 0
            ? "已达到最大推理轮数。基于已检索到的资料，总结如下：\n\n" +
              string.Join("\n\n", collected.Values.Take(5).Select(r =>
                  $"- {r.Chunk.DocumentName}：{Truncate(r.Chunk.Content, 160)}"))
            : "已达到最大推理轮数，且未获得足够资料。请换一种提问方式或先导入相关文档。";

        var fallbackStep = new AgentStep
        {
            Id = stepId++, Kind = AgentStepKind.Answer, Round = request.MaxRounds,
            Text = fallback, IsStreaming = false
        };
        yield return new AgentStepAdded(fallbackStep);
        yield return new AgentStepFinished(fallbackStep.Id);
        yield return new AgentFinished(new AgentResult
        {
            Answer = fallback,
            Steps = new[] { fallbackStep },
            Context = collected.Values.ToList()
        });
    }

    /// <summary>把一轮解析出的步骤以分片 delta 发出，制造打字机效果。</summary>
    private static (List<AgentEvent> Events, int NextId) EmitSteps(
        IReadOnlyList<AgentStep> steps, int round, int startId)
    {
        var events = new List<AgentEvent>();
        var id = startId;
        foreach (var source in steps)
        {
            var step = new AgentStep
            {
                Id = id++, Kind = source.Kind, Round = round,
                Text = "", IsStreaming = true
            };
            events.Add(new AgentStepAdded(step));

            const int chunk = 18;
            for (var i = 0; i < source.Text.Length; i += chunk)
            {
                var part = source.Text.Substring(i, Math.Min(chunk, source.Text.Length - i));
                step.Text += part;
                events.Add(new AgentStepDelta(step.Id, part));
            }
            step.IsStreaming = false;
            events.Add(new AgentStepFinished(step.Id));
        }
        return (events, id);
    }

    private static AgentEvent MakeErrorStep(ref int stepId, int round, string message)
    {
        var step = new AgentStep
        {
            Id = stepId++, Kind = AgentStepKind.Error, Round = round,
            Text = message, IsStreaming = false
        };
        return new AgentStepAdded(step);
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
