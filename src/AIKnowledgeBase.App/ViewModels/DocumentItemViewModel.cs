namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.Core.Models;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>文档列表项：展示文件名、处理状态、片段数与错误信息。</summary>
public sealed partial class DocumentItemViewModel : ViewModelBase
{
    private readonly Action<DocumentItemViewModel>? _onReindex;
    private readonly Action<DocumentItemViewModel>? _onDelete;

    [ObservableProperty] private Guid id;
    [ObservableProperty] private string fileName = "";
    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private string detailText = "";
    [ObservableProperty] private IBrush statusForeground = Brush.Parse("#B8862D");
    [ObservableProperty] private int chunkCount;
    [ObservableProperty] private string? errorMessage;
    [ObservableProperty] private bool canReindex;

    public Document Model { get; }

    public DocumentItemViewModel(Document document,
        Action<DocumentItemViewModel>? onReindex = null,
        Action<DocumentItemViewModel>? onDelete = null)
    {
        Model = document;
        _onReindex = onReindex;
        _onDelete = onDelete;
        Update(document);
    }

    public void Update(Document document)
    {
        Id = document.Id;
        FileName = document.FileName;
        ChunkCount = document.ChunkCount;
        ErrorMessage = document.ErrorMessage;
        StatusText = document.Status switch
        {
            DocumentStatus.Pending => "待处理",
            DocumentStatus.Parsing => "解析中…",
            DocumentStatus.Chunking => "切分中…",
            DocumentStatus.Embedding => "向量化中…",
            DocumentStatus.Indexed => "已索引",
            DocumentStatus.Failed => "失败",
            _ => document.Status.ToString()
        };
        StatusForeground = document.Status switch
        {
            DocumentStatus.Indexed => Brush.Parse("#3E7A5E"), // SuccessBrush
            DocumentStatus.Failed => Brush.Parse("#B44A3E"),  // DangerBrush
            _ => Brush.Parse("#B8862D")                       // WarningBrush
        };
        DetailText = document.Status == DocumentStatus.Indexed
            ? $"{document.ChunkCount} 个片段"
            : document.ErrorMessage ?? "";
        CanReindex = document.Status == DocumentStatus.Indexed || document.Status == DocumentStatus.Failed;
    }

    [RelayCommand]
    private void Reindex() => _onReindex?.Invoke(this);

    [RelayCommand]
    private void Delete() => _onDelete?.Invoke(this);
}
