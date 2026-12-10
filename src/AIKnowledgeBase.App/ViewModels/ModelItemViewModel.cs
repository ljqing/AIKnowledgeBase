namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using AIKnowledgeBase.Core;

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
    [ObservableProperty] private string statusText = Texts.Get("modelitem.0091");
    [ObservableProperty] private string sizeText = "—";

    /// <summary>是否为候选（尚未有下载记录）。</summary>
    [ObservableProperty] private bool isCandidate;

    partial void OnStatusChanged(DownloadStatus value) => StatusText = ToStatusText(value);

    /// <summary>语言切换后就地重算状态文案（下载中仍带上百分比），保持原有下载状态不变。</summary>
    public void RefreshLocalizedTexts()
        => StatusText = Status == DownloadStatus.Downloading && Percent > 0
            ? Texts.Format("modelitem.0092", Percent)
            : ToStatusText(Status);

    partial void OnSizeBytesChanged(long value) => SizeText = FormatSize(value);

    partial void OnPercentChanged(double value)
    {
        if (Status == DownloadStatus.Downloading)
            StatusText = Texts.Format("modelitem.0092", value);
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
        DownloadStatus.Downloading => Texts.Get("modelitem.0093"),
        DownloadStatus.Ready => Texts.Get("modelitem.0094"),
        DownloadStatus.Paused => Texts.Get("modelitem.0095"),
        DownloadStatus.Failed => Texts.Get("modelitem.0096"),
        _ => Texts.Get("modelitem.0097")
    };
}
