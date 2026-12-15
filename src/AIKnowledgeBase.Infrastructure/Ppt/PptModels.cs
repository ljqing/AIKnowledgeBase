namespace AIKnowledgeBase.Infrastructure.Ppt;

using AIKnowledgeBase.Core;

/// <summary>生成 PPT 的输入参数。</summary>
public sealed record PptGenerateRequest
{
    public required string Topic { get; init; }
    public string Requirements { get; init; } = "";
    public string Theme { get; init; } = PptThemes.Business;
    /// <summary>正文页数（不含封面、目录、参考资料与结束页）。</summary>
    public int SlideCount { get; init; } = 8;
    /// <summary>演示文稿语言：zh-CN / en-US。</summary>
    public string Language { get; init; } = Texts.DefaultCulture;
    public bool UseKnowledgeBase { get; init; }
    /// <summary>为空且 UseKnowledgeBase 为真时检索全部知识库。</summary>
    public Guid? KnowledgeBaseId { get; init; }
}

/// <summary>演示文稿大纲。封面、目录、结束页由排版引擎自动补齐。</summary>
public sealed record PptOutline
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Theme { get; init; } = PptThemes.Business;
    public string Language { get; init; } = Texts.DefaultCulture;
    public IReadOnlyList<PptSlide> Slides { get; init; } = Array.Empty<PptSlide>();
    public IReadOnlyList<string> Sources { get; init; } = Array.Empty<string>();
}

/// <summary>单页正文大纲。</summary>
public sealed record PptSlide
{
    public string Title { get; init; } = "";
    public IReadOnlyList<string> Bullets { get; init; } = Array.Empty<string>();
}

/// <summary>PPT 生成阶段，供界面映射本地化提示。</summary>
public enum PptGenerationStage
{
    Retrieving,
    Generating,
    Parsing,
    Rendering
}

/// <summary>一次 PPT 生成的产物。</summary>
public sealed record PptGenerationResult
{
    public required PptOutline Outline { get; init; }
    public required string FilePath { get; init; }
    /// <summary>最终 .pptx 文件中的全部幻灯片页数。</summary>
    public required int TotalSlides { get; init; }
    public int ContentSlides => Outline.Slides.Count;
}
