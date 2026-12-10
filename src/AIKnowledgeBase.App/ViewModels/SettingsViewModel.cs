namespace AIKnowledgeBase.App.ViewModels;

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

    [ObservableProperty] private string providerType = "OpenAI";
    [ObservableProperty] private string displayName = "DeepSeek";
    [ObservableProperty] private string baseUrl = "";
    [ObservableProperty] private string apiKey = "";
    [ObservableProperty] private string defaultModel = "";
    [ObservableProperty] private bool isDefault = true;
    [ObservableProperty] private bool hasApiKey;
    [ObservableProperty] private string testResult = "";
    [ObservableProperty] private bool testing;
    [ObservableProperty] private bool isBusy;

    // ---- 记忆系统 ----
    [ObservableProperty] private string memoryStats = Texts.Get("settings.0117");
    [ObservableProperty] private bool memoryEnabled = true;
    [ObservableProperty] private bool autoRecord = true;
    [ObservableProperty] private bool mqeEnabled;
    [ObservableProperty] private bool hydeEnabled;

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
        _ = LoadMemoryStatsAsync();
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
        IAppLogger? logger = null)
    {
        _onlineApi = onlineApi;
        _memory = memory;
        _config = config;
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
                TestResult = HasApiKey ? Texts.Get("settings.0130") : Texts.Get("settings.0131");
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
