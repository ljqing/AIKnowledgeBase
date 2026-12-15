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
using CommunityToolkit.Mvvm.Messaging;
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
    private readonly ISkillCatalog _skills;
    private readonly AppConfig _config;
    private readonly string _localModel;
    private readonly IAppLogger _log;
    private readonly IEngineHealthService _health;
    private CancellationTokenSource? _activeCts;
    private bool _suppressSelection;
    private bool _hasRetrieved;
    private EngineHealthReport? _healthReport;
    private bool _healthCheckInFlight;
    private bool _autoSwitching;
    private bool _autoFallbackNoted;
    private bool _runtimeFallback;
    private EngineKind? _runtimeFallbackKind;
    /// <summary>上次探测用的在线配置，语言切换时用它在内存里重放状态卡，不再联网。</summary>
    private ProviderConfig? _lastProviderConfig;
    /// <summary>上次检索的上下文，语言切换时据此重算检索摘要。</summary>
    private IReadOnlyList<SearchResult> _lastRetrievalContext = Array.Empty<SearchResult>();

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

    // ---- 引擎连通性三态：检测中 / 就绪 / 不可用 ----
    [ObservableProperty] private bool isEngineChecking = true;
    [ObservableProperty] private bool isEngineReady;
    [ObservableProperty] private bool isEngineFailed;
    [ObservableProperty] private string engineStatusText = Texts.Get("chat.engine.checking");
    [ObservableProperty] private string engineErrorText = "";

    /// <summary>本地 Ollama 单独不可用时，即使已自动切到在线也要用红色提示。</summary>
    [ObservableProperty] private bool isLocalUnavailable;
    [ObservableProperty] private string localIssueText = "";

    /// <summary>两侧引擎都连不上时禁用对话输入。</summary>
    public bool CanChat => !IsEngineFailed;

    /// <summary>不可用时输入框占位文案改为提示，避免用户以为能发消息。</summary>
    public string InputPlaceholder => IsEngineFailed
        ? Texts.Get("chat.input.disabled")
        : Texts.Get("xaml.0021");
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

    /// <summary>左侧会话列表是否折叠成窄条；折叠后对话主区自动占据释放出来的宽度。</summary>
    [ObservableProperty] private bool isConversationListCollapsed;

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

    /// <summary>范式选项（供 UI 下拉框展示）；语言切换后整体重建，标签才能跟着变。</summary>
    public IReadOnlyList<AgentModeChoice> AgentModes { get; private set; } = BuildAgentModes();

    private static IReadOnlyList<AgentModeChoice> BuildAgentModes() => new[]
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

    public bool CanSend => !IsBusy && CanChat &&
        !string.IsNullOrWhiteSpace(Input) && SelectedConversation is not null;

    public ChatViewModel(OllamaInferenceEngine localEngine, OnlineInferenceEngine onlineEngine,
        OnlineApiService onlineApi, IChatStore store, IRetrievalService retrieval,
        IDocumentStore documentStore, IAgentOrchestrator agent, IMemoryManager memory,
        MemoryTool memoryTool, ISkillCatalog skills, AppConfig config, IEngineHealthService health,
        IAppLogger? logger = null)
    {
        _log = logger ?? NullAppLogger.Instance;
        _health = health;
        _localEngine = localEngine;
        _onlineEngine = onlineEngine;
        _onlineApi = onlineApi;
        _store = store;
        _retrieval = retrieval;
        _documentStore = documentStore;
        _agent = agent;
        _memory = memory;
        _memoryTool = memoryTool;
        _skills = skills;
        _config = config;
        _localModel = config.LocalChatModel;
        IsLocal = !string.Equals(config.DefaultEngine, "Online", StringComparison.OrdinalIgnoreCase);
        // 知识库新建/删除后刷新范围下拉，避免列表停留在启动时的快照
        WeakReferenceMessenger.Default.Register<KnowledgeBaseCreatedMessage>(this, (_, _) =>
            _ = LoadKnowledgeBaseChoicesAsync());
        WeakReferenceMessenger.Default.Register<KnowledgeBaseDeletedMessage>(this, (_, m) =>
            _ = LoadKnowledgeBaseChoicesAsync(m.KnowledgeBaseId));
        _ = InitializeAsync();
        _ = RefreshEngineAsync();
        _ = LoadKnowledgeBaseChoicesAsync();
    }

    /// <summary>切回对话页时重新拉一次知识库列表（可能有别的入口改过库）。</summary>
    public Task RefreshKnowledgeBaseChoicesAsync() => LoadKnowledgeBaseChoicesAsync();

    /// <summary>重新加载知识库范围下拉。deletedId 为本次删除的库，若正被选中则回退到「全部知识库」。</summary>
    private async Task LoadKnowledgeBaseChoicesAsync(Guid? deletedId = null)
    {
        try
        {
            var kbs = await _documentStore.ListKnowledgeBasesAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var allLabel = Texts.Get("chat.0007");
                // 列表没变就不重建：重建会重设 SelectedKnowledgeBase，把「已检索到 N 段」的摘要重置成「待检索」
                if (deletedId is null && ChoicesMatch(kbs, allLabel))
                {
                    OnPropertyChanged(nameof(ConfigSummary));
                    return;
                }

                // 记住刷新前的选中项；删除的库已不在列表里时回退到「全部知识库」，
                // 其余情况保留用户当前选择，避免刷新时把用户选的范围重置掉。
                var previousId = SelectedKnowledgeBase?.Id;
                KnowledgeBaseChoices.Clear();
                KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(null, allLabel));
                foreach (var kb in kbs)
                    KnowledgeBaseChoices.Add(new KnowledgeBaseChoiceViewModel(kb.Id, kb.Name));
                SelectedKnowledgeBase =
                    KnowledgeBaseChoices.FirstOrDefault(c => c.Id == previousId && c.Id != deletedId)
                    ?? KnowledgeBaseChoices[0];
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                RetrievalSummary = Texts.Format("chat.0008", ex.Message));
        }
    }

    /// <summary>下拉项是否已与数据库中的知识库一致（首项是「全部知识库」文案）。</summary>
    private bool ChoicesMatch(IReadOnlyList<KnowledgeBase> kbs, string allLabel)
        => KnowledgeBaseChoices.Count == kbs.Count + 1
           && KnowledgeBaseChoices[0] is { Id: null } first && first.Name == allLabel
           && KnowledgeBaseChoices.Skip(1).Select(c => (c.Id, c.Name))
               .SequenceEqual(kbs.Select(k => ((Guid?)k.Id, k.Name)));

    partial void OnUseKnowledgeBaseChanged(bool value) => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    partial void OnSelectedKnowledgeBaseChanged(KnowledgeBaseChoiceViewModel? value)
        => UpdateRetrievalSummary(Array.Empty<SearchResult>());

    private void UpdateRetrievalSummary(IReadOnlyList<SearchResult> context)
    {
        _lastRetrievalContext = context;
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
            _log.Error("Chat", Texts.Get("log.chat.conversationFailed"), ex);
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
            _log.Error("Chat", Texts.Get("log.chat.messagesFailed"), ex);
            await Dispatcher.UIThread.InvokeAsync(() => Hint = Texts.Format("chat.0016", ex.Message));
        }
    }

    partial void OnIsLocalChanged(bool value)
    {
        _log.Info("Chat", Texts.Format("log.chat.engineSwitched",
            value ? Texts.Get("chat.0046") : Texts.Get("chat.0047")));
        _ = PersistCurrentEngineAsync();
        if (_autoSwitching)
        {
            // 自动切换由 RefreshEngineAsync 统一收尾渲染，避免递归探测
            _autoSwitching = false;
            return;
        }
        _autoFallbackNoted = false;
        _ = RefreshEngineAsync();
    }

    partial void OnIsEngineFailedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChat));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(InputPlaceholder));
        SendCommand.NotifyCanExecuteChanged();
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

    /// <summary>
    /// 加载在线配置 + 并行探测两个引擎，随后按故障转移策略自动切换并渲染三态 UI。
    /// </summary>
    private async Task RefreshEngineAsync()
    {
        ProviderConfig? config = null;
        try
        {
            (config, _) = await _onlineApi.LoadDefaultAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Error("Chat", Texts.Get("log.chat.engineFailed"), ex);
        }

        EngineHealthReport report;
        if (_healthCheckInFlight)
        {
            report = _healthReport ?? new EngineHealthReport(false, false, null, null);
        }
        else
        {
            _healthCheckInFlight = true;
            try
            {
                report = await _health.CheckAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("Chat", Texts.Get("log.chat.engineFailed"), ex);
                report = new EngineHealthReport(false, false,
                    new EngineFailure("engine.probeFailed"), new EngineFailure("engine.probeFailed"));
            }
            finally
            {
                _healthCheckInFlight = false;
            }
        }
        _healthReport = report;

        var current = IsLocal ? EngineKind.Local : EngineKind.Online;
        var target = _config.EngineAutoSwitch ? EngineFailoverPolicy.Decide(report, current) : null;
        if (target is not null)
        {
            _autoFallbackNoted = true;
            _autoSwitching = true;
            await Dispatcher.UIThread.InvokeAsync(() => IsLocal = target == EngineKind.Local);
        }

        await Dispatcher.UIThread.InvokeAsync(() => ApplyEngineState(config, report));
    }

    /// <summary>把探测结果映射到 UI 三态；必须在 UI 线程调用。</summary>
    private void ApplyEngineState(ProviderConfig? config, EngineHealthReport report)
    {
        _lastProviderConfig = config;
        RenderEngineTexts(config, report);

        var current = IsLocal ? EngineKind.Local : EngineKind.Online;
        var usable = EngineFailoverPolicy.IsUsable(report, current);
        IsEngineChecking = false;
        IsEngineReady = usable;
        IsEngineFailed = !usable;

        if (!usable)
        {
            // 双失败时整块已是红色，不再重复单侧告警
            IsLocalUnavailable = false;
            LocalIssueText = "";
        }

        RenderEngineHint(current, usable);

        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanChat));
        OnPropertyChanged(nameof(InputPlaceholder));
        OnPropertyChanged(nameof(ConfigSummary));
        SendCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 只渲染依赖文案的引擎信息（标签、状态标题、失败详情、在线配置摘要）。
    /// 抽出来是为了语言切换时用缓存的探测结果重放一遍，不必重新联网。
    /// </summary>
    private void RenderEngineTexts(ProviderConfig? config, EngineHealthReport report)
    {
        OnlineSummary = config is null || string.IsNullOrWhiteSpace(config.BaseUrl)
            ? Texts.Get("chat.0017")
            : Texts.Format("chat.0018", config.DisplayName,
                config.DefaultModel ?? Texts.Get("chat.unspecifiedModel"));

        var current = IsLocal ? EngineKind.Local : EngineKind.Online;
        var usable = EngineFailoverPolicy.IsUsable(report, current);
        if (!usable)
        {
            var detail = current == EngineKind.Local ? report.LocalError : report.OnlineError;
            EngineLabel = Texts.Get("chat.engine.unavailable");
            EngineStatusText = Texts.Get("chat.engine.unavailableTitle");
            EngineErrorText = Texts.Format("chat.engine.unavailableDetail", detail?.Text ?? "");
            return;
        }

        EngineLabel = current == EngineKind.Local
            ? Texts.Format("chat.0019", _localModel)
            : Texts.Format("chat.0023", OnlineSummary);
        EngineStatusText = "";
        EngineErrorText = "";
        IsLocalUnavailable = !report.LocalAvailable;
        LocalIssueText = report.LocalAvailable
            ? ""
            : Texts.Format("chat.engine.localIssue", Truncate(
                report.LocalError?.Text ?? Texts.Get("chat.engine.unknownReason"), 100));
    }

    /// <summary>引擎提示语：不可用时不叠加提示（整块已是红色告警），可用时给出使用建议。</summary>
    private void RenderEngineHint(EngineKind current, bool usable)
        => Hint = !usable
            ? ""
            : _autoFallbackNoted
                ? Texts.Get("chat.engine.autoFallback")
                : current == EngineKind.Local ? Texts.Get("chat.0020") : "";

    /// <summary>
    /// 语言切换后统一重放本页所有缓存了文案的内容：范式下拉、知识库范围、引擎状态卡、
    /// 检索摘要。全部基于内存里的现有状态，不重新查库、不重新探测。
    /// </summary>
    protected override void OnLanguageChanged()
    {
        AgentModes = BuildAgentModes();
        OnPropertyChanged(nameof(AgentModes));
        OnPropertyChanged(nameof(SelectedAgentModeChoice));

        if (KnowledgeBaseChoices.Count > 0)
        {
            // 只有第 0 项「全部知识库」是界面文案，其余是用户起的库名（不参与翻译）。
            // 就地改标题：保持顺序与选中项，已检索过的摘要也不会被重置。
            KnowledgeBaseChoices[0].Name = Texts.Get("chat.0007");
            OnPropertyChanged(nameof(ConfigSummary));
        }

        if (_healthReport is not null && !IsEngineChecking)
        {
            RenderEngineTexts(_lastProviderConfig, _healthReport);
            var current = IsLocal ? EngineKind.Local : EngineKind.Online;
            // 只在提示语仍是系统默认语时重放，避免覆盖上一次操作的错误提示
            if (IsSystemHint(Hint))
                RenderEngineHint(current, EngineFailoverPolicy.IsUsable(_healthReport, current));
        }

        UpdateRetrievalSummary(_lastRetrievalContext);
        OnPropertyChanged(nameof(ConfigSummary));
        OnPropertyChanged(nameof(InputPlaceholder));
    }

    /// <summary>提示语是否仍是自动生成的默认语（空 / 就绪 / 已自动切换）。</summary>
    private static bool IsSystemHint(string hint)
        => string.IsNullOrWhiteSpace(hint)
           || MatchesAnyCulture(hint, "chat.0020")
           || MatchesAnyCulture(hint, "chat.engine.autoFallback");

    private static bool MatchesAnyCulture(string text, string key)
        => Texts.SupportedCultures.Any(culture =>
            string.Equals(text, Texts.GetIn(culture, key), StringComparison.Ordinal));

    /// <summary>用户手动重新探测（例如刚启动 Ollama 或刚改完在线配置）。</summary>
    [RelayCommand]
    private async Task RetryEngineCheck()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsEngineChecking = true;
            IsEngineReady = false;
            IsEngineFailed = false;
            EngineStatusText = Texts.Get("chat.engine.checking");
            EngineErrorText = "";
            SendCommand.NotifyCanExecuteChanged();
        });
        await RefreshEngineAsync();
    }

    /// <summary>生成过程中主引擎失败、包装器已切到备用引擎时的提示与状态同步。</summary>
    private void OnRuntimeFallback(EngineKind kind, string reason)
    {
        _runtimeFallback = true;
        _runtimeFallbackKind = kind;
        _log.Warn("Chat", Texts.Format("log.chat.runtimeFallback",
            kind == EngineKind.Online ? Texts.Get("chat.0047") : Texts.Get("chat.0046"), reason));
        Dispatcher.UIThread.Post(() =>
            Hint = Texts.Format("chat.engine.runtimeFallback",
                kind == EngineKind.Online ? Texts.Get("chat.0047") : Texts.Get("chat.0046")));
    }

    [RelayCommand]
    private void UseLocal() => IsLocal = true;

    [RelayCommand]
    private void UseOnline() => IsLocal = false;

    /// <summary>收起/展开顶部配置卡片，扩大或还原对话显示区域。</summary>
    [RelayCommand]
    private void ToggleConfig() => IsConfigCollapsed = !IsConfigCollapsed;

    /// <summary>收起/展开左侧会话列表，扩大或还原对话显示区域。</summary>
    [RelayCommand]
    private void ToggleConversationList() => IsConversationListCollapsed = !IsConversationListCollapsed;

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
            // 新会话不写占位标题：空标题由界面按当前语言显示「新对话 / New chat」，
            // 避免把某一种语言的文案固化进数据库。
            Title = "",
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

        // 主引擎失败时自动降级到另一侧可用引擎；已流式输出的中途失败不重发，避免答案重复
        var primary = IsLocal ? (IInferenceEngine)_localEngine : _onlineEngine;
        var fallback = IsLocal ? (IInferenceEngine)_onlineEngine : _localEngine;
        var canFallback = _healthReport is null || EngineFailoverPolicy.IsUsable(_healthReport, fallback.Kind);
        _runtimeFallback = false;
        _runtimeFallbackKind = null;
        var engine = new ResilientInferenceEngine(
            primary, canFallback ? fallback : null, OnRuntimeFallback, _log);
        var text = new System.Text.StringBuilder();
        IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();
        IReadOnlyList<AgentStepDto> stepDtos = Array.Empty<AgentStepDto>();

        // 记忆检索：把相关的长期记忆作为 system prompt 片段注入本轮问答
        var memoryPrompt = await BuildMemoryPromptAsync(question, conversationId, token);
        // 技能：启用中的技能会作为 system prompt 前置说明，改变回答结构
        var skillPrompt = await BuildSkillPromptAsync(token);

        try
        {
            if (mode == AgentMode.Direct)
                (text, context) = await RunDirectAsync(question, history, engine, token, answer, memoryPrompt, conversationId, skillPrompt);
            else
                (text, context, stepDtos) = await RunAgentAsync(
                    question, history, engine, mode, token, answer, memoryPrompt, conversationId, skillPrompt);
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
            _log.Error("Chat", Texts.Get("log.chat.sendFailed"), ex);
            var message = ex is System.Net.Http.HttpRequestException or TimeoutException
                ? Texts.Format("chat.error.connection", ex.Message)
                : Texts.Format("chat.0033", ex.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                answer.Content = message;
                answer.IsError = true;
                answer.IsPending = false;
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsBusy = false);
            _activeCts.Dispose();
            _activeCts = null;

            // 生成过程中发生了引擎降级：把选择同步到备用引擎，并重新探测状态
            if (_runtimeFallback && _runtimeFallbackKind is { } target)
            {
                var wantLocal = target == EngineKind.Local;
                if (IsLocal != wantLocal)
                    await Dispatcher.UIThread.InvokeAsync(() => IsLocal = wantLocal);
                else
                    _ = RefreshEngineAsync();
            }
            _runtimeFallback = false;
            _runtimeFallbackKind = null;
        }

        if (text.Length > 0)
        {
            await PersistMessageAsync(conversationId, MessageRole.Assistant, answer.Content,
                BuildCitations(context, answer.Content), mode, stepDtos);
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
                Limit = 4,
                // 工作记忆不注入：同一会话的历史消息已经在对话上下文里，重复注入只会挤占 token
                Kinds = new[] { MemoryKind.Semantic, MemoryKind.Episodic },
                MinImportance = 0.3,
                // 相关性门槛：宁可少注入，也不要用无关记忆把回答带偏
                MinScore = 0.2,
                SessionId = sessionId
            }, ct);
            if (hits.Count == 0) return "";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Texts.Get("chat.0034"));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in hits)
            {
                if (!seen.Add(h.Item.Content)) continue;
                sb.AppendLine($"- [{MemoryTool.KindLabel(h.Item.Kind)}] {Truncate(h.Item.Content, 160)}");
            }
            return sb.ToString().TrimEnd();
        }
        catch
        {
            return ""; // 记忆不可用不应阻断问答
        }
    }

    /// <summary>读取启用技能拼成的 system prompt 片段；读取失败不阻断问答。</summary>
    private async Task<string> BuildSkillPromptAsync(CancellationToken ct)
    {
        try
        {
            return await _skills.BuildPromptAsync(ct);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 回答后沉淀记忆：每轮写入工作 + 情景记忆，并从用户表述中抽取事实/偏好写入语义记忆。
    /// 旧实现只把"命中知识库"的问答写入长期记忆，纯对话类信息（自我介绍、偏好）永远存不下来。
    /// </summary>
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

            await _memory.AddAsync(new MemoryItem
            {
                Kind = MemoryKind.Episodic,
                Content = content,
                Importance = importance,
                SessionId = sessionId
            });

            // 语义记忆：规则抽取，宁可少记也不误记（抽取器内部已做疑问句/临时态度过滤）
            foreach (var candidate in MemoryExtractor.Extract(question))
            {
                await _memory.AddAsync(new MemoryItem
                {
                    Kind = MemoryKind.Semantic,
                    Content = candidate.Content,
                    Importance = candidate.Importance,
                    KnowledgeType = candidate.KnowledgeType,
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
        CancellationToken token, ChatBubbleViewModel answer, string memoryPrompt = "",
        Guid? sessionId = null, string skillPrompt = "")
    {
        IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();
        // 闲聊/身份询问/时间日期这类问题不查知识库：它们的向量分数并不比真问题低，
        // 检索出来的教材片段只会变成答案下方一串误导性来源。
        var shouldSearch = UseKnowledgeBase && QueryIntent.ShouldSearchKnowledge(question);
        if (shouldSearch)
        {
            var scope = new RetrievalScope
            {
                KnowledgeBaseIds = SelectedKnowledgeBase?.Id is { } kbId
                    ? new[] { kbId } : Array.Empty<Guid>(),
                TopK = 5,
                EnableMqe = _config.RetrievalMqeEnabled,
                EnableHyde = _config.RetrievalHydeEnabled
            };
            try
            {
                context = await _retrieval.RetrieveAsync(question, scope, token);
            }
            catch (Exception ex)
            {
                _log.Warn("Chat", Texts.Get("log.chat.retrievalFailed"), ex);
                // 对话异常处理：检索整体失败时再走一次更宽松的纯本地重试，
                // 仍失败才退回"无来源按通用知识回答"，不让问答中断。
                try
                {
                    context = await _retrieval.RetrieveAsync(question, scope with
                    {
                        MinScore = 0.05,
                        EnableMqe = false,
                        EnableHyde = false,
                        AllowAutoExpansion = false
                    }, token);
                    if (context.Count > 0)
                        _log.Info("Chat", Texts.Format("log.chat.retrievalRetryRecovered", context.Count));
                }
                catch (Exception retryEx)
                {
                    _log.Warn("Chat", Texts.Get("log.chat.retrievalRetryFailed"), retryEx);
                }
                if (context.Count == 0)
                    await Dispatcher.UIThread.InvokeAsync(() =>
                        RetrievalSummary = Texts.Format("chat.0037", ex.Message));
            }
            _hasRetrieved = true;
            await Dispatcher.UIThread.InvokeAsync(() => UpdateRetrievalSummary(context));
        }
        else if (UseKnowledgeBase)
        {
            // UseKnowledgeBase 为真但 shouldSearch 为假：本轮是闲聊或时间类问题
            _hasRetrieved = true;
            _log.Info("Chat", Texts.Get("log.chat.searchSkipped"));
            await Dispatcher.UIThread.InvokeAsync(() => RetrievalSummary = Texts.Get("chat.0044"));
        }

        // 来源在 AgentFinished 后按"答案实际使用的资料"统一设置；此处不提前展示预加载命中，
        // 否则 time/weather 等工具作答时会先闪出一段弱相关的知识库引用。
        var request = new AgentRequest
        {
            Question = question,
            History = history,
            Mode = AgentMode.Direct,
            SessionId = sessionId,
            KnowledgeBaseId = SelectedKnowledgeBase?.Id,
            UseKnowledgeBase = UseKnowledgeBase,
            UseMemory = _config.MemoryEnabled,
            UseTime = _config.ToolTimeEnabled,
            UseWebSearch = _config.ToolWebSearchEnabled,
            UseIpLookup = _config.ToolIpLookupEnabled,
            UseWeather = _config.ToolWeatherEnabled,
            UsePpt = _config.ToolPptEnabled,
            MemoryPrompt = memoryPrompt,
            SkillPrompt = skillPrompt,
            PreloadedContext = context,
            EnableMqe = _config.RetrievalMqeEnabled,
            EnableHyde = _config.RetrievalHydeEnabled,
            EnableFunctionCalling = _config.ToolFunctionCallingEnabled,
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
            answer.Sources = FormatSources(BuildCitations(context, answer.Content));
            answer.IsPending = false;
            // 出答案后思考过程自动收起，答案占据视线
            if (answer.Steps.Count > 0) answer.IsTraceExpanded = false;
            // 闲聊/时间类问题本轮未检索，保留"未检索知识库"的提示，不被空上下文覆盖成"未命中"
            if (!UseKnowledgeBase || shouldSearch) UpdateRetrievalSummary(context);
            if (Hint.StartsWith(Texts.Get("chat.0040"), StringComparison.Ordinal)) Hint = "";
        });
        return (text, context);
    }

    /// <summary>Agent 多轮路径：消费编排器事件流，实时构建轨迹步骤。</summary>
    private async Task<(System.Text.StringBuilder Text, IReadOnlyList<SearchResult> Context,
        IReadOnlyList<AgentStepDto> Steps)> RunAgentAsync(
        string question, IReadOnlyList<ChatMessage> history, Core.Abstractions.IInferenceEngine engine,
        AgentMode mode, CancellationToken token, ChatBubbleViewModel answer, string memoryPrompt = "",
        Guid? sessionId = null, string skillPrompt = "")
    {
        var request = new AgentRequest
        {
            Question = question,
            History = history,
            Mode = mode,
            SessionId = sessionId,
            KnowledgeBaseId = SelectedKnowledgeBase?.Id,
            UseKnowledgeBase = UseKnowledgeBase,
            UseMemory = _config.MemoryEnabled,
            UseTime = _config.ToolTimeEnabled,
            UseWebSearch = _config.ToolWebSearchEnabled,
            UseIpLookup = _config.ToolIpLookupEnabled,
            UseWeather = _config.ToolWeatherEnabled,
            UsePpt = _config.ToolPptEnabled,
            MemoryPrompt = memoryPrompt,
            SkillPrompt = skillPrompt,
            EnableMqe = _config.RetrievalMqeEnabled,
            EnableHyde = _config.RetrievalHydeEnabled,
            EnableFunctionCalling = _config.ToolFunctionCallingEnabled,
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
            answer.Sources = FormatSources(BuildCitations(context, answer.Content));
            // 出答案后思考过程自动收起，答案占据视线
            if (answer.Steps.Count > 0) answer.IsTraceExpanded = false;
            if (text.Length == 0)
                answer.Content = Texts.Get("chat.0041");
        });
        return (text, context, steps);
    }

    /// <summary>把检索片段的文档名/位置序列化到消息记录。</summary>
    private static string? BuildCitations(IReadOnlyList<SearchResult> context, string answer)
    {
        // 只有达到常规相关性门槛的命中才配称作"来源"；降级召回的弱命中
        // 仅供模型参考，不展示为引用（否则无关问题下方会冒出误导性来源）。
        var citable = RetrievalService.Citable(context);
        if (citable.Count == 0) return null;

        // 分数过线不等于用上了：答案里没有任何资料原文片段时，说明这轮是模型自己的话，
        // 不把检索片段挂成引用；逐片段判定，只保留真正被答案引用的资料。
        var grounded = citable
            .Where(r => CitationGrounding.IsGrounded(answer, new[] { r }))
            .ToList();
        if (grounded.Count == 0) return null;
        var sources = grounded.Select(r =>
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
        // 历史消息已完成，思考过程默认收起，先看到答案
        if (bubble.Steps.Count > 0) bubble.IsTraceExpanded = false;
        return bubble;
    }

    private async Task AutoTitleAsync(ConversationItemViewModel item, string question)
    {
        if (!IsUntitledTitle(item.Title)) return;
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

    /// <summary>
    /// 标题是否仍是占位状态：空，或历史数据里按任一支持语言写入的「新对话」。
    /// 兼容切换语言前创建的会话，不需要改库。
    /// </summary>
    public static bool IsUntitledTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        return Texts.SupportedCultures.Any(culture =>
            string.Equals(title, Texts.GetIn(culture, "chat.0025"), StringComparison.Ordinal));
    }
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

    /// <summary>列表显示用的标题：会话还没命名时显示当前语言的「新对话」，不改动库里存的标题。</summary>
    public string DisplayTitle => ChatViewModel.IsUntitledTitle(Title) ? Texts.Get("chat.0025") : Title;

    [RelayCommand]
    private void Select() => Owner?.SelectConversation(this);

    partial void OnUpdatedAtChanged(DateTimeOffset value)
    {
        OnPropertyChanged(nameof(UpdatedText));
    }

    partial void OnTitleChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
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
    /// <summary>思考过程（轨迹卡片）是否展开：运行中保持展开，出答案后自动收起。</summary>
    [ObservableProperty] private bool isTraceExpanded = true;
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

/// <summary>
/// 对话页知识库范围选项；Id 为空表示检索全部知识库。
/// 「全部知识库」这一条的标题是界面文案、随语言变化，所以在原对象上改标题，
/// 不重建集合——重建会让下拉项顺序跳动、把已选范围重置掉。
/// </summary>
public sealed partial class KnowledgeBaseChoiceViewModel : ObservableObject
{
    public Guid? Id { get; }

    [ObservableProperty] private string name;

    public KnowledgeBaseChoiceViewModel(Guid? id, string name)
    {
        Id = id;
        this.name = name;
    }

    public override string ToString() => Name;
}
