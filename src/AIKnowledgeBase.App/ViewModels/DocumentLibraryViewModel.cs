namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AIKnowledgeBase.Core;

/// <summary>
/// 文档管理页：选择知识库 + 文档导入（批量）、状态展示、重新索引、删除。
/// 知识库的创建/删除在独立的「知识库」页完成；文件选择由 View 通过 StorageProvider 完成。
/// </summary>
public sealed partial class DocumentLibraryViewModel : ViewModelBase
{
    private readonly IDocumentStore _store;
    private readonly IndexingService _indexing;

    public ObservableCollection<KnowledgeBaseItemViewModel> KnowledgeBases { get; } = new();
    public ObservableCollection<DocumentItemViewModel> Documents { get; } = new();

    [ObservableProperty] private KnowledgeBaseItemViewModel? selectedKnowledgeBase;
    [ObservableProperty] private string message = "";
    [ObservableProperty] private bool isBusy;

    public DocumentLibraryViewModel(IDocumentStore store, IndexingService indexing)
    {
        _store = store;
        _indexing = indexing;
        _ = LoadKnowledgeBasesAsync();
    }

    /// <summary>切换到文档页或知识库发生变化后刷新列表。</summary>
    public async Task RefreshAsync() => await LoadKnowledgeBasesAsync();

    /// <summary>已选知识库时，把「共 N 个文档」这行状态按当前语言重算，不回查数据库。</summary>
    protected override void OnLanguageChanged()
    {
        if (SelectedKnowledgeBase is not null)
            Message = Texts.Format("documentlibrary.0056", Documents.Count);
    }

    [RelayCommand]
    private async Task Refresh() => await LoadKnowledgeBasesAsync();

    /// <summary>由知识库页跳转过来时定位到指定知识库。</summary>
    public async Task SelectKnowledgeBaseAsync(Guid knowledgeBaseId)
    {
        await LoadKnowledgeBasesAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var item = KnowledgeBases.FirstOrDefault(k => k.Id == knowledgeBaseId);
            if (item is not null)
                SelectedKnowledgeBase = item;
        });
    }

    private async Task LoadKnowledgeBasesAsync()
    {
        try
        {
            var kbs = await _store.ListKnowledgeBasesAsync(CancellationToken.None);
            var items = new List<KnowledgeBaseItemViewModel>();
            foreach (var kb in kbs)
            {
                var docs = await _store.ListDocumentsAsync(kb.Id, CancellationToken.None);
                items.Add(new KnowledgeBaseItemViewModel(kb, docs.Count));
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                KnowledgeBases.Clear();
                foreach (var item in items)
                    KnowledgeBases.Add(item);

                // 保留当前选中，否则选第一个
                if (SelectedKnowledgeBase is not null)
                {
                    var match = KnowledgeBases.FirstOrDefault(k => k.Id == SelectedKnowledgeBase.Id);
                    SelectedKnowledgeBase = match;
                }
                else
                {
                    SelectedKnowledgeBase = KnowledgeBases.FirstOrDefault();
                }
            });

            if (SelectedKnowledgeBase is not null)
                await LoadDocumentsAsync(SelectedKnowledgeBase.Id);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("documentlibrary.0055", ex.Message);
        }
    }

    partial void OnSelectedKnowledgeBaseChanged(KnowledgeBaseItemViewModel? value)
    {
        foreach (var kb in KnowledgeBases)
            kb.IsSelected = kb == value;
        if (value is not null)
            _ = LoadDocumentsAsync(value.Id);
        else
            Dispatcher.UIThread.Post(() => Documents.Clear());
    }

    private async Task LoadDocumentsAsync(Guid knowledgeBaseId)
    {
        try
        {
            var docs = await _store.ListDocumentsAsync(knowledgeBaseId, CancellationToken.None);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Documents.Clear();
                foreach (var doc in docs)
                    Documents.Add(new DocumentItemViewModel(doc,
                        onReindex: item => _ = ReindexDocument(item),
                        onDelete: item => _ = DeleteDocument(item)));
            });
            Message = Texts.Format("documentlibrary.0056", docs.Count);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("documentlibrary.0057", ex.Message);
        }
    }

    /// <summary>供 View 在选择/拖拽文件后调用。</summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (SelectedKnowledgeBase is null)
        {
            Message = Texts.Get("documentlibrary.0058");
            return;
        }
        if (filePaths.Count == 0) return;

        IsBusy = true;
        var success = 0;
        var failed = 0;
        try
        {
            foreach (var path in filePaths)
            {
                Message = Texts.Format("documentlibrary.0059", Path.GetFileName(path));
                var doc = await _indexing.IndexAsync(path, SelectedKnowledgeBase.Id,
                    progress: new Progress<(DocumentStatus, string)>(p =>
                        Dispatcher.UIThread.Post(() => Message = $"{Path.GetFileName(path)}：{p.Item2}")),
                    ct: CancellationToken.None);

                if (doc.Status == DocumentStatus.Indexed) success++;
                else failed++;
            }

            await LoadDocumentsAsync(SelectedKnowledgeBase.Id);
            await LoadKnowledgeBasesAsync();
            Message = Texts.Format("documentlibrary.0060", success, failed);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("documentlibrary.0061", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ReindexDocument(DocumentItemViewModel? item)
    {
        if (item is null) return;
        IsBusy = true;
        try
        {
            var doc = await _store.GetDocumentAsync(item.Id, CancellationToken.None);
            if (doc is null) return;
            await _indexing.ReindexAsync(doc,
                progress: new Progress<(DocumentStatus, string)>(p =>
                    Dispatcher.UIThread.Post(() => Message = $"{item.FileName}：{p.Item2}")),
                ct: CancellationToken.None);
            await LoadDocumentsAsync(doc.KnowledgeBaseId);
            Message = Texts.Format("documentlibrary.0062", item.FileName);
        }
        catch (Exception ex)
        {
            Message = Texts.Format("documentlibrary.0063", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteDocument(DocumentItemViewModel? item)
    {
        if (item is null) return;
        if (_pendingDeleteDocId != item.Id)
        {
            _pendingDeleteDocId = item.Id;
            Message = Texts.Format("documentlibrary.0064", item.FileName);
            return;
        }
        _pendingDeleteDocId = Guid.Empty;

        try
        {
            await _store.DeleteDocumentAsync(item.Id, CancellationToken.None);
            Message = Texts.Format("documentlibrary.0065", item.FileName);
            await LoadDocumentsAsync(item.Model.KnowledgeBaseId);
            await LoadKnowledgeBasesAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("documentlibrary.0066", ex.Message);
        }
    }

    private Guid _pendingDeleteDocId;
}
