namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>设置页：调节在线 API 地址、密钥、默认模型，并提供连通性测试。</summary>
public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly OnlineApiService _onlineApi;
    private readonly IMemoryManager _memory;
    private readonly AppConfig _config;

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
    [ObservableProperty] private string memoryStats = "加载中…";
    [ObservableProperty] private bool memoryEnabled = true;
    [ObservableProperty] private bool autoRecord = true;
    [ObservableProperty] private bool mqeEnabled;
    [ObservableProperty] private bool hydeEnabled;

    /// <summary>当前编辑的 Provider Id；新建为 Guid.Empty。</summary>
    private Guid _providerId = Guid.Empty;

    public string[] ProviderTypes { get; } = { "OpenAI", "DeepSeek", "Moonshot", "通义千问", "自定义" };

    public SettingsViewModel(OnlineApiService onlineApi, IMemoryManager memory, AppConfig config)
    {
        _onlineApi = onlineApi;
        _memory = memory;
        _config = config;
        MemoryEnabled = config.MemoryEnabled;
        AutoRecord = config.MemoryAutoRecord;
        MqeEnabled = config.RetrievalMqeEnabled;
        HydeEnabled = config.RetrievalHydeEnabled;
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
                $"工作 {counts.GetValueOrDefault(MemoryKind.Working)} · " +
                $"情景 {counts.GetValueOrDefault(MemoryKind.Episodic)} · " +
                $"语义 {counts.GetValueOrDefault(MemoryKind.Semantic)} · " +
                $"感知 {counts.GetValueOrDefault(MemoryKind.Perceptual)}");
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => MemoryStats = $"读取失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RefreshMemoryStats() => await LoadMemoryStatsAsync();

    [RelayCommand]
    private async Task ConsolidateMemory()
    {
        try
        {
            var a = await _memory.ConsolidateAsync(MemoryKind.Working, MemoryKind.Episodic, 0.7);
            var b = await _memory.ConsolidateAsync(MemoryKind.Episodic, MemoryKind.Semantic, 0.8);
            await LoadMemoryStatsAsync();
            TestResult = $"记忆整合完成：工作→情景 {a} 条，情景→语义 {b} 条";
        }
        catch (Exception ex) { TestResult = $"整合失败：{ex.Message}"; }
    }

    [RelayCommand]
    private async Task ForgetMemory()
    {
        try
        {
            var n = await _memory.ForgetAsync(ForgetStrategy.ImportanceBased, threshold: 0.1);
            await LoadMemoryStatsAsync();
            TestResult = $"已遗忘 {n} 条低重要性记忆";
        }
        catch (Exception ex) { TestResult = $"遗忘失败：{ex.Message}"; }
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
                    TestResult = "尚未配置在线 API，填写地址后点「保存」";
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
                TestResult = HasApiKey ? "已加载保存的配置（密钥已隐藏存储）" : "已加载配置，未保存密钥";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = $"加载配置失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task Save()
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            TestResult = "请先填写 API 地址";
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
                TestResult = "已保存 · 密钥加密存储，配置写入本地数据库";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = $"保存失败：{ex.Message}");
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
        TestResult = "正在测试连接…";
        try
        {
            var (ok, message) = await _onlineApi.TestAsync(BaseUrl, ApiKey, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = message);
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TestResult = $"测试异常：{ex.Message}");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => Testing = false);
        }
    }
}
