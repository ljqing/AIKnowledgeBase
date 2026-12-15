namespace AIKnowledgeBase.Infrastructure.Tools;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Ppt;

/// <summary>
/// PPT 生成工具：模型把整理好的结构化大纲（标题 + 逐页要点）交给本工具，
/// 直接排版并保存为 .pptx 文件，返回文件路径。工具本身不调用模型。
/// </summary>
public sealed class PptTool : IAgentTool
{
    private const int MaxToolSlides = 20;
    private readonly string _outputDirectory;

    public PptTool(string? outputDirectory = null)
    {
        _outputDirectory = PptOutput.ResolveDirectory(outputDirectory);
    }

    public string Name => "generate_ppt";

    public string PromptLine(bool direct) => Texts.Get("ppt.tool.prompt");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.ppt"),
        ParametersJson = """
            {"type":"object","properties":{"title":{"type":"string","description":"Deck title"},"subtitle":{"type":"string","description":"One-line subtitle shown on the cover slide"},"theme":{"type":"string","enum":["business","minimal","warm"],"description":"Visual theme: business (navy blue), minimal (gray), warm (amber)"},"slides":{"type":"array","description":"Content slides in order","items":{"type":"object","properties":{"title":{"type":"string","description":"Slide title"},"bullets":{"type":"array","items":{"type":"string"},"description":"3-5 concise bullet points for this slide"}},"required":["title","bullets"]}}},"required":["title","slides"]}
            """
    };

    public string NormalizeArguments(string argumentsJson) => argumentsJson.Trim();

    public bool IsEnabled(AgentRequest request) => request.UsePpt;

    public string StatusText(string input)
    {
        var title = ToolArguments.ExtractText(input, "title", "topic", "主题");
        if (string.IsNullOrWhiteSpace(title) || title.StartsWith('{'))
            title = Texts.Get("ppt.tool.defaultTitle");
        title = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (title.Length > 28)
            title = title[..28] + "…";
        return Texts.Format("ppt.tool.status", title);
    }

    Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => ExecuteAsync(input, ct);

    public Task<ToolExecutionResult> ExecuteAsync(string input, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fallbackTitle = Texts.Get("ppt.tool.defaultTitle");
        if (!PptOutlineParser.TryParseStructured(input, fallbackTitle, MaxToolSlides, out var parsed, out var error))
            return Task.FromResult(new ToolExecutionResult { Observation = error, Failed = true });

        var language = PptOutput.DetectLanguage(parsed);
        var outline = parsed with
        {
            Title = string.IsNullOrWhiteSpace(parsed.Title) ? fallbackTitle : parsed.Title,
            Theme = PptThemes.Resolve(parsed.Theme).Id,
            Language = language,
            Sources = Array.Empty<string>()
        };

        var filePath = PptOutput.CreateUniquePath(
            _outputDirectory, outline.Title, Texts.GetIn(language, "ppt.deck.defaultFileName"));
        var totalSlides = PptxBuilder.Create(outline, filePath);
        var observation = string.Format(
            Texts.GetIn(language, "ppt.tool.done"), filePath, totalSlides);
        return Task.FromResult(new ToolExecutionResult { Observation = observation });
    }
}
