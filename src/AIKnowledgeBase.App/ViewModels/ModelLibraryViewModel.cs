namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AIKnowledgeBase.Core;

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

    /// <summary>预置候选模型；sourceUrl 为空者走 Ollama pull。名称随界面语言重建。</summary>
    private static (string Tag, string Name, ModelKind Kind, string? Url)[] BuildCatalog() => new[]
    {
        ("qwen2.5:7b", Texts.Get("modellibrary.0098"), ModelKind.Generate, (string?)null),
        ("qwen2.5:1.5b", Texts.Get("modellibrary.0099"), ModelKind.Generate, (string?)null),
        ("bge-m3:latest", Texts.Get("modellibrary.0100"), ModelKind.Embedding, (string?)null),
    };

    /// <summary>
    /// 语言切换后就地刷新列表文案：候选名称、状态文本。只改文本不重查数据库，
    /// 也不会把用户刚添加的直连候选丢掉。
    /// </summary>
    protected override void OnLanguageChanged()
    {
        var catalog = BuildCatalog();
        foreach (var item in Models)
        {
            if (item.IsCandidate)
            {
                item.StatusText = string.IsNullOrWhiteSpace(item.SourceUrl)
                    ? Texts.Get("modellibrary.0101")
                    : Texts.Get("modellibrary.0111");
            }
            else
            {
                item.RefreshLocalizedTexts();
            }

            var name = catalog.FirstOrDefault(c =>
                string.Equals(c.Tag, item.ModelTag, StringComparison.OrdinalIgnoreCase)).Name;
            if (name is not null) item.DisplayName = name;
        }
    }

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
                foreach (var (tag, name, kind, url) in BuildCatalog())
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
                        StatusText = Texts.Get("modellibrary.0101")
                    });
                }

                RecalculateTotal();
            });
        }
        catch (Exception ex)
        {
            Message = Texts.Format("modellibrary.0102", ex.Message);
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
        Message = Texts.Format("modellibrary.0103", item.DisplayName);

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
                    ? Texts.Format("modellibrary.0104", item.DisplayName)
                    : Texts.Format("modellibrary.0105", item.DisplayName, item.StatusText);
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.Status = DownloadStatus.Failed;
                Message = Texts.Format("modellibrary.0106", ex.Message);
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
            Message = Texts.Format("modellibrary.0107", item.DisplayName);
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
                Message = Texts.Format("modellibrary.0108", item.DisplayName);
            });
        }
        catch (Exception ex)
        {
            Message = Texts.Format("modellibrary.0109", ex.Message);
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
            Message = Texts.Get("modellibrary.0110");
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
            StatusText = Texts.Get("modellibrary.0111"),
            IsCandidate = true
        });

        NewModelTag = "";
        NewSourceUrl = "";
        NewExpectedSha256 = "";
        Message = Texts.Get("modellibrary.0112");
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
            DownloadStatus.Ready => Texts.Get("modellibrary.0113"),
            DownloadStatus.Paused => Texts.Get("modellibrary.0114"),
            DownloadStatus.Downloading => Texts.Get("modellibrary.0115"),
            _ => Texts.Get("modellibrary.0116")
        }
    };

    private void RecalculateTotal()
    {
        var ready = Models.Where(m => m.Status == DownloadStatus.Ready).Sum(m => m.SizeBytes);
        TotalSizeText = ModelItemViewModel.FormatSize(ready);
    }
}
