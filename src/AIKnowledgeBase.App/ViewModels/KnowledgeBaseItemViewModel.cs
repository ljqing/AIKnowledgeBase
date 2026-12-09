namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>知识库列表项。</summary>
public sealed partial class KnowledgeBaseItemViewModel : ViewModelBase
{
    public KnowledgeBaseViewModel? Owner { get; init; }

    [ObservableProperty] private Guid id;
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string description = "";
    [ObservableProperty] private int documentCount;
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private string createdText = "";

    public KnowledgeBase Model { get; }

    public KnowledgeBaseItemViewModel(KnowledgeBase kb, int documentCount = 0)
    {
        Model = kb;
        Id = kb.Id;
        Name = kb.Name;
        Description = string.IsNullOrWhiteSpace(kb.Description) ? "本地知识库" : kb.Description;
        this.documentCount = documentCount;
        CreatedText = kb.CreatedAt.ToString("yyyy-MM-dd");
    }

    [RelayCommand]
    private void OpenDocuments() => Owner?.OpenDocuments(this);

    [RelayCommand]
    private void Delete() => Owner?.DeleteKnowledgeBase(this);
}
