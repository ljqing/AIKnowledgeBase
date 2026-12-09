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
using AIKnowledgeBase.Core;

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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigSummary))]
    private string engineLabel = Texts.Get("chat.0002");
    [ObservableProperty] private string hint = "";
    [ObservableProperty] private string onlineSummary = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigSummary))]
    private bool useKnowledgeBase = true;
    [ObservableProperty] private string retrievalSummary = Texts.Get("chat.0003");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigSummary))]
    private KnowledgeBaseChoiceViewModel? selectedKnowledgeBase;

    /// <summary>顶部配置卡片是否收起；收起后消息区自动占据释放出来的高度。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigToggleText))]
    private bool isConfigCollapsed;

    /// <summary>收起状态下的一行摘要：引擎 · 回答范式 · 知识库检索状态。</summary>
    public string ConfigSummary => Texts.Format("chat.config.summary",
        EngineLabel,
        SelectedAgentModeChoice.Label,
        UseKnowledgeBase
            ? Texts.Format("chat.config.kbOn", SelectedKnowledgeBase?.Name ?? Texts.Get("chat.allKnowledgeBases"))
            : Texts.Get("chat.config.kbOff"));

    /// <summary>折叠按钮文案随展开/收起状态切换。</summary>
    public string ConfigToggleText => IsConfigCollapsed
        ? Texts.Get("chat.config.expand")
        : Texts.Get("chat.config.collapse");

    private AgentMode agentMode = AgentMode.Direct;
    public AgentMode AgentMode
    {
        get => agentMode;
        set
        {
            if (SetProperty(ref agentMode, value))
            {
                OnPropertyChanged(nameof(SelectedAgentModeChoice));
                OnPropertyChanged(nameof(ConfigSummary));
            }
        }
    }

    /// <summary>范式选项（供 UI 下拉框展示）。</summary>
    public IReadOnlyList<AgentModeChoice> AgentModes { get; } = new[]
    {
        new AgentModeChoice(AgentMode.Direct, Texts.Get("chat.0004")),
        new AgentModeChoice(AgentMode.ReAct, Texts.Get("chat.0005")),
        new AgentModeChoice(AgentMode.PlanAndSolve, Texts.Get("chat.0006"))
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
                KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(null, Texts.Get("chat.0007")));
                foreach (var kb in kbs)
                    KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(kb.Id, kb.Name));
                SelectedKnowledgeBase = KnowledgeBaseChoices[0];
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                RetrievalSummary = Texts.Format("chat.0008", ex.Message));
        }
    }

    partial void OnUseKnowledgeBaseChanged(bool value) => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    partial void OnSelectedKnowledgeBaseChanged(KnowledgeBaseChoiceViewModel? value)
        => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    private void UpdateRetrievalSummary(IReadOnlyList<SearchResult> context)
    {
        if (!UseKnowledgeBase)
        {
            RetrievalSummary = Texts.Get("chat.0009");
            return;
        }
        if (!_hasRetrieved)
        {
            RetrievalSummary = Texts.Format("chat.0010", SelectedKnowledgeBase?.Name ?? Texts.Get("chat.allKnowledgeBases"));
            return;
        }
        if (context.Count == 0)
        {
            RetrievalSummary = Texts.Format("chat.0011", SelectedKnowledgeBase?.Name ?? Texts.Get("chat.allKnowledgeBases"));
            return;
        }

        var names = context.Select(r => r.Chunk.DocumentName ?? Texts.Get("chat.0012"))
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(3);
        RetrievalSummary = Texts.Format("chat.0013", SelectedKnowledgeBase?.Name ?? Texts.Get("chat.allKnowledgeBases"), context.Count, string.Join("、", names));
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0014", ex.Message));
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0015", ex.Message));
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0016", ex.Message));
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
                    OnlineSummary = Texts.Get("chat.0017");
                else
                    OnlineSummary = Texts.Format("chat.0018", config.DisplayName, config.DefaultModel ?? Texts.Get("chat.unspecifiedModel"));

                if (IsLocal)
                {
                    EngineLabel = Texts.Format("chat.0019", _localModel);
                    Hint = Texts.Get("chat.0020");
                }
                else if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
                {
                    EngineLabel = Texts.Get("chat.0021");
                    Hint = Texts.Get("chat.0022");
                }
                else
                {
                    EngineLabel = Texts.Format("chat.0023", OnlineSummary);
                    Hint = "";
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => EngineLabel = Texts.Format("chat.0024", ex.Message));
        }
    }

    [RelayCommand]
    private void UseLocal() => IsLocal = true;

    [RelayCommand]
    private void UseOnline() => IsLocal = false;

    /// <summary>收起/展开顶部配置卡片，扩大或还原对话显示区域。</summary>
    [RelayCommand]
    private void ToggleConfig() => IsConfigCollapsed = !IsConfigCollapsed;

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
            Title = Texts.Get("chat.0025"),
            EngineKind = IsLocal ? EngineKind.Local : EngineKind.Online
        };
        try
        {
            await _store.CreateConversationAsync(conversation, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0026", ex.Message));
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0027", ex.Message));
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
            ? (UseKnowledgeBase ? Texts.Get("chat.0028") : Texts.Get("chat.0029"))
            : Texts.Format("chat.0030", ModeLabel(mode));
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
                answer.Content = text.Length > 0 ? text + Texts.Get("chat.0031") : Texts.Get("chat.0032");
                answer.IsPending = false;
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = Texts.Format("chat.0033", ex.Message);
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
            sb.AppendLine(Texts.Get("chat.0034"));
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
            var content = Texts.Format("chat.0035", Truncate(question, 120), Truncate(answerText, 200));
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
        _ => Texts.Get("chat.0036")
    };

    /// <summary>
    /// 直接回答路径：检索一次知识库后交给编排器，模型可按需调用 time / web_search /
    /// memory / search；不生成推理轨迹，答案仍以流式片段写入气泡。
    /// </summary>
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
                    RetrievalSummary = Texts.Format("chat.0037", ex.Message));
            }
            _hasRetrieved = true;
            await Dispatcher.UIThread.InvokeAsync(() => UpdateRetrievalSummary(context));
        }

        await Dispatcher.UIThread.InvokeAsync(() => answer.Sources = FormatSources(BuildCitations(context)));
        var request = new AgentRequest
        {
            Question = question,
            History = history,
            Mode = AgentMode.Direct,
            KnowledgeBaseId = SelectedKnowledgeBase?.Id,
            UseKnowledgeBase = UseKnowledgeBase,
            UseMemory = _config.MemoryEnabled,
            UseTime = _config.ToolTimeEnabled,
            UseWebSearch = _config.ToolWebSearchEnabled,
            UseIpLookup = _config.ToolIpLookupEnabled,
            UseWeather = _config.ToolWeatherEnabled,
            MemoryPrompt = memoryPrompt,
            PreloadedContext = context,
            EnableMqe = _config.RetrievalMqeEnabled,
            EnableHyde = _config.RetrievalHydeEnabled,
            TopK = 5
        };

        var text = new System.Text.StringBuilder();
        await foreach (var ev in _agent.RunAsync(request, engine, token).ConfigureAwait(true))
        {
            token.ThrowIfCancellationRequested();
            switch (ev)
            {
                case AgentStatus status:
                    if (status.Message.StartsWith(Texts.Get("chat.0038"), StringComparison.Ordinal))
                        await Dispatcher.UIThread.InvokeAsync(() => Hint = status.Message);
                    break;

                case AgentAnswerDelta delta:
                    text.Append(delta.Delta);
                    var snapshot = text.ToString();
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        answer.Content = snapshot;
                        answer.IsPending = false;
                    });
                    break;

                case AgentFinished finished:
                    // 编排器已把答案分片送出，这里以最终结果校正文本与来源
                    text.Clear();
                    text.Append(finished.Result.Answer);
                    context = finished.Result.Context;
                    break;
            }
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            answer.Content = text.Length > 0 ? text.ToString() : Texts.Get("chat.0039");
            answer.Sources = FormatSources(BuildCitations(context));
            answer.IsPending = false;
            UpdateRetrievalSummary(context);
            if (Hint.StartsWith(Texts.Get("chat.0040"), StringComparison.Ordinal)) Hint = "";
        });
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
            UseTime = _config.ToolTimeEnabled,
            UseWebSearch = _config.ToolWebSearchEnabled,
            UseIpLookup = _config.ToolIpLookupEnabled,
            UseWeather = _config.ToolWeatherEnabled,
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
                answer.Content = Texts.Get("chat.0041");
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
            return Texts.Format("chat.0042", r.Chunk.DocumentName ?? Texts.Get("common.defaultDocument"), loc);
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0043", ex.Message));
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
        if (!string.Equals(item.Title, Texts.Get("chat.0044"), StringComparison.Ordinal)) return;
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
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0045", ex.Message));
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
    public string EngineText => EngineKind == EngineKind.Local ? Texts.Get("chat.0046") : Texts.Get("chat.0047");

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
