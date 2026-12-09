 namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Persistence;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>对话页：会话列表持久化 + 本地 Ollama / 在线 API 引擎切换 + 流式输出。</summary>
public sealed partial class ChatViewModel : ViewModelBase
{
    private readonly OllamaInferenceEngine _localEngine;
    private readonly OnlineInferenceEngine _onlineEngine;
    private readonly OnlineApiService _onlineApi;
    private readonly IChatStore _store;
    private readonly IRetrievalService _retrieval;
    private readonly IDocumentStore _documentStore;
    private readonly IAgentOrchestrator _agent;
    private readonly IMemoryManager _memory;
    private readonly MemoryTool _memoryTool;
    private readonly AppConfig _config;
    private readonly string _localModel;
    private CancellationTokenSource? _activeCts;
    private bool _suppressSelection;
    private bool _hasRetrieved;

    public ObservableCollection<ConversationItemViewModel> Conversations { get; } = new();
    public ObservableCollection<ChatBubbleViewModel> Messages { get; } = new();
    public ObservableCollection<KnowledgeBaseChoiceViewModel> KnowledgeBaseChoices { get; } = new();

    /// <summary>当前会话变化后通知视图刷新会话列表高亮。</summary>
    public event Action? ConversationSelectionChanged;

    [ObservableProperty] private ConversationItemViewModel? selectedConversation;
    [ObservableProperty] private string input = "";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isLocal = true;
    [ObservableProperty] private string engineLabel = "正在检测引擎…";
    [ObservableProperty] private string hint = "";
    [ObservableProperty] private string onlineSummary = "";
    [ObservableProperty] private bool useKnowledgeBase = true;
    [ObservableProperty] private string retrievalSummary = "知识库检索：开启（全部知识库）";
    [ObservableProperty] private KnowledgeBaseChoiceViewModel? selectedKnowledgeBase;

    private AgentMode agentMode = AgentMode.Direct;
    public AgentMode AgentMode
    {
        get => agentMode;
        set
        {
            if (SetProperty(ref agentMode, value))
                OnPropertyChanged(nameof(SelectedAgentModeChoice));
        }
    }

    /// <summary>范式选项（供 UI 下拉框展示）。</summary>
    public IReadOnlyList<AgentModeChoice> AgentModes { get; } = new[]
    {
        new AgentModeChoice(AgentMode.Direct, "直接回答"),
        new AgentModeChoice(AgentMode.ReAct, "ReAct（推理-行动）"),
        new AgentModeChoice(AgentMode.PlanAndSolve, "Plan-and-Solve（规划-求解）")
    };

    /// <summary>ComboBox 绑定项，与 AgentMode 双向同步。</summary>
    public AgentModeChoice SelectedAgentModeChoice
    {
        get => AgentModes.First(c => c.Mode == agentMode);
        set => AgentMode = value.Mode;
    }

    public bool CanSend => !IsBusy && !string.IsNullOrWhiteSpace(Input) && SelectedConversation is not null;

    public ChatViewModel(OllamaInferenceEngine localEngine, OnlineInferenceEngine onlineEngine,
        OnlineApiService onlineApi, IChatStore store, IRetrievalService retrieval,
        IDocumentStore documentStore, IAgentOrchestrator agent, IMemoryManager memory,
        MemoryTool memoryTool, AppConfig config)
    {
        _localEngine = localEngine;
        _onlineEngine = onlineEngine;
        _onlineApi = onlineApi;
        _store = store;
        _retrieval = retrieval;
        _documentStore = documentStore;
        _agent = agent;
        _memory = memory;
        _memoryTool = memoryTool;
        _config = config;
        _localModel = config.LocalChatModel;
        IsLocal = !string.Equals(config.DefaultEngine, "Online", StringComparison.OrdinalIgnoreCase);
        _ = InitializeAsync();
        _ = RefreshEngineAsync();
        _ = LoadKnowledgeBaseChoicesAsync();
    }

    private async Task LoadKnowledgeBaseChoicesAsync()
    {
        try
        {
            var kbs = await _documentStore.ListKnowledgeBasesAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                KnowledgeBaseChoices.Clear();
                KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(null, "全部知识库"));
                foreach (var kb in kbs)
                    KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(kb.Id, kb.Name));
                SelectedKnowledgeBase = KnowledgeBaseChoices[0];
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                RetrievalSummary = $"知识库列表加载失败：{ex.Message}");
        }
    }

    partial void OnUseKnowledgeBaseChanged(bool value) => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    partial void OnSelectedKnowledgeBaseChanged(KnowledgeBaseChoiceViewModel? value)
        => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    private void UpdateRetrievalSummary(IReadOnlyList<SearchResult> context)
    {
        if (!UseKnowledgeBase)
        {
            RetrievalSummary = "知识库检索：已关闭，按通用知识回答";
            return;
        }
        if (!_hasRetrieved)
        {
            RetrievalSummary = $"知识库检索（{SelectedKnowledgeBase?.Name ?? "全部知识库"}）：已开启，输入问题后自动检索";
            return;
        }
        if (context.Count == 0)
        {
            RetrievalSummary = $"知识库检索（{SelectedKnowledgeBase?.Name ?? "全部知识库"}）：未命中，按通用知识回答";
            return;
        }

        var names = context.Select(r => r.Chunk.DocumentName ?? "文档")
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(3);
        RetrievalSummary = $"知识库检索（{SelectedKnowledgeBase?.Name ?? "全部知识库"}）：命中 {context.Count} 条 · {string.Join("、", names)}";
    }

    private async Task InitializeAsync()
    {
        try
        {
            var conversations = await _store.ListConversationsAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _suppressSelection = true;
                foreach (var c in conversations)
                    Conversations.Add(ToItem(c));
                _suppressSelection = false;

                if (Conversations.Count > 0)
                    SelectedConversation = Conversations[0];
                else
                    _ = CreateConversationAsync();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"加载会话失败：{ex.Message}");
        }
    }

    partial void OnSelectedConversationChanged(ConversationItemViewModel? value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
        foreach (var c in Conversations)
            c.IsSelected = ReferenceEquals(c, value);
        ConversationSelectionChanged?.Invoke();
        if (_suppressSelection || value is null)
        {
            Messages.Clear();
            return;
        }
        _ = LoadMessagesAsync(value);
    }

    /// <summary>供会话项点击调用，切换当前会话。</summary>
    public void SelectConversation(ConversationItemViewModel item)
    {
        if (!ReferenceEquals(SelectedConversation, item))
            SelectedConversation = item;
    }

    /// <summary>
    /// 视图加载后调用：重建集合以触发 CollectionChanged，确保 ItemsControl 生成容器
    /// （Singleton VM 在窗口 DataContext 绑定前即填充集合时，Avalonia 偶发不生成项容器）。
    /// </summary>
    public async Task ReloadConversationsAsync()
    {
        try
        {
            var conversations = await _store.ListConversationsAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var selectedId = SelectedConversation?.Id;
                Conversations.Clear();
                foreach (var c in conversations)
                    Conversations.Add(ToItem(c));
                var target = selectedId.HasValue
                    ? Conversations.FirstOrDefault(c => c.Id == selectedId.Value)
                    : null;
                SelectedConversation = target ?? Conversations.FirstOrDefault();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"加载会话失败：{ex.Message}");
        }
    }

    private async Task LoadMessagesAsync(ConversationItemViewModel item)
    {
        if (IsBusy) _activeCts?.Cancel();

        try
        {
            var messages = await _store.GetMessagesAsync(item.Id, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // 切换太快时只应用最后一次选择
                if (!ReferenceEquals(SelectedConversation, item)) return;
                Messages.Clear();
                foreach (var m in messages)
                    Messages.Add(ToBubble(m));
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"加载消息失败：{ex.Message}");
        }
    }

    partial void OnIsLocalChanged(bool value)
    {
        _ = RefreshEngineAsync();
        _ = PersistCurrentEngineAsync();
    }

    private async Task PersistCurrentEngineAsync()
    {
        var item = SelectedConversation;
        if (item is null) return;
        item.EngineKind = IsLocal ? EngineKind.Local : EngineKind.Online;
        var conversation = new Conversation
        {
            Id = item.Id, Title = item.Title, EngineKind = item.EngineKind,
            CreatedAt = item.CreatedAt, UpdatedAt = item.UpdatedAt
        };
        try { await _store.UpdateConversationAsync(conversation, CancellationToken.None); }
        catch { /* 引擎标记更新失败不影响对话 */ }
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    partial void OnInputChanged(string value)
    {
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
    }

    private async Task RefreshEngineAsync()
    {
        try
        {
            var (config, _) = await _onlineApi.LoadDefaultAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
                    OnlineSummary = "未配置（去设置页填写）";
                else
                    OnlineSummary = $"{config.DisplayName} · {config.DefaultModel ?? "未指定模型"}";

                if (IsLocal)
                {
                    EngineLabel = $"本地 Ollama · {_localModel}";
                    Hint = "本地模型需先安装并启动 Ollama；未安装时可切到在线引擎。";
                }
                else if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
                {
                    EngineLabel = "在线引擎 · 未配置";
                    Hint = "请到「设置」页填写 API 地址与密钥并保存，或切换到本地引擎。";
                }
                else
                {
                    EngineLabel = $"在线 · {OnlineSummary}";
                    Hint = "";
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => EngineLabel = $"引擎检测失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void UseLocal() => IsLocal = true;

    [RelayCommand]
    private void UseOnline() => IsLocal = false;

    [RelayCommand]
    private async Task NewConversation()
    {
        if (IsBusy) _activeCts?.Cancel();
        await CreateConversationAsync();
    }

    private async Task CreateConversationAsync()
    {
        var conversation = new Conversation
        {
            Title = "新对话",
            EngineKind = IsLocal ? EngineKind.Local : EngineKind.Online
        };
        try
        {
            await _store.CreateConversationAsync(conversation, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"新建会话失败：{ex.Message}");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var item = ToItem(conversation);
            Conversations.Insert(0, item);
            SelectedConversation = item;
            Messages.Clear();
            Input = "";
        });
    }

    [RelayCommand]
    private async Task DeleteConversation()
    {
        var item = SelectedConversation;
        if (item is null) return;
        if (IsBusy) _activeCts?.Cancel();

        try
        {
            await _store.DeleteConversationAsync(item.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"删除会话失败：{ex.Message}");
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var index = Conversations.IndexOf(item);
            Conversations.Remove(item);
            _suppressSelection = true;
            SelectedConversation = Conversations.Count > 0
                ? Conversations[Math.Min(index, Conversations.Count - 1)] : null;
            _suppressSelection = false;
            if (SelectedConversation is not null)
                _ = LoadMessagesAsync(SelectedConversation);
            else
                _ = CreateConversationAsync();
        });
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        var conversation = SelectedConversation;
        if (IsBusy || string.IsNullOrWhiteSpace(Input) || conversation is null) return;

        var conversationId = conversation.Id;
        var question = Input.Trim();
        var isFirstMessage = Messages.Count == 0;
        var history = Messages
            .Where(m => !m.IsPending && !m.IsError)
            .Select(m => new ChatMessage
            {
                Role = m.IsUser ? MessageRole.User : MessageRole.Assistant,
                Content = m.Content
            })
            .ToList();

        var mode = AgentMode;
        IsBusy = true;
        Hint = "";
        RetrievalSummary = mode == AgentMode.Direct
            ? (UseKnowledgeBase ? "正在检索知识库…" : "知识库检索：已关闭，按通用知识回答")
            : $"{ModeLabel(mode)} 多轮推理中…";
        _activeCts = new CancellationTokenSource();
        var token = _activeCts.Token;

        Input = "";
        Messages.Add(new ChatBubbleViewModel { IsUser = true, Content = question });
        var answer = new ChatBubbleViewModel
        {
            IsUser = false, Content = "", IsPending = true, AgentMode = mode
        };
        Messages.Add(answer);

        // 用户消息立即落库；回答写回发送时的会话，避免中途切换导致串会话
        await PersistMessageAsync(conversationId, MessageRole.User, question);
        if (isFirstMessage)
            await AutoTitleAsync(conversation, question);

        var engine = IsLocal ? (Core.Abstractions.IInferenceEngine)_localEngine : _onlineEngine;
        var text = new System.Text.StringBuilder();
        IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();
        IReadOnlyList<AgentStepDto> stepDtos = Array.Empty<AgentStepDto>();

        // 记忆检索：把相关的长期记忆作为 system prompt 片段注入本轮问答
        var memoryPrompt = await BuildMemoryPromptAsync(question, conversationId, token);

        try
        {
            if (mode == AgentMode.Direct)
                (text, context) = await RunDirectAsync(question, history, engine, token, answer, memoryPrompt);
            else
                (text, context, stepDtos) = await RunAgentAsync(
                    question, history, engine, mode, token, answer, memoryPrompt);
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = text.Length > 0 ? text + "\n\n[已停止生成]" : "[已停止生成]";
                answer.IsPending = false;
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = $"调用失败：{ex.Message}";
                answer.IsError = true;
                answer.IsPending = false;
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsBusy = false);
            _activeCts.Dispose();
            _activeCts = null;
        }

        if (text.Length > 0)
        {
            await PersistMessageAsync(conversationId, MessageRole.Assistant, answer.Content,
                BuildCitations(context), mode, stepDtos);
            await RecordMemoryAsync(question, answer.Content, conversationId, context.Count > 0);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            conversation.UpdatedAt = DateTimeOffset.Now;
            if (ReferenceEquals(SelectedConversation, conversation))
            {
                var index = Conversations.IndexOf(conversation);
                if (index > 0) Conversations.Move(index, 0);
            }
        });
    }

    /// <summary>检索相关长期记忆并格式化为 system prompt 片段；失败/关闭时返回空串。</summary>
    private async Task<string> BuildMemoryPromptAsync(string question, Guid sessionId, CancellationToken ct)
    {
        if (!_config.MemoryEnabled) return "";
        try
        {
            var hits = await _memory.RetrieveAsync(new MemoryQuery
            {
                Query = question,
                Limit = 3,
                Kinds = new[] { MemoryKind.Semantic, MemoryKind.Episodic },
                MinImportance = 0.3,
                SessionId = sessionId
            }, ct);
            if (hits.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("以下是关于用户/过往对话的相关记忆，必要时可作为背景（不要原样复述）：");
            foreach (var h in hits)
                sb.AppendLine($"- [{h.Item.Kind}] {h.Item.Content}");
            return sb.ToString().TrimEnd();
        }
        catch
        {
            return ""; // 记忆不可用不应阻断问答
        }
    }

    /// <summary>回答后把本轮 Q&A 写入工作记忆，重要内容提升到情景记忆。</summary>
    private async Task RecordMemoryAsync(string question, string answerText, Guid sessionId,
        bool hasSources)
    {
        if (!_config.MemoryEnabled || !_config.MemoryAutoRecord || string.IsNullOrWhiteSpace(answerText)) return;
        try
        {
            var content = $"用户问：{Truncate(question, 120)}\n回答摘要：{Truncate(answerText, 200)}";
            var importance = hasSources ? 0.7 : 0.5;
            await _memory.AddAsync(new MemoryItem
            {
                Kind = MemoryKind.Working,
                Content = content,
                Importance = importance,
                SessionId = sessionId
            });
            if (hasSources)
            {
                await _memory.AddAsync(new MemoryItem
                {
                    Kind = MemoryKind.Episodic,
                    Content = content,
                    Importance = 0.7,
                    SessionId = sessionId
                });
            }
        }
        catch { /* 记忆写入失败不影响回答 */ }
    }

    private static string Truncate(string text, int max)
        => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";

    private static string ModeLabel(AgentMode mode) => mode switch
    {
        AgentMode.ReAct => "ReAct",
        AgentMode.PlanAndSolve => "Plan-and-Solve",
        _ => "直接回答"
    };

    /// <summary>原有单次 RAG 路径：检索一次 → 单轮流式生成。</summary>
    private async Task<(System.Text.StringBuilder Text, IReadOnlyList<SearchResult> Context)> RunDirectAsync(
        string question, IReadOnlyList<ChatMessage> history, Core.Abstractions.IInferenceEngine engine,
        CancellationToken token, ChatBubbleViewModel answer, string memoryPrompt = "")
    {
        IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();
        if (UseKnowledgeBase)
        {
            try
            {
                var scope = new RetrievalScope
                {
                    KnowledgeBaseIds = SelectedKnowledgeBase?.Id is { } kbId
                        ? new[] { kbId } : Array.Empty<Guid>(),
                    TopK = 5,
                    EnableMqe = _config.RetrievalMqeEnabled,
                    EnableHyde = _config.RetrievalHydeEnabled
                };
                context = await _retrieval.RetrieveAsync(question, scope, token);
            }
            catch (Exception ex)
            {
                context = Array.Empty<SearchResult>();
                await Dispatcher.UIThread.InvokeAsync(() =>
                    RetrievalSummary = $"知识库检索失败：{ex.Message}（按通用知识回答）");
            }
            _hasRetrieved = true;
            await Dispatcher.UIThread.InvokeAsync(() => UpdateRetrievalSummary(context));
        }

        await Dispatcher.UIThread.InvokeAsync(() => answer.Sources = FormatSources(BuildCitations(context)));
        var text = new System.Text.StringBuilder();
        var request = new ChatRequest
        {
            Question = question, History = history, Context = context,
            SystemPrompt = string.IsNullOrWhiteSpace(memoryPrompt) ? null : memoryPrompt
        };
        await foreach (var piece in engine.GenerateAsync(request, token).ConfigureAwait(true))
        {
            token.ThrowIfCancellationRequested();
            text.Append(piece);
            var snapshot = text.ToString();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = snapshot;
                answer.IsPending = false;
            });
        }
        if (text.Length == 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = "（未收到回答内容）";
                answer.IsPending = false;
            });
        }
        return (text, context);
    }

    /// <summary>Agent 多轮路径：消费编排器事件流，实时构建轨迹步骤。</summary>
    private async Task<(System.Text.StringBuilder Text, IReadOnlyList<SearchResult> Context,
        IReadOnlyList<AgentStepDto> Steps)> RunAgentAsync(
        string question, IReadOnlyList<ChatMessage> history, Core.Abstractions.IInferenceEngine engine,
        AgentMode mode, CancellationToken token, ChatBubbleViewModel answer, string memoryPrompt = "")
    {
        var request = new AgentRequest
        {
            Question = question,
            History = history,
            Mode = mode,
            KnowledgeBaseId = SelectedKnowledgeBase?.Id,
            UseKnowledgeBase = UseKnowledgeBase,
            UseMemory = _config.MemoryEnabled,
            MemoryPrompt = memoryPrompt,
            EnableMqe = _config.RetrievalMqeEnabled,
            EnableHyde = _config.RetrievalHydeEnabled,
            TopK = 5
        };

        var byId = new Dictionary<int, AgentStepViewModel>();
        var stepIndexById = new Dictionary<int, int>();
        var steps = new List<AgentStepDto>();
        var text = new System.Text.StringBuilder();
        IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();

        await foreach (var ev in _agent.RunAsync(request, engine, token).ConfigureAwait(true))
        {
            token.ThrowIfCancellationRequested();
            switch (ev)
            {
                case AgentStatus status:
                    await Dispatcher.UIThread.InvokeAsync(() => Hint = status.Message);
                    break;

                case AgentStepAdded added:
                    var vm = new AgentStepViewModel
                    {
                        Id = added.Step.Id, Kind = added.Step.Kind,
                        Round = added.Step.Round, Text = added.Step.Text,
                        IsStreaming = added.Step.IsStreaming
                    };
                    byId[added.Step.Id] = vm;
                    stepIndexById[added.Step.Id] = steps.Count;
                    steps.Add(new AgentStepDto
                    {
                        Kind = added.Step.Kind, Text = added.Step.Text, Round = added.Step.Round
                    });
                    await Dispatcher.UIThread.InvokeAsync(() => answer.Steps.Add(vm));
                    break;

                case AgentStepDelta delta:
                    if (byId.TryGetValue(delta.StepId, out var target))
                    {
                        target.Text += delta.Delta;
                        if (stepIndexById.TryGetValue(delta.StepId, out var idx))
                            steps[idx] = steps[idx] with { Text = target.Text };
                    }
                    break;

                case AgentStepFinished finished:
                    if (byId.TryGetValue(finished.StepId, out var done))
                        await Dispatcher.UIThread.InvokeAsync(() => done.IsStreaming = false);
                    break;

                case AgentFinished finishedEvent:
                    text.Clear();
                    text.Append(finishedEvent.Result.Answer);
                    context = finishedEvent.Result.Context;
                    break;
            }
        }

        // Agent 轨迹里同步一份最终答案到 Content，兼容 Markdown 渲染与历史还原
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            answer.Content = text.ToString();
            answer.IsPending = false;
            answer.Sources = FormatSources(BuildCitations(context));
            if (text.Length == 0)
                answer.Content = "（未收到回答内容）";
        });
        return (text, context, steps);
    }

    /// <summary>把检索片段的文档名/位置序列化到消息记录。</summary>
    private static string? BuildCitations(IReadOnlyList<SearchResult> context)
    {
        if (context.Count == 0) return null;
        var sources = context.Select(r =>
        {
            var loc = string.IsNullOrWhiteSpace(r.Chunk.SourceLocation) ? "" : $"（{r.Chunk.SourceLocation}）";
            return $"{r.Chunk.DocumentName ?? "文档"}{loc}";
        }).Distinct().ToArray();
        return JsonSerializer.Serialize(sources,
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>兼容早期直接存明文的情况。</summary>
    private static string FormatSources(string? citationsJson)
    {
        if (string.IsNullOrWhiteSpace(citationsJson)) return "";
        try
        {
            var sources = JsonSerializer.Deserialize<string[]>(citationsJson);
            return sources is null ? "" : string.Join("、", sources);
        }
        catch (JsonException)
        {
            return citationsJson;
        }
    }

    private async Task PersistMessageAsync(Guid conversationId, MessageRole role, string content,
        string? citationsJson = null, AgentMode mode = AgentMode.Direct,
        IReadOnlyList<AgentStepDto>? steps = null)
    {
        try
        {
            string? stepsJson = null;
            if (steps is { Count: > 0 })
                stepsJson = JsonSerializer.Serialize(steps,
                    new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            await _store.AppendMessageAsync(new Message
            {
                ConversationId = conversationId, Role = role, Content = content,
                CitationsJson = citationsJson, AgentMode = mode, StepsJson = stepsJson
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"保存消息失败：{ex.Message}");
        }
    }

    /// <summary>把持久化的消息还原成气泡（含 Agent 轨迹步骤）。</summary>
    private static ChatBubbleViewModel ToBubble(Message m)
    {
        var bubble = new ChatBubbleViewModel
        {
            IsUser = m.Role == MessageRole.User,
            Content = m.Content,
            Sources = FormatSources(m.CitationsJson),
            AgentMode = m.AgentMode ?? AgentMode.Direct
        };
        if (!string.IsNullOrWhiteSpace(m.StepsJson))
        {
            try
            {
                var dtos = JsonSerializer.Deserialize<List<AgentStepDto>>(m.StepsJson);
                if (dtos is not null)
                {
                    var id = 1;
                    foreach (var dto in dtos)
                        bubble.Steps.Add(new AgentStepViewModel
                        {
                            Id = id++, Kind = dto.Kind, Round = dto.Round,
                            Text = dto.Text, IsStreaming = false
                        });
                }
            }
            catch (JsonException) { /* 旧数据或损坏 JSON：降级为普通回答 */ }
        }
        return bubble;
    }

    private async Task AutoTitleAsync(ConversationItemViewModel item, string question)
    {
        if (!string.Equals(item.Title, "新对话", StringComparison.Ordinal)) return;
        var title = question.Length > 24 ? question[..24] + "…" : question;
        item.Title = title;
        var conversation = new Conversation
        {
            Id = item.Id, Title = title, EngineKind = item.EngineKind,
            CreatedAt = item.CreatedAt, UpdatedAt = item.UpdatedAt
        };
        try { await _store.UpdateConversationAsync(conversation, CancellationToken.None); }
        catch { /* 标题更新失败不影响对话 */ }
    }

    [RelayCommand]
    private void Stop() => _activeCts?.Cancel();

    [RelayCommand]
    private async Task Clear()
    {
        if (IsBusy) _activeCts?.Cancel();
        var item = SelectedConversation;
        if (item is null) return;
        try
        {
            await _store.ClearMessagesAsync(item.Id, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() => Messages.Clear());
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = $"清空失败：{ex.Message}");
        }
    }

    private ConversationItemViewModel ToItem(Conversation c) => new()
    {
        Id = c.Id, Title = c.Title, EngineKind = c.EngineKind,
        CreatedAt = c.CreatedAt, UpdatedAt = c.UpdatedAt, Owner = this
    };
}

/// <summary>会话列表项。</summary>
public sealed partial class ConversationItemViewModel : ViewModelBase
{
    public Guid Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public ChatViewModel? Owner { get; init; }

    [ObservableProperty] private string title = "";
    [ObservableProperty] private EngineKind engineKind;
    [ObservableProperty] private DateTimeOffset updatedAt;
    [ObservableProperty] private bool isSelected;

    public string UpdatedText => UpdatedAt.ToString("MM-dd HH:mm");
    public string EngineText => EngineKind == EngineKind.Local ? "本地" : "在线";

    [RelayCommand]
    private void Select() => Owner?.SelectConversation(this);

    partial void OnUpdatedAtChanged(DateTimeOffset value)
    {
        OnPropertyChanged(nameof(UpdatedText));
    }

    partial void OnEngineKindChanged(EngineKind value)
    {
        OnPropertyChanged(nameof(EngineText));
    }
}

/// <summary>单条对话气泡。</summary>
public sealed partial class ChatBubbleViewModel : ViewModelBase
{
    [ObservableProperty] private bool isUser;
    [ObservableProperty] private string content = "";
    [ObservableProperty] private bool isPending;
    [ObservableProperty] private bool isError;
    [ObservableProperty] private string sources = "";
    [ObservableProperty] private AgentMode agentMode = AgentMode.Direct;
    /// <summary>Agent 轨迹步骤；Direct 模式为空。</summary>
    public ObservableCollection<AgentStepViewModel> Steps { get; } = new();
}

/// <summary>Agent 轨迹中的一步（UI 绑定用）。</summary>
public sealed partial class AgentStepViewModel : ViewModelBase
{
    [ObservableProperty] private int id;
    [ObservableProperty] private AgentStepKind kind;
    [ObservableProperty] private int round;
    [ObservableProperty] private string text = "";
    [ObservableProperty] private bool isStreaming;
    /// <summary>Thought 步骤默认折叠，其余默认展开。</summary>
    [ObservableProperty] private bool isExpanded;
}

/// <summary>范式下拉选项。</summary>
public sealed record AgentModeChoice(AgentMode Mode, string Label)
{
    public override string ToString() => Label;
}

/// <summary>对话页知识库范围选项；Id 为空表示检索全部知识库。</summary>
public sealed record KnowledgeBaseChoiceViewModel(Guid? Id, string Name);
