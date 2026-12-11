namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using AIKnowledgeBase.Core;

/// <summary>知识库管理页：知识库的创建、删除，以及跳转到文档页。</summary>
public sealed partial class KnowledgeBaseViewModel : ViewModelBase
{
    private readonly IDocumentStore _store;
    private Guid _pendingDeleteId;

    public ObservableCollection<KnowledgeBaseItemViewModel> KnowledgeBases { get; } = new();

    [ObservableProperty] private string message = "";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string newKnowledgeBaseName = "";
    [ObservableProperty] private string newKnowledgeBaseDescription = "";

    public KnowledgeBaseViewModel(IDocumentStore store)
    {
        _store = store;
        _ = LoadAsync();
    }

    public async Task RefreshAsync() => await LoadAsync();

    /// <summary>知识库数量提示：语言切换后就地重算，不回查数据库。</summary>
    private void UpdateCountMessage()
        => Message = KnowledgeBases.Count == 0
            ? Texts.Get("knowledgebase.0068")
            : Texts.Format("knowledgebase.0069", KnowledgeBases.Count);

    protected override void OnLanguageChanged() => UpdateCountMessage();

    private async Task LoadAsync()
    {
        try
        {
            var kbs = await _store.ListKnowledgeBasesAsync(CancellationToken.None);
            var items = new List<KnowledgeBaseItemViewModel>();
            foreach (var kb in kbs)
            {
                var docs = await _store.ListDocumentsAsync(kb.Id, CancellationToken.None);
                items.Add(new KnowledgeBaseItemViewModel(kb, docs.Count) { Owner = this });
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                KnowledgeBases.Clear();
                foreach (var item in items)
                    KnowledgeBases.Add(item);
                UpdateCountMessage();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Message = Texts.Format("knowledgebase.0070", ex.Message));
        }
    }

    [RelayCommand]
    private async Task CreateKnowledgeBase()
    {
        if (string.IsNullOrWhiteSpace(NewKnowledgeBaseName))
        {
            Message = Texts.Get("knowledgebase.0071");
            return;
        }

        IsBusy = true;
        try
        {
            var kb = new KnowledgeBase
            {
                Name = NewKnowledgeBaseName.Trim(),
                Description = string.IsNullOrWhiteSpace(NewKnowledgeBaseDescription)
                    ? null : NewKnowledgeBaseDescription.Trim()
            };
            await _store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
            NewKnowledgeBaseName = "";
            NewKnowledgeBaseDescription = "";
            Message = Texts.Format("knowledgebase.0072", kb.Name);
            await LoadAsync();
            // 通知对话页与文档页刷新知识库下拉，避免新建的库要重启才出现
            WeakReferenceMessenger.Default.Send(new KnowledgeBaseCreatedMessage(kb.Id));
        }
        catch (Exception ex)
        {
            Message = Texts.Format("knowledgebase.0073", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteKnowledgeBase(KnowledgeBaseItemViewModel? item)
    {
        if (item is null) return;
        if (_pendingDeleteId != item.Id)
        {
            _pendingDeleteId = item.Id;
            Message = Texts.Format("knowledgebase.0074", item.Name);
            return;
        }
        _pendingDeleteId = Guid.Empty;
        IsBusy = true;
        try
        {
            await _store.DeleteKnowledgeBaseAsync(item.Id, CancellationToken.None);
            // 通知对话页刷新知识库范围下拉，避免残留已删除的库
            WeakReferenceMessenger.Default.Send(new KnowledgeBaseDeletedMessage(item.Id));
            Message = Texts.Format("knowledgebase.0075", item.Name);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = Texts.Format("knowledgebase.0076", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void OpenDocuments(KnowledgeBaseItemViewModel? item)
    {
        if (item is null) return;
        WeakReferenceMessenger.Default.Send(new OpenDocumentsMessage(item.Id));
    }
}

/// <summary>从知识库页请求打开文档页并定位到指定知识库。</summary>
public sealed record OpenDocumentsMessage(Guid KnowledgeBaseId);

/// <summary>知识库已删除，对话页据此刷新知识库范围下拉。</summary>
public sealed record KnowledgeBaseDeletedMessage(Guid KnowledgeBaseId);

/// <summary>知识库已新建，对话页与文档页据此刷新知识库下拉。</summary>
public sealed record KnowledgeBaseCreatedMessage(Guid KnowledgeBaseId);
