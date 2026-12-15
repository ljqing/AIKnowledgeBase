namespace AIKnowledgeBase.App.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Ppt;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

/// <summary>生成 PPT 页：填写主题与要求，调用推理引擎生成大纲并排版为 .pptx 文件。</summary>
public sealed partial class PptGeneratorViewModel : ViewModelBase
{
    private static readonly int[] SlideCountValues = { 5, 6, 8, 10, 12, 15 };

    private readonly PptGenerationService _service;
    private readonly IDocumentStore _documentStore;
    private readonly OllamaInferenceEngine _localEngine;
    private readonly OnlineInferenceEngine _onlineEngine;
    private readonly AppConfig _config;
    private readonly IAppLogger _log;
    private readonly List<KnowledgeBase> _knowledgeBases = new();

    private CancellationTokenSource? _activeCts;
    private PptGenerationResult? _lastResult;
    private bool _hasLoadedKnowledgeBases;
    private int _selectedSlideCountValue = 8;
    private string _selectedThemeId = PptThemes.Business;
    private EngineKind _selectedEngineKind = EngineKind.Local;
    private string _selectedLanguageCode = "zh-CN";
    private PptKnowledgeSourceChoice _selectedKnowledgeSource = new(null, false, "");

    public ObservableCollection<PptPreviewSlideViewModel> PreviewSlides { get; } = new();
    public ObservableCollection<PptFileItemViewModel> History { get; } = new();

    public IReadOnlyList<PptSlideCountChoice> SlideCountChoices { get; private set; } = Array.Empty<PptSlideCountChoice>();
    public IReadOnlyList<PptThemeChoice> Themes { get; private set; } = Array.Empty<PptThemeChoice>();
    public IReadOnlyList<PptEngineChoice> EngineChoices { get; private set; } = Array.Empty<PptEngineChoice>();
    public IReadOnlyList<PptLanguageChoice> LanguageChoices { get; private set; } = Array.Empty<PptLanguageChoice>();
    public IReadOnlyList<PptKnowledgeSourceChoice> KnowledgeSourceChoices { get; private set; } = Array.Empty<PptKnowledgeSourceChoice>();

    [ObservableProperty] private string topic = "";
    [ObservableProperty] private string requirements = "";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private string resultSummary = "";
    [ObservableProperty] private bool hasHistory;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private PptFileItemViewModel? generatedFile;

    public bool HasResult => GeneratedFile is not null;

    public string OutputDirectory => _service.OutputDirectory;

    public string OutputHint => Texts.Format("ppt.output.hint", OutputDirectory);

    public PptSlideCountChoice SelectedSlideCount
    {
        get => SlideCountChoices.FirstOrDefault(c => c.Value == _selectedSlideCountValue) ?? SlideCountChoices[0];
        set
        {
            if (value is null || value.Value == _selectedSlideCountValue) return;
            _selectedSlideCountValue = value.Value;
            OnPropertyChanged();
        }
    }

    public PptThemeChoice SelectedTheme
    {
        get => Themes.FirstOrDefault(t => t.Id == _selectedThemeId) ?? Themes[0];
        set
        {
            if (value is null || value.Id == _selectedThemeId) return;
            _selectedThemeId = value.Id;
            OnPropertyChanged();
        }
    }

    public PptEngineChoice SelectedEngine
    {
        get => EngineChoices.FirstOrDefault(e => e.Kind == _selectedEngineKind) ?? EngineChoices[0];
        set
        {
            if (value is null || value.Kind == _selectedEngineKind) return;
            _selectedEngineKind = value.Kind;
            OnPropertyChanged();
        }
    }

    public PptLanguageChoice SelectedLanguage
    {
        get => LanguageChoices.FirstOrDefault(l => l.Code == _selectedLanguageCode) ?? LanguageChoices[0];
        set
        {
            if (value is null || value.Code == _selectedLanguageCode) return;
            _selectedLanguageCode = value.Code;
            OnPropertyChanged();
        }
    }

    public PptKnowledgeSourceChoice SelectedKnowledgeSource
    {
        get => _selectedKnowledgeSource;
        set
        {
            if (value is null || Equals(_selectedKnowledgeSource, value)) return;
            _selectedKnowledgeSource = value;
            OnPropertyChanged();
        }
    }

    public PptGeneratorViewModel(
        PptGenerationService service,
        IDocumentStore documentStore,
        OllamaInferenceEngine localEngine,
        OnlineInferenceEngine onlineEngine,
        AppConfig config,
        IAppLogger? logger = null)
    {
        _service = service;
        _documentStore = documentStore;
        _localEngine = localEngine;
        _onlineEngine = onlineEngine;
        _config = config;
        _log = logger ?? NullAppLogger.Instance;
        _selectedEngineKind = string.Equals(config.DefaultEngine, "Online", StringComparison.OrdinalIgnoreCase)
            ? EngineKind.Online
            : EngineKind.Local;
        _selectedLanguageCode = PptOutput.NormalizeLanguage(Texts.Culture);

        RebuildStaticChoices();
        RebuildKnowledgeChoices(useDefault: true);

        WeakReferenceMessenger.Default.Register<KnowledgeBaseCreatedMessage>(
            this, (_, _) => _ = LoadKnowledgeBasesAsync());
        WeakReferenceMessenger.Default.Register<KnowledgeBaseDeletedMessage>(
            this, (_, _) => _ = LoadKnowledgeBasesAsync());

        _ = RefreshAsync();
    }

    protected override void OnLanguageChanged()
    {
        RebuildStaticChoices();
        RebuildKnowledgeChoices();
        if (_lastResult is not null)
            UpdateResultSummary(_lastResult);
        if (!IsBusy)
            StatusText = "";
        RefreshHistory();
    }

    /// <summary>进入页面时刷新知识库下拉与最近生成列表。</summary>
    public async Task RefreshAsync()
    {
        await LoadKnowledgeBasesAsync();
        RefreshHistory();
    }

    private void RebuildStaticChoices()
    {
        SlideCountChoices = SlideCountValues
            .Select(v => new PptSlideCountChoice(v, Texts.Format("ppt.slideCountLabel", v)))
            .ToList();
        Themes = new[]
        {
            new PptThemeChoice(PptThemes.Business, Texts.Get("ppt.theme.business"),
                CreateBrush("#0F2B46"), CreateBrush("#2E7BE6"), CreateBrush("#FFFFFF")),
            new PptThemeChoice(PptThemes.Minimal, Texts.Get("ppt.theme.minimal"),
                CreateBrush("#161A1F"), CreateBrush("#4B5563"), CreateBrush("#FFFFFF")),
            new PptThemeChoice(PptThemes.Warm, Texts.Get("ppt.theme.warm"),
                CreateBrush("#5B2E1A"), CreateBrush("#D96B27"), CreateBrush("#FFF8F1"))
        };
        EngineChoices = new[]
        {
            new PptEngineChoice(EngineKind.Local, Texts.Get("ppt.engine.local")),
            new PptEngineChoice(EngineKind.Online, Texts.Get("ppt.engine.online"))
        };
        LanguageChoices = new[]
        {
            new PptLanguageChoice("zh-CN", Texts.Get("ppt.lang.zh-CN")),
            new PptLanguageChoice("en-US", Texts.Get("ppt.lang.en-US"))
        };

        OnPropertyChanged(nameof(SlideCountChoices));
        OnPropertyChanged(nameof(SelectedSlideCount));
        OnPropertyChanged(nameof(Themes));
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(EngineChoices));
        OnPropertyChanged(nameof(SelectedEngine));
        OnPropertyChanged(nameof(LanguageChoices));
        OnPropertyChanged(nameof(SelectedLanguage));
    }

    private void RebuildKnowledgeChoices(bool useDefault = false)
    {
        var previous = _selectedKnowledgeSource;
        var choices = new List<PptKnowledgeSourceChoice>
        {
            new(null, false, Texts.Get("ppt.kb.none")),
            new(null, true, Texts.Get("ppt.kb.all"))
        };
        choices.AddRange(_knowledgeBases.Select(kb => new PptKnowledgeSourceChoice(kb.Id, true, kb.Name)));

        PptKnowledgeSourceChoice next;
        if (useDefault)
            next = _knowledgeBases.Count > 0 ? choices[1] : choices[0];
        else if (!previous.UseKnowledgeBase)
            next = choices[0];
        else if (previous.KnowledgeBaseId is { } id)
            next = choices.FirstOrDefault(c => c.KnowledgeBaseId == id)
                   ?? (_knowledgeBases.Count > 0 ? choices[1] : choices[0]);
        else
            next = choices[1];

        _selectedKnowledgeSource = next;
        KnowledgeSourceChoices = choices;
        OnPropertyChanged(nameof(KnowledgeSourceChoices));
        OnPropertyChanged(nameof(SelectedKnowledgeSource));
    }

    private async Task LoadKnowledgeBasesAsync()
    {
        IReadOnlyList<KnowledgeBase> kbs;
        try
        {
            kbs = await _documentStore.ListKnowledgeBasesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", "加载知识库列表失败", ex);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var firstLoad = !_hasLoadedKnowledgeBases;
            _knowledgeBases.Clear();
            _knowledgeBases.AddRange(kbs);
            _hasLoadedKnowledgeBases = true;
            RebuildKnowledgeChoices(useDefault: firstLoad);
        });
    }

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateAsync()
    {
        var topic = Topic.Trim();
        if (topic.Length == 0)
        {
            StatusText = Texts.Get("ppt.error.topicRequired");
            return;
        }
        if (IsBusy) return;

        IsBusy = true;
        StatusText = "";
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        try
        {
            var selectedEngine = SelectedEngine.Kind;
            var primary = selectedEngine == EngineKind.Local
                ? (IInferenceEngine)_localEngine
                : _onlineEngine;
            IInferenceEngine? fallback = null;
            if (_config.EngineAutoSwitch)
                fallback = selectedEngine == EngineKind.Local ? _onlineEngine : _localEngine;

            EngineKind? fallbackKind = null;
            var engine = new ResilientInferenceEngine(
                primary, fallback, (kind, _) => fallbackKind = kind, _log);

            var selectedKb = SelectedKnowledgeSource;
            var request = new PptGenerateRequest
            {
                Topic = topic,
                Requirements = Requirements.Trim(),
                Theme = SelectedTheme.Id,
                SlideCount = SelectedSlideCount.Value,
                Language = SelectedLanguage.Code,
                UseKnowledgeBase = selectedKb.UseKnowledgeBase,
                KnowledgeBaseId = selectedKb.KnowledgeBaseId
            };

            var progress = new UiProgress<PptGenerationStage>(stage =>
            {
                if (ct.IsCancellationRequested || !IsBusy) return;
                StatusText = StageText(stage);
            });

            var result = await _service.GenerateAsync(request, engine, progress, ct);

            ShowResult(result);
            var done = Texts.Format("ppt.status.done", Path.GetFileName(result.FilePath));
            if (fallbackKind is { } kind)
            {
                var label = kind == EngineKind.Local
                    ? Texts.Get("ppt.engine.local")
                    : Texts.Get("ppt.engine.online");
                done = done + " · " + Texts.Format("ppt.engine.fallback", label);
            }
            StatusText = done;
            RefreshHistory();
        }
        catch (OperationCanceledException)
        {
            StatusText = Texts.Get("ppt.status.cancelled");
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or SocketException)
        {
            _log.Warn("Ppt", Texts.Get("ppt.error.generate"), ex);
            StatusText = Texts.Format("ppt.error.connection", ex.Message);
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", Texts.Get("ppt.error.generate"), ex);
            StatusText = Texts.Format("ppt.error.generate", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanGenerate => !IsBusy && !string.IsNullOrWhiteSpace(Topic);

    partial void OnTopicChanged(string value) => GenerateCommand.NotifyCanExecuteChanged();

    partial void OnIsBusyChanged(bool value)
    {
        GenerateCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Stop()
    {
        _activeCts?.Cancel();
        StatusText = Texts.Get("ppt.status.cancelled");
    }

    private void ShowResult(PptGenerationResult result)
    {
        _lastResult = result;
        UpdateResultSummary(result);

        PreviewSlides.Clear();
        for (var i = 0; i < result.Outline.Slides.Count; i++)
        {
            var slide = result.Outline.Slides[i];
            var bullets = slide.Bullets.Count == 0
                ? ""
                : string.Join(Environment.NewLine, slide.Bullets.Select(b => "• " + b));
            PreviewSlides.Add(new PptPreviewSlideViewModel(
                (i + 1).ToString("00", CultureInfo.InvariantCulture), slide.Title, bullets));
        }

        var file = new FileInfo(result.FilePath);
        GeneratedFile = new PptFileItemViewModel(
            result.FilePath,
            file.Name,
            file.Exists ? FormatMeta(file) : "");
    }

    private void UpdateResultSummary(PptGenerationResult result)
    {
        ResultSummary = result.Outline.Sources.Count > 0
            ? Texts.Format("ppt.result.summary", result.ContentSlides, result.TotalSlides, result.Outline.Sources.Count)
            : Texts.Format("ppt.result.summaryNoSources", result.ContentSlides, result.TotalSlides);
    }

    private static string StageText(PptGenerationStage stage) => stage switch
    {
        PptGenerationStage.Retrieving => Texts.Get("ppt.progress.retrieving"),
        PptGenerationStage.Generating => Texts.Get("ppt.progress.generating"),
        PptGenerationStage.Parsing => Texts.Get("ppt.progress.parsing"),
        PptGenerationStage.Rendering => Texts.Get("ppt.progress.rendering"),
        _ => ""
    };

    [RelayCommand]
    private void RefreshHistory()
    {
        var items = new List<PptFileItemViewModel>();
        try
        {
            var dir = OutputDirectory;
            if (Directory.Exists(dir))
            {
                foreach (var file in new DirectoryInfo(dir)
                             .EnumerateFiles("*.pptx")
                             .OrderByDescending(f => f.LastWriteTimeUtc)
                             .Take(20))
                {
                    items.Add(new PptFileItemViewModel(file.FullName, file.Name, FormatMeta(file)));
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", "读取最近生成列表失败", ex);
        }

        void Apply()
        {
            History.Clear();
            foreach (var item in items)
                History.Add(item);
            HasHistory = History.Count > 0;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    private static string FormatMeta(FileInfo file)
    {
        var size = file.Length >= 1024 * 1024
            ? (file.Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : (file.Length / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return $"{file.LastWriteTime:yyyy-MM-dd HH:mm} · {size}";
    }

    [RelayCommand]
    private void OpenFile(PptFileItemViewModel? item)
    {
        var path = item?.FullPath ?? GeneratedFile?.FullPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path))
        {
            StatusText = Texts.Format("ppt.error.open", Path.GetFileName(path));
            RefreshHistory();
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", ex.Message, ex);
            StatusText = Texts.Format("ppt.error.open", ex.Message);
        }
    }

    [RelayCommand]
    private void OpenFolder(PptFileItemViewModel? item)
    {
        var path = item?.FullPath ?? GeneratedFile?.FullPath;
        try
        {
            if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                var dir = string.IsNullOrWhiteSpace(path)
                    ? OutputDirectory
                    : Path.GetDirectoryName(path) ?? OutputDirectory;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", ex.Message, ex);
            StatusText = Texts.Format("ppt.error.open", ex.Message);
        }
    }

    [RelayCommand]
    private void OpenOutputFolder() => OpenFolder(null);

    private static IBrush CreateBrush(string hex)
        => new SolidColorBrush(Color.Parse(hex));

    private sealed class UiProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public UiProgress(Action<T> report) => _report = report;

        public void Report(T value)
        {
            if (Dispatcher.UIThread.CheckAccess())
                _report(value);
            else
                Dispatcher.UIThread.Post(() => _report(value));
        }
    }
}

public sealed record PptSlideCountChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record PptThemeChoice(string Id, string Name, IBrush Primary, IBrush Accent, IBrush Surface)
{
    public override string ToString() => Name;
}

public sealed record PptLanguageChoice(string Code, string Label)
{
    public override string ToString() => Label;
}

public sealed record PptEngineChoice(EngineKind Kind, string Label)
{
    public override string ToString() => Label;
}

public sealed record PptKnowledgeSourceChoice(Guid? KnowledgeBaseId, bool UseKnowledgeBase, string Name)
{
    public override string ToString() => Name;
}

public sealed record PptPreviewSlideViewModel(string Index, string Title, string BulletsText);

public sealed record PptFileItemViewModel(string FullPath, string FileName, string MetaText)
{
    public override string ToString() => FileName;
}
