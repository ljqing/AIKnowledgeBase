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

    private readonly ModelLibraryViewModel _modelLibrary;
    private readonly SettingsViewModel _settings;
    private readonly ChatViewModel _chat;
    private readonly DocumentLibraryViewModel _documents;
    private readonly KnowledgeBaseViewModel _knowledgeBases;
    private readonly SkillLibraryViewModel _skills;
    private readonly McpServerViewModel _mcp;
    private readonly PptGeneratorViewModel _ppt;
    private readonly AppConfig _config;
    private string _pageKey = "knowledge";

    /// <summary>按当前页面键实时取文案，语言切换后由基类通知重新求值。</summary>
    public string PageTitle => Texts.Get("nav." + _pageKey);

    /// <summary>版本文案实时计算，避免语言切换后残留旧语言。</summary>
    public string VersionText => Texts.Format("mainwindow.version", _config.Theme);

    /// <summary>顶栏语言按钮上的短代号：中文界面显示「EN」，英文界面显示「中」，即点一下会切到的语言。</summary>
    public string LanguageToggleLabel => LocalizationService.Instance.NextLanguage.ShortLabel;

    /// <summary>语言按钮的悬停提示，跟随目标语言（「切换到 English」/「Switch to 简体中文」）。</summary>
    public string LanguageToggleTip
        => Texts.Format("xaml.0089", LocalizationService.Instance.NextLanguage.DisplayName);

    /// <summary>左侧导航栏是否折叠成窄条；折叠后主内容区自动占据释放的宽度。</summary>
    [ObservableProperty] private bool isSidebarCollapsed;

    public MainWindowViewModel(ModelLibraryViewModel modelLibrary, SettingsViewModel settings,
        ChatViewModel chat, DocumentLibraryViewModel documents, KnowledgeBaseViewModel knowledgeBases,
        SkillLibraryViewModel skills, McpServerViewModel mcp, PptGeneratorViewModel ppt, AppConfig config)
    {
        _modelLibrary = modelLibrary;
        _settings = settings;
        _chat = chat;
        _documents = documents;
        _knowledgeBases = knowledgeBases;
        _skills = skills;
        _mcp = mcp;
        _ppt = ppt;
        _config = config;
        currentPage = _knowledgeBases;
        WeakReferenceMessenger.Default.Register<OpenDocumentsMessage>(this, (_, message) =>
            _ = ShowDocumentsForAsync(message.KnowledgeBaseId));
    }

    private async Task ShowDocumentsForAsync(Guid knowledgeBaseId)
    {
        Navigate("documents");
        await _documents.SelectKnowledgeBaseAsync(knowledgeBaseId);
    }

    /// <summary>收起/展开左侧导航栏，扩大或还原内容显示区域。</summary>
    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    /// <summary>一键在中文/英文之间切换界面语言；按钮标签全靠基类的语言变更通知刷新。</summary>
    [RelayCommand]
    private void ToggleLanguage() => LocalizationService.Instance.ToggleCulture();

    [RelayCommand]
    private void Navigate(string page)
    {
        _pageKey = page switch
        {
            "documents" or "chat" or "ppt" or "models" or "settings" or "skills" or "mcp" => page,
            _ => "knowledge"
        };

        CurrentPage = _pageKey switch
        {
            "documents" => _documents,
            "chat" => _chat,
            "ppt" => _ppt,
            "models" => _modelLibrary,
            "settings" => _settings,
            "skills" => _skills,
            "mcp" => _mcp,
            _ => _knowledgeBases
        };
        OnPropertyChanged(nameof(PageTitle));

        if (ReferenceEquals(CurrentPage, _documents))
            _ = _documents.RefreshAsync();
        if (ReferenceEquals(CurrentPage, _knowledgeBases))
            _ = _knowledgeBases.RefreshAsync();
        // 切回对话页时重拉知识库范围下拉，新建的库不必重启才出现
        if (ReferenceEquals(CurrentPage, _chat))
            _ = _chat.RefreshKnowledgeBaseChoicesAsync();
        if (ReferenceEquals(CurrentPage, _ppt))
            _ = _ppt.RefreshAsync();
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
