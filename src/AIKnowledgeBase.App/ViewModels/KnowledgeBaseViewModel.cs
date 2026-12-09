namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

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
                Message = kbs.Count == 0 ? "还没有知识库，先创建一个吧" : $"共 {kbs.Count} 个知识库";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Message = $"加载知识库失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CreateKnowledgeBase()
    {
        if (string.IsNullOrWhiteSpace(NewKnowledgeBaseName))
        {
            Message = "请输入知识库名称";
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
            Message = $"已创建知识库「{kb.Name}」";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = $"创建失败：{ex.Message}";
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
            Message = $"再次点击删除以确认删除「{item.Name}」及其全部文档";
            return;
        }
        _pendingDeleteId = Guid.Empty;
        IsBusy = true;
        try
        {
            await _store.DeleteKnowledgeBaseAsync(item.Id, CancellationToken.None);
            Message = $"已删除知识库「{item.Name}」";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = $"删除失败：{ex.Message}";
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
