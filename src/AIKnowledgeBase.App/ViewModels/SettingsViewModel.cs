namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Infrastructure.AI;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AIKnowledgeBase.Core;

/// <summary>
/// 设置页：调节在线 API 地址、密钥、默认模型，并提供连通性测试；
/// 另可切换记忆/检索开关、查看与调整运行日志。
/// </summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly OnlineApiService _onlineApi;
    private readonly IMemoryManager _memory;
    private readonly AppConfig _config;
    private readonly IAppLogger _log;
    private readonly IEmbeddingProvider _embedding;

    [ObservableProperty] private string providerType = "OpenAI";
    [ObservableProperty] private string displayName = "DeepSeek";
    [ObservableProperty] private string baseUrl = "";
    [ObservableProperty] private string apiKey = "";
    [ObservableProperty] private string defaultModel = "";
    [ObservableProperty] private bool isDefault = true;
    [ObservableProperty] private bool hasApiKey;
    [ObservableProperty] private string testResult = "";
    /// <summary>配置加载状态（已保存 / 未配置），与操作结果分开显示，切语言时随之刷新。</summary>
    [ObservableProperty] private string providerStatusText = "";
    [ObservableProperty] private bool testing;
    [ObservableProperty] private bool isBusy;

    // ---- 记忆系统 ----
    [ObservableProperty] private string memoryStats = Texts.Get("settings.0117");
    [ObservableProperty] private bool memoryEnabled = true;
    [ObservableProperty] private bool autoRecord = true;
    [ObservableProperty] private bool mqeEnabled;
    [ObservableProperty] private bool hydeEnabled;

    /// <summary>记忆条目列表：内容 + 类型 + 时间，逐条可删。</summary>
    public ObservableCollection<MemoryItemRowViewModel> MemoryItems { get; } = new();
    [ObservableProperty] private string newMemoryText = "";
    [ObservableProperty] private string memoryListSummary = "";
    [ObservableProperty] private bool memoryListEmpty;

    // ---- 嵌入与向量 ----
    [ObservableProperty] private string embeddingStatus = "";
    [ObservableProperty] private string embeddingChain = "";
    [ObservableProperty] private bool embeddingProbing;

    // ---- 运行日志 ----
    [ObservableProperty] private string logDirectory = "";
    [ObservableProperty] private string recentLogs = "";
    [ObservableProperty] private string languageStatus = "";
    private LogLevelChoice? _selectedLogLevel;
    private LanguageChoice? _selectedLanguage;

    /// <summary>当前编辑的 Provider Id；新建为 Guid.Empty。</summary>
    private Guid _providerId = Guid.Empty;

    public string[] ProviderTypes { get; private set; } = { "OpenAI", "DeepSeek", "Moonshot", Texts.Get("settings.0118"), Texts.Get("settings.0119") };

    /// <summary>日志级别下拉项：用桥接对象而非直接绑枚举，保持 XAML 编译绑定可用。</summary>
    public IReadOnlyList<LogLevelChoice> LogLevels { get; private set; } = new[]
    {
        new LogLevelChoice(AppLogLevel.Trace, Texts.Get("settings.0138")),
        new LogLevelChoice(AppLogLevel.Debug, Texts.Get("settings.0139")),
        new LogLevelChoice(AppLogLevel.Info, Texts.Get("settings.0140")),
        new LogLevelChoice(AppLogLevel.Warn, Texts.Get("settings.0141")),
        new LogLevelChoice(AppLogLevel.Error, Texts.Get("settings.0142")),
        new LogLevelChoice(AppLogLevel.Fatal, Texts.Get("settings.0143"))
    };

    /// <summary>切换后立即生效，并把结果反馈到页面状态行。</summary>
    public LogLevelChoice SelectedLogLevel
    {
        get => _selectedLogLevel ?? LogLevels[2];
        set
        {
            if (value is null || !SetProperty(ref _selectedLogLevel, value)) return;
            _log.MinimumLevel = value.Level;
            TestResult = Texts.Format("settings.0144", value.Label);
            _log.Info("Settings", TestResult);
            RefreshLogs();
        }
    }

    /// <summary>
    /// 界面语言下拉项；语言名称用各自语言表示，不随界面语言翻译。
    /// 与顶栏的语言按钮共享同一份状态，实际切换由 <see cref="OnCultureChanged"/> 收尾。
    /// </summary>
    public IReadOnlyList<LanguageChoice> Languages => LocalizationService.Instance.Languages;

    /// <summary>选择即切换；切换成功后由语言变更事件统一刷新本页依赖文案的内容。</summary>
    public LanguageChoice SelectedLanguage
    {
        get => _selectedLanguage ?? Languages.First(l => l.Culture == Texts.Culture);
        set
        {
            if (value is null || !SetProperty(ref _selectedLanguage, value)) return;
            LocalizationService.Instance.ChangeCulture(value.Culture);
        }
    }

    /// <summary>
    /// 语言变更后重建本页所有缓存了文案的内容。走基类的语言变更钩子而不是写在 setter 里，
    /// 是为了让顶栏的语言按钮与这里的选择保持一致。
    /// </summary>
    protected override void OnLanguageChanged()
    {
        _selectedLanguage = Languages.FirstOrDefault(
            l => string.Equals(l.Culture, Texts.Culture, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedLanguage));
        RebuildLocalizedCollections();

        LanguageStatus = _selectedLanguage is null
            ? string.Empty
            : Texts.Format("settings.0148", _selectedLanguage.DisplayName);
        if (!string.IsNullOrEmpty(LanguageStatus)) _log.Info("Settings", LanguageStatus);

        RefreshLogs();
        if (!string.IsNullOrEmpty(ProviderStatusText))
            ProviderStatusText = Texts.Get(HasApiKey ? "settings.0130" : "settings.0131");
        _ = LoadMemoryStatsAsync();
        _ = LoadMemoryListAsync();
        RefreshEmbeddingInfo();
    }

    private void RebuildLocalizedCollections()
    {
        ProviderTypes = new[] { "OpenAI", "DeepSeek", "Moonshot", Texts.Get("settings.0118"), Texts.Get("settings.0119") };
        OnPropertyChanged(nameof(ProviderTypes));

        var level = _selectedLogLevel?.Level ?? AppLogLevel.Info;
        LogLevels = new[]
        {
            new LogLevelChoice(AppLogLevel.Trace, Texts.Get("settings.0138")),
            new LogLevelChoice(AppLogLevel.Debug, Texts.Get("settings.0139")),
            new LogLevelChoice(AppLogLevel.Info, Texts.Get("settings.0140")),
            new LogLevelChoice(AppLogLevel.Warn, Texts.Get("settings.0141")),
            new LogLevelChoice(AppLogLevel.Error, Texts.Get("settings.0142")),
            new LogLevelChoice(AppLogLevel.Fatal, Texts.Get("settings.0143"))
        };
        OnPropertyChanged(nameof(LogLevels));
        _selectedLogLevel = LogLevels.FirstOrDefault(l => l.Level == level) ?? LogLevels[2];
        OnPropertyChanged(nameof(SelectedLogLevel));
    }

    public SettingsViewModel(OnlineApiService onlineApi, IMemoryManager memory, AppConfig config,
        IEmbeddingProvider embedding, IAppLogger? logger = null)
    {
        _onlineApi = onlineApi;
        _memory = memory;
        _config = config;
        _embedding = embedding;
        _log = logger ?? NullAppLogger.Instance;
        LogDirectory = _log.LogDirectory;
        _selectedLogLevel = LogLevels.FirstOrDefault(l => l.Level == _log.MinimumLevel) ?? LogLevels[2];
        MemoryEnabled = config.MemoryEnabled;
        AutoRecord = config.MemoryAutoRecord;
        MqeEnabled = config.RetrievalMqeEnabled;
        HydeEnabled = config.RetrievalHydeEnabled;
        RefreshLogs();
        _ = LoadAsync();
        _ = LoadMemoryStatsAsync();
        _ = LoadMemoryListAsync();
        RefreshEmbeddingInfo();
        // 启动时探一次：链里哪一级真正可用只有跑过才知道，顺带把状态显示出来
        _ = ProbeEmbeddingAsync();
    }

    partial void OnMemoryEnabledChanged(bool value) => _config.MemoryEnabled = value;
    partial void OnAutoRecordChanged(bool value) => _config.MemoryAutoRecord = value;
    partial void OnMqeEnabledChanged(bool value) => _config.RetrievalMqeEnabled = value;
    partial void OnHydeEnabledChanged(bool value) => _config.RetrievalHydeEnabled = value;

    private async Task LoadMemoryStatsAsync()
    {
        try
        {
            var counts = await _memory.GetCountsAsync(CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() => MemoryStats =
                Texts.Format("settings.0120", counts.GetValueOrDefault(MemoryKind.Working)) +
                Texts.Format("settings.0121", counts.GetValueOrDefault(MemoryKind.Episodic)) +
                Texts.Format("settings.0122", counts.GetValueOrDefault(MemoryKind.Semantic)) +
                Texts.Format("settings.0123", counts.GetValueOrDefault(MemoryKind.Perceptual)));
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => MemoryStats = Texts.Format("settings.0124", ex.Message));
        }
    }

    [RelayCommand]
    private async Task RefreshMemoryStats() => await LoadMemoryStatsAsync();

    /// <summary>刷新按钮：真跑一次向量化，确认当前来源确实可用，再回填状态行。</summary>
    [RelayCommand]
    private async Task RefreshEmbeddingAsync() => await ProbeEmbeddingAsync(announce: true);

    /// <summary>
    /// 探测一次嵌入。降级链未激活时，这一步会完成"哪一级可用"的选择；
    /// 已激活则只是验证当前来源还活着（顺便让设置页显示真实维度）。
    /// </summary>
    private async Task ProbeEmbeddingAsync(bool announce = false)
    {
        if (EmbeddingProbing) return;
        EmbeddingProbing = true;
        if (announce) EmbeddingStatus = Texts.Get("settings.embedding.probing");

        try
        {
            await _embedding.EmbedAsync(new[] { Texts.Get("settings.embedding.probeText") }, CancellationToken.None);
            RefreshEmbeddingInfo();
        }
        catch (Exception ex)
        {
            // 全部来源都不可用：如实显示，检索此时会退化为关键词
            await Dispatcher.UIThread.InvokeAsync(() =>
                EmbeddingStatus = Texts.Format("settings.embedding.failed", ex.Message));
            _log.Warn("Settings", Texts.Format("settings.embedding.failed", ex.Message), ex);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => EmbeddingProbing = false);
        }
    }

    /// <summary>
    /// 状态行与降级链都按当前语言重新拼，不用 provider 里启动时定下的名字，
    /// 否则切到英文后这一块会留着中文。
    /// </summary>
    private void RefreshEmbeddingInfo()
    {
        EmbeddingKind? active = _embedding switch
        {
            FallbackEmbeddingProvider fallback when string.IsNullOrEmpty(fallback.ActiveName) => null,
            _ => _embedding.Kind
        };

        var dims = _embedding.Dimensions;
        var dimText = dims > 0
            ? Texts.Format("settings.embedding.dimensions", dims)
            : Texts.Get("settings.embedding.dimensionUnknown");

        EmbeddingStatus = active is null
            ? Texts.Get("settings.embedding.pending")
            : Texts.Format("settings.embedding.active", LabelOf(active.Value), dimText);

        EmbeddingChain = Texts.Format("settings.embedding.chain",
            string.Join(" → ", ChainKeys().Select(LabelOf)));
    }

    /// <summary>按配置推导降级链的显示顺序，和装配层的规则保持一致。</summary>
    private IEnumerable<string> ChainKeys()
    {
        var source = (_config.EmbeddingSource ?? "").Trim().ToLowerInvariant();
        return source is "" or "auto" or "fallback"
            ? _config.EmbeddingFallbackOrder
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => k.ToLowerInvariant())
                .Distinct()
            : new[] { source };
    }

    /// <summary>来源类型 / 配置键 → 本地化名称。</summary>
    private string LabelOf(EmbeddingKind kind) => kind switch
    {
        EmbeddingKind.Local => Texts.Format("embedding.label.local", _config.LocalEmbeddingModel),
        EmbeddingKind.Online => Texts.Get("embedding.label.online"),
        _ => Texts.Get("embedding.label.onnx")
    };

    private string LabelOf(string key) => key switch
    {
        "local" => Texts.Format("embedding.label.local", _config.LocalEmbeddingModel),
        "online" => Texts.Get("embedding.label.online"),
        "onnx" => Texts.Get("embedding.label.onnx"),
        _ => key
    };

    /// <summary>读取最近日志行供页面预览；日志本身异常时给出提示而不是崩溃。</summary>
    [RelayCommand]
    private void RefreshLogs()
    {
        try
        {
            var lines = _log.GetRecent(200);
            RecentLogs = lines.Count == 0
                ? Texts.Get("settings.0147")
                : string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            _log.Error("Settings", Texts.Get("log.settings.refreshFailed"), ex);
            RecentLogs = Texts.Format("settings.0146", ex.Message);
        }
    }

    /// <summary>在系统文件管理器中打开日志目录（跨平台走 shell）。</summary>
    [RelayCommand]
    private void OpenLogDirectory()
    {
        try
        {
            var dir = _log.LogDirectory;
            if (string.IsNullOrWhiteSpace(dir)) return;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Settings", Texts.Get("log.settings.openDirFailed"), ex);
            TestResult = Texts.Format("settings.0145", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ConsolidateMemory()
    {
        try
        {
            var a = await _memory.ConsolidateAsync(MemoryKind.Working, MemoryKind.Episodic, 0.7);
            var b = await _memory.ConsolidateAsync(MemoryKind.Episodic, MemoryKind.Semantic, 0.8);
            await LoadMemoryStatsAsync();
            TestResult = Texts.Format("settings.0125", a, b);
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0126", ex.Message); }
    }

    [RelayCommand]
    private async Task ForgetMemory()
    {
        try
        {
            var n = await _memory.ForgetAsync(ForgetStrategy.ImportanceBased, threshold: 0.1);
            await LoadMemoryStatsAsync();
            TestResult = Texts.Format("settings.0127", n);
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0128", ex.Message); }
    }

    /// <summary>读取记忆条目，按时间倒序填充列表；类型标签随语言变化。</summary>
    private async Task LoadMemoryListAsync()
    {
        try
        {
            var items = await _memory.ListAsync(null, 200, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                MemoryItems.Clear();
                foreach (var item in items)
                {
                    MemoryItems.Add(new MemoryItemRowViewModel(
                        item.Id,
                        KindLabel(item.Kind),
                        item.Content,
                        Texts.Format("settings.0161", item.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm"))));
                }
                MemoryListEmpty = MemoryItems.Count == 0;
                MemoryListSummary = MemoryListEmpty
                    ? Texts.Get("settings.0155")
                    : Texts.Format("settings.0156", MemoryItems.Count);
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => MemoryListSummary = Texts.Format("settings.0124", ex.Message));
            _log.Error("Settings", Texts.Get("log.settings.memoryListFailed"), ex);
        }
    }

    private static string KindLabel(MemoryKind kind) => kind switch
    {
        MemoryKind.Working => Texts.Get("settings.0157"),
        MemoryKind.Semantic => Texts.Get("settings.0158"),
        MemoryKind.Perceptual => Texts.Get("settings.0159"),
        _ => Texts.Get("settings.0160")
    };

    [RelayCommand]
    private async Task RefreshMemoryList()
    {
        await LoadMemoryStatsAsync();
        await LoadMemoryListAsync();
    }

    /// <summary>删除单条记忆：删完立刻刷新列表与计数，避免"删了但数字没变"。</summary>
    [RelayCommand]
    private async Task DeleteMemory(MemoryItemRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _memory.DeleteAsync(row.Id, CancellationToken.None);
            await LoadMemoryStatsAsync();
            await LoadMemoryListAsync();
            TestResult = Texts.Get("settings.0151");
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0152", ex.Message); }
    }

    /// <summary>手动添加一条事实（语义记忆）：抽取器认不出的信息靠这里补。</summary>
    [RelayCommand]
    private async Task AddMemory()
    {
        var text = (NewMemoryText ?? "").Trim();
        if (text.Length == 0) return;
        try
        {
            await _memory.AddAsync(new MemoryItem
            {
                Kind = MemoryKind.Semantic,
                Content = text.Length > 200 ? text[..200] : text,
                Importance = 0.9,
                KnowledgeType = "factual",
                Metadata = new Dictionary<string, string> { ["source"] = "manual" }
            }, CancellationToken.None);
            NewMemoryText = "";
            await LoadMemoryStatsAsync();
            await LoadMemoryListAsync();
            TestResult = Texts.Get("settings.0153");
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0154", ex.Message); }
    }

    /// <summary>从历史情景记忆回填语义事实。</summary>
    [RelayCommand]
    private async Task ExtractFacts()
    {
        try
        {
            var n = await _memory.ExtractSemanticFromEpisodicAsync(CancellationToken.None);
            await LoadMemoryStatsAsync();
            await LoadMemoryListAsync();
            TestResult = Texts.Format("settings.0149", n);
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0150", ex.Message); }
    }

    /// <summary>清空全部长期记忆（含手工添加的事实），不可撤回。</summary>
    [RelayCommand]
    private async Task ClearMemories()
    {
        try
        {
            var n = await _memory.ClearAllAsync(CancellationToken.None);
            await LoadMemoryStatsAsync();
            await LoadMemoryListAsync();
            TestResult = Texts.Format("settings.0162", n);
        }
        catch (Exception ex) { TestResult = Texts.Format("settings.0163", ex.Message); }
    }

    private async Task LoadAsync()
    {
        try
        {
            var (config, key) = await _onlineApi.LoadDefaultAsync(CancellationToken.None);
            if (config is null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    HasApiKey = false;
                    TestResult = Texts.Get("settings.0129");
                });
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _providerId = config.Id;
                ProviderType = config.ProviderType;
                DisplayName = config.DisplayName;
                BaseUrl = config.BaseUrl ?? "";
                DefaultModel = config.DefaultModel ?? "";
                ApiKey = ""; // 不回填明文：留空表示不修改，填入新值才覆盖
                HasApiKey = !string.IsNullOrEmpty(key);
                IsDefault = config.IsDefault;
                // 单独一栏显示配置加载状态：操作结果会被后续动作覆盖，这句话不该被覆盖
                ProviderStatusText = HasApiKey ? Texts.Get("settings.0130") : Texts.Get("settings.0131");
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = Texts.Format("settings.0132", ex.Message));
        }
    }

    [RelayCommand]
    private async Task Save()
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            TestResult = Texts.Get("settings.0133");
            return;
        }

        IsBusy = true;
        try
        {
            var config = new ProviderConfig
            {
                Id = _providerId == Guid.Empty ? Guid.NewGuid() : _providerId,
                ProviderType = ProviderType,
                DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? ProviderType : DisplayName.Trim(),
                BaseUrl = BaseUrl.Trim(),
                DefaultModel = DefaultModel.Trim(),
                IsDefault = IsDefault
            };
            await _onlineApi.SaveAsync(config, string.IsNullOrWhiteSpace(ApiKey) ? null : ApiKey.Trim(),
                CancellationToken.None);

            _providerId = config.Id;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HasApiKey = !string.IsNullOrWhiteSpace(ApiKey);
                TestResult = Texts.Get("settings.0134");
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = Texts.Format("settings.0135", ex.Message));
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task TestConnection()
    {
        if (Testing) return;
        Testing = true;
        TestResult = Texts.Get("settings.0136");
        try
        {
            var (ok, message) = await _onlineApi.TestAsync(BaseUrl, ApiKey, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = message);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = Texts.Format("settings.0137", ex.Message));
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => Testing = false);
        }
    }
}

/// <summary>日志级别下拉项，避免 ComboBox 直接绑定枚举值。</summary>
public sealed record LogLevelChoice(AppLogLevel Level, string Label);

/// <summary>设置页记忆列表的一行：类型标签 + 内容 + 时间，删除时按 Id 定位。</summary>
public sealed record MemoryItemRowViewModel(Guid Id, string KindLabel, string Content, string Meta);
