namespace AIKnowledgeBase.Infrastructure.Ppt;

using System.Globalization;
using System.Text;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// PPT 生成编排：可选检索知识库 → 调用推理引擎生成 JSON 大纲 → 解析 → OpenXML 排版写文件。
/// 检索失败不会阻断生成，按无资料继续；取消与引擎错误原样上抛给界面处理。
/// </summary>
public sealed class PptGenerationService
{
    private const int MaxContentSlides = 15;
    private const int MinContentSlides = 3;

    private readonly IRetrievalService _retrieval;
    private readonly IAppLogger _log;

    public string OutputDirectory { get; }

    public PptGenerationService(
        IRetrievalService retrieval, string outputDirectory, IAppLogger? logger = null)
    {
        _retrieval = retrieval;
        _log = logger ?? NullAppLogger.Instance;
        OutputDirectory = PptOutput.ResolveDirectory(outputDirectory);
    }

    public async Task<PptGenerationResult> GenerateAsync(
        PptGenerateRequest request,
        IInferenceEngine engine,
        IProgress<PptGenerationStage>? progress = null,
        CancellationToken ct = default)
    {
        var topic = request.Topic?.Trim() ?? "";
        if (topic.Length == 0)
            throw new InvalidOperationException(Texts.Get("ppt.error.topicRequired"));

        var language = PptOutput.NormalizeLanguage(request.Language);
        var slideCount = Math.Clamp(
            request.SlideCount <= 0 ? 8 : request.SlideCount, MinContentSlides, MaxContentSlides);
        var themeId = PptThemes.Resolve(request.Theme).Id;
        var requirements = request.Requirements?.Trim() ?? "";

        _log.Info("Ppt", Texts.Format("log.ppt.start", topic));
        try
        {
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<SearchResult> context = Array.Empty<SearchResult>();
            if (request.UseKnowledgeBase)
            {
                progress?.Report(PptGenerationStage.Retrieving);
                context = await RetrieveContextAsync(topic, requirements, request.KnowledgeBaseId, ct)
                    .ConfigureAwait(false);
            }

            progress?.Report(PptGenerationStage.Generating);
            var chatRequest = new ChatRequest
            {
                Question = RenderIn(language, "ppt.prompt.user",
                    ("topic", topic),
                    ("requirements", requirements.Length == 0
                        ? Texts.GetIn(language, "ppt.prompt.noRequirements")
                        : requirements)),
                History = Array.Empty<ChatMessage>(),
                Context = context,
                SystemPrompt = RenderIn(language, "ppt.prompt.system",
                    ("slideCount", slideCount.ToString(CultureInfo.InvariantCulture)),
                    ("languageInstruction", Texts.GetIn(language, "ppt.prompt.languageInstruction")))
            };

            var raw = new StringBuilder();
            await foreach (var token in engine.GenerateAsync(chatRequest, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                raw.Append(token);
            }
            ct.ThrowIfCancellationRequested();
            if (raw.Length == 0 || string.IsNullOrWhiteSpace(raw.ToString()))
                throw new InvalidOperationException(Texts.Get("ppt.error.emptyOutput"));

            progress?.Report(PptGenerationStage.Parsing);
            var parsed = PptOutlineParser.Parse(raw.ToString(), topic, slideCount);
            var sources = context
                .Select(r => r.Chunk.DocumentName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();
            var outline = parsed with
            {
                Title = string.IsNullOrWhiteSpace(parsed.Title) ? topic : parsed.Title,
                Theme = themeId,
                Language = language,
                Sources = sources
            };

            progress?.Report(PptGenerationStage.Rendering);
            ct.ThrowIfCancellationRequested();
            var fallbackName = Texts.GetIn(language, "ppt.deck.defaultFileName");
            var filePath = PptOutput.CreateUniquePath(OutputDirectory, outline.Title, fallbackName);
            var totalSlides = PptxBuilder.Create(outline, filePath);
            _log.Info("Ppt", Texts.Format("log.ppt.saved", filePath, totalSlides));
            return new PptGenerationResult
            {
                Outline = outline,
                FilePath = filePath,
                TotalSlides = totalSlides
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("Ppt", Texts.Get("log.ppt.failed"), ex);
            throw;
        }
    }

    private async Task<IReadOnlyList<SearchResult>> RetrieveContextAsync(
        string topic, string requirements, Guid? knowledgeBaseId, CancellationToken ct)
    {
        try
        {
            var query = requirements.Length == 0 ? topic : $"{topic} {requirements}";
            var scope = new RetrievalScope
            {
                KnowledgeBaseIds = knowledgeBaseId is { } id ? new[] { id } : Array.Empty<Guid>(),
                TopK = 6,
                EnableMqe = false,
                EnableHyde = false
            };
            var results = await _retrieval.RetrieveAsync(query, scope, ct).ConfigureAwait(false);
            return results ?? Array.Empty<SearchResult>();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("Ppt", Texts.Get("log.ppt.contextFailed"), ex);
            return Array.Empty<SearchResult>();
        }
    }

    private static string RenderIn(string language, string key, params (string Name, string Value)[] vars)
    {
        var template = Texts.GetIn(language, key);
        foreach (var (name, value) in vars)
            template = template.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return template;
    }
}
