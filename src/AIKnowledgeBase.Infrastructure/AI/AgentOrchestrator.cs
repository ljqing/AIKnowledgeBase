namespace AIKnowledgeBase.Infrastructure.AI;

using System.Runtime.CompilerServices;
using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;
/// <summary>
/// 多轮 Agent 编排器。ReAct 与 Plan-and-Solve 共用同一循环：
/// 推理一轮 → 解析出 Action 则交给 IToolManager 统一执行 → 把 Observation 作为下一轮输入 → 直到给出 Answer。
/// 每轮以事件流输出结构化步骤，UI 可实时渲染轨迹。
/// </summary>
public sealed class AgentOrchestrator : IAgentOrchestrator
{
    private readonly IToolManager _tools;

    public AgentOrchestrator(IToolManager tools) => _tools = tools;

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentRequest request,
        IInferenceEngine engine,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // 直接回答也走同一套工具循环，但不输出推理轨迹，答案以流式片段给出
        if (request.Mode == AgentMode.Direct)
        {
            await foreach (var ev in RunDirectWithToolsAsync(request, engine, ct).ConfigureAwait(false))
                yield return ev;
            yield break;
        }

        var workingHistory = new List<ChatMessage>(request.History);
        var collected = new Dictionary<Guid, SearchResult>();
        // 一次运行内可能连续调用多个工具；观察结果必须累积回灌，
        // 否则第 3 轮只能看到最新一次 Observation，前一次的工具结果会丢。
        var observations = new List<string>();
        var nextQuestion = request.Question;
        var lastActionWasEmpty = false;
        var stepId = 1;
        var executedCalls = new HashSet<string>(StringComparer.Ordinal);
        var nativeToolsUsed = false;

        yield return new AgentStatus(
            request.Mode == AgentMode.ReAct ? Texts.Get("agentorchestrator.0153") : Texts.Get("agentorchestrator.0154"));

        for (var round = 1; round <= request.MaxRounds; round++)
        {
            if (ct.IsCancellationRequested)
            {
                yield return MakeErrorStep(ref stepId, round, Texts.Get("agentorchestrator.0155"));
                yield break;
            }

            var toolDefinitions = request.EnableFunctionCalling
                ? _tools.GetDefinitions(request, direct: false)
                : Array.Empty<ToolDefinition>();
            var useNativeTools = toolDefinitions.Count > 0;
            nativeToolsUsed |= useNativeTools;
            var system = useNativeTools
                ? AgentPrompts.BuildSystemPrompt(request.Mode, "", _tools.AnyEnabled(request), nativeTools: true)
                : AgentPrompts.BuildSystemPrompt(request.Mode,
                    _tools.BuildPrompt(request, direct: false), _tools.AnyEnabled(request));
            if (!string.IsNullOrWhiteSpace(request.MemoryPrompt))
                system = request.MemoryPrompt + "\n\n" + system;
            // 技能放在最前面：先定"怎么答"，再谈工具与资料
            if (!string.IsNullOrWhiteSpace(request.SkillPrompt))
                system = request.SkillPrompt + "\n\n" + system;
            if (round > 1 && lastActionWasEmpty)
                system += Texts.Get("agentorchestrator.0156");
            if (round == request.MaxRounds)
                system += Texts.Get("agentorchestrator.0157");

            var chatRequest = new ChatRequest
            {
                Question = nextQuestion,
                History = workingHistory,
                Context = Array.Empty<SearchResult>(), // Agent 模式下资料通过 Observation 动态注入
                SystemPrompt = system,
                Tools = toolDefinitions,
                ToolChoice = useNativeTools ? "auto" : null
            };

            var turn = await GenerateTurnAsync(engine, chatRequest, useNativeTools, ct);
            var rawText = turn.Text;
            if (turn.Error is not null)
            {
                var generationError = turn.Error is OperationCanceledException
                    ? Texts.Get("agentorchestrator.0158")
                    : Texts.Format("agentorchestrator.0159", turn.Error.Message);
                yield return MakeErrorStep(ref stepId, round, generationError);
                yield break;
            }
            var nativeCalls = turn.ToolCalls;
            var output = AgentOutputParser.Parse(rawText, round);
            var (stepEvents, nextStepId) = EmitSteps(output.Steps, round, stepId);
            stepId = nextStepId;
            foreach (var ev in stepEvents)
                yield return ev;

            // 原生 Function Calling：模型请求调用工具，执行后把 assistant(tool_calls) 与 tool 结果写回历史，
            // 下一轮不再追加用户问题，直接让模型基于工具消息继续。
            if (nativeCalls.Count > 0)
            {
                if (round == 1)
                    workingHistory.Add(new ChatMessage
                    {
                        Role = MessageRole.User,
                        Content = request.Question
                    });

                var normalizedCalls = NormalizeNativeCalls(nativeCalls, round);
                workingHistory.Add(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = rawText.Trim(),
                    ToolCalls = normalizedCalls
                });

                var madeProgress = false;
                var skippedDuplicate = false;
                foreach (var call in normalizedCalls)
                {
                    var tool = _tools.Find(call.Name);
                    var enabled = tool is not null && tool.IsEnabled(request);
                    var input = enabled ? tool!.NormalizeArguments(call.ArgumentsJson) : "";
                    var signature = CallSignature(call.Name, input);
                    var duplicate = enabled && executedCalls.Contains(signature);

                    var actionStep = new AgentStep
                    {
                        Kind = AgentStepKind.Action, Round = round, Text = $"{call.Name}({input})"
                    };
                    var (actionEvents, nextActionId) = EmitSteps(new[] { actionStep }, round, stepId);
                    stepId = nextActionId;
                    foreach (var ev in actionEvents)
                        yield return ev;

                    ToolExecutionResult toolResult;
                    if (enabled && !duplicate)
                    {
                        executedCalls.Add(signature);
                        madeProgress = true;
                        yield return new AgentStatus(
                            Texts.Format("agentorchestrator.0161", round, _tools.StatusText(call.Name, input)));
                        toolResult = await _tools.ExecuteAsync(new AgentAction(call.Name, input), request, ct)
                            .ConfigureAwait(false);
                    }
                    else if (duplicate)
                    {
                        skippedDuplicate = true;
                        toolResult = new ToolExecutionResult
                        {
                            Observation = Texts.Get("agentorchestrator.0180"),
                            Failed = true
                        };
                    }
                    else
                    {
                        toolResult = new ToolExecutionResult
                        {
                            Observation = Texts.Get("agentorchestrator.0175"),
                            Failed = true
                        };
                    }

                    if (toolResult.Failed)
                        yield return new AgentStatus(toolResult.Observation);

                    if (enabled && !duplicate)
                    {
                        foreach (var hit in toolResult.Sources)
                            collected.TryAdd(hit.Chunk.Id, hit);
                        if (toolResult.IsRetrieval)
                            lastActionWasEmpty = toolResult.Sources.Count == 0;
                    }

                    var observationText = toolResult.Observation;
                    var observation = new AgentStep
                    {
                        Id = stepId++, Kind = AgentStepKind.Observation, Round = round,
                        Text = observationText, IsStreaming = false
                    };
                    yield return new AgentStepAdded(observation);
                    yield return new AgentStepFinished(observation.Id);

                    observations.Add(observationText);
                    workingHistory.Add(new ChatMessage
                    {
                        Role = MessageRole.Tool,
                        Content = observationText,
                        ToolCallId = call.Id,
                        ToolName = call.Name
                    });
                }

                nextQuestion = "";
                if (skippedDuplicate && !madeProgress) break;
                continue;
            }

            // 记录本轮原文，供下一轮作为 assistant 消息回灌（保持对话交替）。
            // 首轮必须先把用户问题写进历史：下一轮的 Question 会被 Observation 取代，
            // 而首轮历史是空的，不补这一步模型就只看得到工具结果、看不到原始问题。
            if (round == 1)
                workingHistory.Add(new ChatMessage
                {
                    Role = MessageRole.User,
                    Content = request.Question
                });
            workingHistory.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = string.IsNullOrWhiteSpace(rawText) ? Texts.Get("agentorchestrator.0160") : rawText.Trim()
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

            // 原生函数调用模式下模型可能不带 Answer: 标签直接给出最终答案
            if (useNativeTools && output.Action is null && !string.IsNullOrWhiteSpace(rawText) &&
                !AgentOutputParser.HasTraceLabels(rawText))
            {
                var plainAnswer = rawText.Trim();
                yield return new AgentFinished(new AgentResult
                {
                    Answer = plainAnswer,
                    Steps = output.Steps,
                    Context = collected.Values.ToList()
                });
                yield break;
            }

            var action = output.Action;
            if (action is not null && _tools.IsEnabled(action.ToolName, request))
            {
                yield return new AgentStatus(
                    Texts.Format("agentorchestrator.0161", round, _tools.StatusText(action.ToolName, action.Input)));
                var toolResult = await _tools.ExecuteAsync(action, request, ct).ConfigureAwait(false);
                if (toolResult.Failed)
                    yield return new AgentStatus(toolResult.Observation);

                foreach (var hit in toolResult.Sources)
                    collected.TryAdd(hit.Chunk.Id, hit);
                if (toolResult.IsRetrieval)
                    lastActionWasEmpty = toolResult.Sources.Count == 0;

                var observationText = toolResult.Observation;
                var observation = new AgentStep
                {
                    Id = stepId++, Kind = AgentStepKind.Observation, Round = round,
                    Text = observationText, IsStreaming = false
                };
                yield return new AgentStepAdded(observation);
                yield return new AgentStepFinished(observation.Id);

                observations.Add(observationText);
                nextQuestion = BuildObservationPrompt(observations)
                    + Texts.Get("agentorchestrator.0162");
                continue;
            }

            // 没有 Action 也没有 Answer：模型只输出了思考或计划，提示它继续
            yield return new AgentStatus(Texts.Format("agentorchestrator.0163", round));
            nextQuestion = Texts.Get("agentorchestrator.0164");
        }

        // 原生函数调用模式下，模型可能连续多轮只返回工具调用（尤其是轮数已用尽或重复调用时）。
        // 这里用一次不携带工具的收尾推理，让模型基于已回灌的工具结果给出最终答案，避免直接落入片段兜底。
        if (nativeToolsUsed)
        {
            var closingSystem = AgentPrompts.BuildSystemPrompt(request.Mode, "", _tools.AnyEnabled(request),
                nativeTools: true) + Texts.Get("agentorchestrator.0179");
            if (!string.IsNullOrWhiteSpace(request.MemoryPrompt))
                closingSystem = request.MemoryPrompt + "\n\n" + closingSystem;
            if (!string.IsNullOrWhiteSpace(request.SkillPrompt))
                closingSystem = request.SkillPrompt + "\n\n" + closingSystem;

            var closing = await GenerateTurnAsync(engine, new ChatRequest
            {
                Question = "",
                History = workingHistory,
                Context = Array.Empty<SearchResult>(),
                SystemPrompt = closingSystem,
                Tools = Array.Empty<ToolDefinition>()
            }, collectToolCalls: false, ct);
            if (closing.Error is OperationCanceledException) yield break;
            if (closing.Error is null)
            {
                var closingRaw = closing.Text;
                var closingOutput = AgentOutputParser.Parse(closingRaw, request.MaxRounds);
                var (closingEvents, closingNextId) = EmitSteps(closingOutput.Steps, request.MaxRounds, stepId);
                stepId = closingNextId;
                foreach (var ev in closingEvents)
                    yield return ev;

                var closingAnswer = closingOutput.Answer;
                if (string.IsNullOrWhiteSpace(closingAnswer) &&
                    !string.IsNullOrWhiteSpace(closingRaw) &&
                    !AgentOutputParser.HasTraceLabels(closingRaw))
                    closingAnswer = closingRaw.Trim();
                if (!string.IsNullOrWhiteSpace(closingAnswer))
                {
                    yield return new AgentFinished(new AgentResult
                    {
                        Answer = closingAnswer,
                        Steps = closingOutput.Steps,
                        Context = collected.Values.ToList()
                    });
                    yield break;
                }
            }
        }

        // 轮数用尽仍未给出 Answer：兜底，避免空回答
        var fallback = collected.Count > 0
            ? Texts.Get("agentorchestrator.0165") +
              string.Join("\n\n", collected.Values.Take(5).Select(r =>
                  $"- {r.Chunk.DocumentName}：{Truncate(r.Chunk.Content, 160)}"))
            : Texts.Get("agentorchestrator.0166");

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

    /// <summary>
    /// 直接回答模式：保留"输入即自动检索"与流式输出，同时按需调用 time / web_search /
    /// memory / search 工具。模型不输出推理轨迹，Observation 回灌后继续生成答案。
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> RunDirectWithToolsAsync(
        AgentRequest request,
        IInferenceEngine engine,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var workingHistory = new List<ChatMessage>(request.History);
        // 预加载上下文与工具命中分开保存。只有答案确实建立在知识库资料上时才作为来源，
        // 否则（例如 time/weather 工具作答）弱相关的预加载片段会冒充引用。
        var collected = new Dictionary<Guid, SearchResult>();
        var preloaded = request.PreloadedContext ?? Array.Empty<SearchResult>();
        var usedNonRetrievalTool = false;
        var executedCalls = new HashSet<string>(StringComparer.Ordinal);
        var nativeToolsUsed = false;

        // 调用了非检索工具说明答案来自工具输出，此时只标注工具命中；
        // 未调用或仅调用检索工具时，预加载上下文与检索命中都可作为来源。
        IReadOnlyList<SearchResult> FinalContext() => usedNonRetrievalTool
            ? collected.Values.ToList()
            : preloaded.Concat(collected.Values)
                .GroupBy(r => r.Chunk.Id).Select(g => g.First()).ToList();

        var nextQuestion = request.Question;
        var observations = new List<string>();
        var maxRounds = Math.Max(1, Math.Min(request.MaxRounds, 4));
        yield return new AgentStatus(_tools.AnyEnabled(request)
            ? Texts.Get("agentorchestrator.0167") : Texts.Get("agentorchestrator.0168"));

        for (var round = 1; round <= maxRounds; round++)
        {
            if (ct.IsCancellationRequested)
            {
                yield return new AgentAnswerDelta(Texts.Get("agentorchestrator.0169"));
                yield break;
            }

            var toolDefinitions = request.EnableFunctionCalling
                ? _tools.GetDefinitions(request, direct: true)
                : Array.Empty<ToolDefinition>();
            var useNativeTools = toolDefinitions.Count > 0;
            nativeToolsUsed |= useNativeTools;
            var system = useNativeTools
                ? AgentPrompts.BuildDirectSystemPrompt("", _tools.AnyEnabled(request), nativeTools: true)
                : AgentPrompts.BuildDirectSystemPrompt(
                    _tools.BuildPrompt(request, direct: true), _tools.AnyEnabled(request));
            if (!string.IsNullOrWhiteSpace(request.MemoryPrompt))
                system = request.MemoryPrompt + "\n\n" + system;
            if (!string.IsNullOrWhiteSpace(request.SkillPrompt))
                system = request.SkillPrompt + "\n\n" + system;
            if (round == maxRounds)
                system += Texts.Get("agentorchestrator.0170");

            var chatRequest = new ChatRequest
            {
                Question = nextQuestion,
                History = workingHistory,
                Context = round == 1
                    ? request.PreloadedContext ?? Array.Empty<SearchResult>()
                    : Array.Empty<SearchResult>(), // 后续轮次的资料经 Observation 注入
                SystemPrompt = system,
                Tools = toolDefinitions,
                ToolChoice = useNativeTools ? "auto" : null
            };

            var turn = await GenerateTurnAsync(engine, chatRequest, useNativeTools, ct);
            if (turn.Error is not null)
            {
                var generationError = turn.Error is OperationCanceledException
                    ? Texts.Get("agentorchestrator.0171")
                    : Texts.Format("agentorchestrator.0172", turn.Error.Message);
                yield return new AgentAnswerDelta(generationError);
                yield return new AgentFinished(new AgentResult
                {
                    Answer = generationError,
                    Steps = Array.Empty<AgentStep>(),
                    Context = FinalContext()
                });
                yield break;
            }

            var rawText = turn.Text;
            var nativeCalls = turn.ToolCalls;

            // 原生 Function Calling：执行工具并把结果作为 tool 消息写回历史，继续生成最终答案
            if (nativeCalls.Count > 0)
            {
                if (round == 1)
                    workingHistory.Add(new ChatMessage
                    {
                        Role = MessageRole.User,
                        Content = request.Question
                    });

                var normalizedCalls = NormalizeNativeCalls(nativeCalls, round);
                workingHistory.Add(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    Content = rawText.Trim(),
                    ToolCalls = normalizedCalls
                });

                var madeProgress = false;
                var skippedDuplicate = false;
                foreach (var call in normalizedCalls)
                {
                    var tool = _tools.Find(call.Name);
                    var enabled = tool is not null && tool.IsEnabled(request);
                    var input = enabled ? tool!.NormalizeArguments(call.ArgumentsJson) : "";
                    var signature = CallSignature(call.Name, input);
                    var duplicate = enabled && executedCalls.Contains(signature);

                    ToolExecutionResult toolResult;
                    if (enabled && !duplicate)
                    {
                        executedCalls.Add(signature);
                        madeProgress = true;
                        yield return new AgentStatus(_tools.StatusText(call.Name, input));
                        toolResult = await _tools.ExecuteAsync(new AgentAction(call.Name, input), request, ct)
                            .ConfigureAwait(false);
                    }
                    else if (duplicate)
                    {
                        skippedDuplicate = true;
                        toolResult = new ToolExecutionResult
                        {
                            Observation = Texts.Get("agentorchestrator.0180"),
                            Failed = true
                        };
                    }
                    else
                    {
                        toolResult = new ToolExecutionResult
                        {
                            Observation = Texts.Get("agentorchestrator.0175"),
                            Failed = true
                        };
                    }

                    if (enabled && !duplicate)
                    {
                        if (!toolResult.IsRetrieval) usedNonRetrievalTool = true;
                        foreach (var hit in toolResult.Sources)
                            collected.TryAdd(hit.Chunk.Id, hit);
                    }

                    var observationText = toolResult.Observation;
                    observations.Add(observationText);
                    workingHistory.Add(new ChatMessage
                    {
                        Role = MessageRole.Tool,
                        Content = observationText,
                        ToolCallId = call.Id,
                        ToolName = call.Name
                    });
                }

                nextQuestion = "";
                if (skippedDuplicate && !madeProgress) break;
                continue;
            }

            var output = AgentOutputParser.ParseDirect(rawText, round);
            // 同 ReAct 路径：首轮把用户问题补进历史，否则工具调用后的下一轮丢问题
            if (round == 1)
                workingHistory.Add(new ChatMessage
                {
                    Role = MessageRole.User,
                    Content = request.Question
                });
            workingHistory.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = string.IsNullOrWhiteSpace(rawText) ? Texts.Get("agentorchestrator.0173") : rawText.Trim()
            });

            var action = output.Action;
            if (action is not null && _tools.IsEnabled(action.ToolName, request))
            {
                yield return new AgentStatus(_tools.StatusText(action.ToolName, action.Input));
                var toolResult = await _tools.ExecuteAsync(action, request, ct).ConfigureAwait(false);
                if (!toolResult.IsRetrieval) usedNonRetrievalTool = true;
                foreach (var hit in toolResult.Sources)
                    collected.TryAdd(hit.Chunk.Id, hit);
                var observationText = toolResult.Observation;
                observations.Add(observationText);
                nextQuestion = BuildObservationPrompt(observations)
                    + Texts.Get("agentorchestrator.0174");
                continue;
            }

            if (action is not null)
            {
                // 模型想用的工具未开启：提示改走已有信息，避免把 Action 原文当答案
                nextQuestion = Texts.Get("agentorchestrator.0175");
                continue;
            }

            // 未调用工具：把本轮输出作为最终答案流式送出
            var finalAnswer = output.Answer ?? rawText.Trim();
            if (finalAnswer.Length == 0) finalAnswer = Texts.Get("agentorchestrator.0176");
            foreach (var chunk in Split(finalAnswer, 16))
                yield return new AgentAnswerDelta(chunk);

            yield return new AgentFinished(new AgentResult
            {
                Answer = finalAnswer,
                Steps = Array.Empty<AgentStep>(),
                Context = FinalContext()
            });
            yield break;
        }

        // 原生函数调用模式下模型可能一直返回工具调用直至轮数用尽（或重复调用被跳过）。
        // 收尾时用一次不携带工具的推理强制生成最终答案，而不是把检索片段原文当作回答输出。
        if (nativeToolsUsed)
        {
            var closingSystem = AgentPrompts.BuildDirectSystemPrompt("", _tools.AnyEnabled(request),
                nativeTools: true) + Texts.Get("agentorchestrator.0179");
            if (!string.IsNullOrWhiteSpace(request.MemoryPrompt))
                closingSystem = request.MemoryPrompt + "\n\n" + closingSystem;
            if (!string.IsNullOrWhiteSpace(request.SkillPrompt))
                closingSystem = request.SkillPrompt + "\n\n" + closingSystem;

            var closing = await GenerateTurnAsync(engine, new ChatRequest
            {
                Question = "",
                History = workingHistory,
                Context = Array.Empty<SearchResult>(),
                SystemPrompt = closingSystem,
                Tools = Array.Empty<ToolDefinition>()
            }, collectToolCalls: false, ct);
            if (closing.Error is OperationCanceledException) yield break;
            if (closing.Error is null)
            {
                var closingText = closing.Text;
                var closingOutput = AgentOutputParser.ParseDirect(closingText, maxRounds + 1);
                var closingAnswer = closingOutput.Answer ?? closingText.Trim();
                if (closingAnswer.Length > 0)
                {
                    foreach (var chunk in Split(closingAnswer, 16))
                        yield return new AgentAnswerDelta(chunk);
                    yield return new AgentFinished(new AgentResult
                    {
                        Answer = closingAnswer,
                        Steps = Array.Empty<AgentStep>(),
                        Context = FinalContext()
                    });
                    yield break;
                }
            }
        }

        var finalContext = FinalContext();
        var fallback = finalContext.Count > 0
            ? Texts.Get("agentorchestrator.0177") +
              string.Join("\n\n", finalContext.Take(5).Select(r =>
                  $"- {r.Chunk.DocumentName}：{Truncate(r.Chunk.Content, 160)}"))
            : Texts.Get("agentorchestrator.0178");
        foreach (var chunk in Split(fallback, 16))
            yield return new AgentAnswerDelta(chunk);
        yield return new AgentFinished(new AgentResult
        {
            Answer = fallback,
            Steps = Array.Empty<AgentStep>(),
            Context = finalContext
        });
    }

    private sealed record TurnOutcome(string Text, List<ToolInvocation> ToolCalls, Exception? Error);

    private static async Task<TurnOutcome> GenerateTurnAsync(
        IInferenceEngine engine,
        ChatRequest request,
        bool collectToolCalls,
        CancellationToken ct)
    {
        var raw = new StringBuilder();
        var calls = new List<ToolInvocation>();
        try
        {
            await foreach (var ev in engine.GenerateEventsAsync(request, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                switch (ev)
                {
                    case InferenceTextDelta delta:
                        raw.Append(delta.Text);
                        break;
                    case InferenceToolCall call when collectToolCalls &&
                                                       !string.IsNullOrWhiteSpace(call.Call.Name):
                        calls.Add(call.Call);
                        break;
                }
            }
            return new TurnOutcome(raw.ToString(), calls, null);
        }
        catch (Exception ex)
        {
            return new TurnOutcome(raw.ToString(), calls, ex);
        }
    }

    private static string CallSignature(string name, string input)
        => name.Trim().ToLowerInvariant() + "\u001f" + input.Trim();

    private static List<ToolInvocation> NormalizeNativeCalls(List<ToolInvocation> calls, int round)
    {
        var normalized = new List<ToolInvocation>(calls.Count);
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            normalized.Add(new ToolInvocation
            {
                Id = string.IsNullOrWhiteSpace(call.Id) ? $"call_{round}_{i + 1}" : call.Id.Trim(),
                Name = call.Name.Trim(),
                ArgumentsJson = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson.Trim()
            });
        }
        return normalized;
    }

    private static IEnumerable<string> Split(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
            yield return text.Substring(i, Math.Min(size, text.Length - i));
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
            // Added 必须携带初始快照：step 随后会被下面的 delta 累加修改，
            // 若直接传同一个引用，等 UI 消费 Added 时 Step.Text 已是完整文本，
            // 再叠加 delta 就会显示成两遍（例如 ip() 变成 ip()ip()）。
            events.Add(new AgentStepAdded(new AgentStep
            {
                Id = step.Id, Kind = step.Kind, Round = step.Round,
                Text = step.Text, IsStreaming = step.IsStreaming
            }));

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

    /// <summary>
    /// 把本轮之前的全部工具观察拼成下一轮的用户输入。
    /// 只有一个观察时保持原来的 "Observation:\n…" 形状；多个观察按顺序编号，
    /// 并在总长度超限时从最早的开始舍弃，避免长工具输出把上下文顶满。
    /// </summary>
    private static string BuildObservationPrompt(List<string> observations)
    {
        const int maxChars = 6000;
        if (observations.Count == 1) return "Observation:\n" + observations[0];

        var kept = new List<string>();
        var total = 0;
        for (var i = observations.Count - 1; i >= 0; i--)
        {
            var block = $"Observation {i + 1}:\n{observations[i]}";
            if (kept.Count > 0 && total + block.Length > maxChars) break;
            kept.Insert(0, block);
            total += block.Length;
        }

        var dropped = kept.Count < observations.Count;
        return (dropped ? "…\n\n" : "") + string.Join("\n\n", kept);
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
