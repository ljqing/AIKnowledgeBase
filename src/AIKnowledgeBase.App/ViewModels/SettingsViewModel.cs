namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AIKnowledgeBase.Core;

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
    [ObservableProperty] private string memoryStats = Texts.Get("settings.0117");
    [ObservableProperty] private bool memoryEnabled = true;
    [ObservableProperty] private bool autoRecord = true;
    [ObservableProperty] private bool mqeEnabled;
    [ObservableProperty] private bool hydeEnabled;

    /// <summary>当前编辑的 Provider Id；新建为 Guid.Empty。</summary>
    private Guid _providerId = Guid.Empty;

    public string[] ProviderTypes { get; } = { "OpenAI", "DeepSeek", "Moonshot", Texts.Get("settings.0118"), Texts.Get("settings.0119") };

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
