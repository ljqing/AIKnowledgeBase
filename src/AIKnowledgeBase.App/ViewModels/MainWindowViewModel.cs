namespace AIKnowledgeBase.App.ViewModels;

using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

/// <summary>主窗口 ViewModel：侧边栏导航 + 页面切换。</summary>
public sealed partial class MainWindowViewModel : ViewModelBase
{
    [ObservableProperty] private ViewModelBase currentPage;
    [ObservableProperty] private string pageTitle = Texts.Get("nav.knowledge");
    [ObservableProperty] private string versionText;

    private readonly ModelLibraryViewModel _modelLibrary;
    private readonly SettingsViewModel _settings;
    private readonly ChatViewModel _chat;
    private readonly DocumentLibraryViewModel _documents;
    private readonly KnowledgeBaseViewModel _knowledgeBases;

    public MainWindowViewModel(ModelLibraryViewModel modelLibrary, SettingsViewModel settings,
        ChatViewModel chat, DocumentLibraryViewModel documents, KnowledgeBaseViewModel knowledgeBases,
        AppConfig config)
    {
        _modelLibrary = modelLibrary;
        _settings = settings;
        _chat = chat;
        _documents = documents;
        _knowledgeBases = knowledgeBases;
        VersionText = Texts.Format("mainwindow.version", config.Theme);
        currentPage = _knowledgeBases;
        WeakReferenceMessenger.Default.Register<OpenDocumentsMessage>(this, (_, message) =>
            _ = ShowDocumentsForAsync(message.KnowledgeBaseId));
    }

    private async Task ShowDocumentsForAsync(Guid knowledgeBaseId)
    {
        Navigate("documents");
        await _documents.SelectKnowledgeBaseAsync(knowledgeBaseId);
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        (ViewModelBase target, string title) = page switch
        {
            "knowledge" => ((ViewModelBase)_knowledgeBases, Texts.Get("nav.knowledge")),
            "documents" => ((ViewModelBase)_documents, Texts.Get("nav.documents")),
            "chat" => ((ViewModelBase)_chat, Texts.Get("nav.chat")),
            "models" => ((ViewModelBase)_modelLibrary, Texts.Get("nav.models")),
            "settings" => ((ViewModelBase)_settings, Texts.Get("nav.settings")),
            _ => ((ViewModelBase)_knowledgeBases, Texts.Get("nav.knowledge"))
        };
        CurrentPage = target;
        PageTitle = title;

        if (ReferenceEquals(target, _documents))
            _ = _documents.RefreshAsync();
        if (ReferenceEquals(target, _knowledgeBases))
            _ = _knowledgeBases.RefreshAsync();
    }
}

/// <summary>未完成页面的占位 ViewModel。</summary>
public sealed partial class PlaceholderViewModel : ViewModelBase
{
    [ObservableProperty] private string title;
    [ObservableProperty] private string description;

    public PlaceholderViewModel(string title, string description)
    {
        this.title = title;
        this.description = description;
    }
}
