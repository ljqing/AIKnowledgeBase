namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

/// <summary>模型库列表项：既可是已下载记录，也可是候选目录项。</summary>
public sealed partial class ModelItemViewModel : ViewModelBase
{
    [ObservableProperty] private string modelTag = "";
    [ObservableProperty] private string displayName = "";
    [ObservableProperty] private ModelKind kind;
    [ObservableProperty] private DownloadStatus status = DownloadStatus.Failed;
    [ObservableProperty] private double percent;
    [ObservableProperty] private long sizeBytes;
    [ObservableProperty] private string? sourceUrl;
    [ObservableProperty] private string? expectedSha256;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string statusText = "未下载";
    [ObservableProperty] private string sizeText = "—";

    /// <summary>是否为候选（尚未有下载记录）。</summary>
    [ObservableProperty] private bool isCandidate;

    partial void OnStatusChanged(DownloadStatus value) => StatusText = ToStatusText(value);

    partial void OnSizeBytesChanged(long value) => SizeText = FormatSize(value);

    partial void OnPercentChanged(double value)
    {
        if (Status == DownloadStatus.Downloading)
            StatusText = $"下载中 {value:0}%";
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.#} {units[i]}";
    }

    private static string ToStatusText(DownloadStatus status) => status switch
    {
        DownloadStatus.Downloading => "下载中",
        DownloadStatus.Ready => "已就绪",
        DownloadStatus.Paused => "已暂停 · 可续传",
        DownloadStatus.Failed => "下载失败",
        _ => "未下载"
    };
}
