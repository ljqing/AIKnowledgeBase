namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>模型库页面：候选模型目录 + 下载记录，支持下载/续传/取消/删除。</summary>
public sealed partial class ModelLibraryViewModel : ViewModelBase
{
    private readonly IModelDownloader _downloader;
    private readonly IModelDownloadStore _store;
    private readonly string _modelsDirectory;

    public ObservableCollection<ModelItemViewModel> Models { get; } = new();

    [ObservableProperty] private string totalSizeText = "0 B";
    [ObservableProperty] private string? message;
    [ObservableProperty] private string newModelTag = "";
    [ObservableProperty] private string newSourceUrl = "";
    [ObservableProperty] private string newExpectedSha256 = "";
    [ObservableProperty] private int newKindIndex;

    public ModelLibraryViewModel(IModelDownloader downloader, IModelDownloadStore store, AppConfig config)
    {
        _downloader = downloader;
        _store = store;
        _modelsDirectory = config.ModelsDirectory;
        _ = LoadAsync();
    }

    /// <summary>预置候选模型；sourceUrl 为空者走 Ollama pull。</summary>
    private static readonly (string Tag, string Name, ModelKind Kind, string? Url)[] Catalog =
    {
        ("qwen2.5:7b", "Qwen2.5 7B · 通用对话", ModelKind.Generate, null),
        ("qwen2.5:1.5b", "Qwen2.5 1.5B · 轻量对话", ModelKind.Generate, null),
        ("bge-m3:latest", "BGE-M3 · 向量化", ModelKind.Embedding, null),
    };

    private async Task LoadAsync()
    {
        try
        {
            var records = await _store.ListAsync(CancellationToken.None);
            var byTag = records.ToDictionary(r => r.ModelTag, StringComparer.OrdinalIgnoreCase);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Models.Clear();
                // 已下载 / 下载中 / 暂停的记录
                foreach (var r in records.OrderByDescending(r => r.DownloadedAt))
                    Models.Add(ToItem(r));

                // 候选目录中尚未有记录的
                foreach (var (tag, name, kind, url) in Catalog)
                {
                    if (byTag.ContainsKey(tag)) continue;
                    Models.Add(new ModelItemViewModel
                    {
                        ModelTag = tag,
                        DisplayName = name,
                        Kind = kind,
                        SourceUrl = url,
                        Status = DownloadStatus.Failed,
                        IsCandidate = true,
                        StatusText = "未下载"
                    });
                }

                RecalculateTotal();
            });
        }
        catch (Exception ex)
        {
            Message = $"加载模型列表失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task Download(ModelItemViewModel item)
    {
        if (item.IsBusy) return;
        item.IsBusy = true;
        item.IsCandidate = false;
        item.Status = DownloadStatus.Downloading;
        item.Percent = 0;
        Message = $"开始下载 {item.DisplayName}";

        try
        {
            var request = new ModelDownloadRequest
            {
                ModelTag = item.ModelTag,
                SourceUrl = item.SourceUrl,
                ExpectedSha256 = item.ExpectedSha256,
                Kind = item.Kind
            };

            await foreach (var p in _downloader.DownloadAsync(request, CancellationToken.None))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    item.Percent = Math.Clamp(p.Percent, 0, 100);
                    item.SizeBytes = p.BytesDownloaded;
                    item.Status = DownloadStatus.Downloading;
                });
            }

            var record = await _store.GetAsync(item.ModelTag, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.Status = record?.Status ?? DownloadStatus.Ready;
                item.SizeBytes = record?.SizeBytes ?? item.SizeBytes;
                item.Percent = item.Status == DownloadStatus.Ready ? 100 : item.Percent;
                RecalculateTotal();
                Message = item.Status == DownloadStatus.Ready
                    ? $"{item.DisplayName} 下载完成"
                    : $"{item.DisplayName} 下载未成功（{item.StatusText}）";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.Status = DownloadStatus.Failed;
                Message = $"下载失败：{ex.Message}";
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => item.IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task Cancel(ModelItemViewModel item)
    {
        await _downloader.CancelAsync(item.ModelTag, CancellationToken.None);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            item.Status = DownloadStatus.Paused;
            Message = $"{item.DisplayName} 已暂停，下次下载可续传";
        });
    }

    [RelayCommand]
    private async Task Delete(ModelItemViewModel item)
    {
        try
        {
            await _downloader.DeleteAsync(item.ModelTag, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Models.Remove(item);
                RecalculateTotal();
                Message = $"已删除 {item.DisplayName}";
            });
        }
        catch (Exception ex)
        {
            Message = $"删除失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    /// <summary>添加直连 GGUF 候选源，触发本地侧断点续传下载路径。</summary>
    [RelayCommand]
    private void AddCandidate()
    {
        if (string.IsNullOrWhiteSpace(NewModelTag) || string.IsNullOrWhiteSpace(NewSourceUrl))
        {
            Message = "请填写模型名称与 GGUF 下载地址";
            return;
        }

        var sha = string.IsNullOrWhiteSpace(NewExpectedSha256) ? null : NewExpectedSha256.Trim();
        Models.Add(new ModelItemViewModel
        {
            ModelTag = NewModelTag.Trim(),
            DisplayName = NewModelTag.Trim(),
            Kind = NewKindIndex == 1 ? ModelKind.Embedding : ModelKind.Generate,
            SourceUrl = NewSourceUrl.Trim(),
            ExpectedSha256 = sha,
            Status = DownloadStatus.Failed,
            StatusText = "未下载 · 直连源",
            IsCandidate = true
        });

        NewModelTag = "";
        NewSourceUrl = "";
        NewExpectedSha256 = "";
        Message = "已添加直连源，点击「下载」开始（支持断点续传）";
    }

    private static ModelItemViewModel ToItem(DownloadedModel r) => new()
    {
        ModelTag = r.ModelTag,
        DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? r.ModelTag : r.DisplayName,
        Kind = r.Kind,
        Status = r.Status,
        SizeBytes = r.SizeBytes,
        SourceUrl = r.SourceUrl,
        Percent = r.Status == DownloadStatus.Ready ? 100 : 0,
        StatusText = r.Status switch
        {
            DownloadStatus.Ready => "已就绪",
            DownloadStatus.Paused => "已暂停 · 可续传",
            DownloadStatus.Downloading => "未完成 · 可续传",
            _ => "下载失败 · 可重试"
        }
    };

    private void RecalculateTotal()
    {
        var ready = Models.Where(m => m.Status == DownloadStatus.Ready).Sum(m => m.SizeBytes);
        TotalSizeText = ModelItemViewModel.FormatSize(ready);
    }
}
