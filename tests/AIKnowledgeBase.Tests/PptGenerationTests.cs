namespace AIKnowledgeBase.Tests;

using System.Runtime.CompilerServices;
using System.Text;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Ppt;
using AIKnowledgeBase.Infrastructure.Tools;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Xunit;

/// <summary>PPT 大纲解析、OpenXML 排版、生成编排与 Agent 工具的回归测试。</summary>
public class PptGenerationTests
{
    private const string SampleJson = """
        {
          "title": "2026 新能源汽车趋势",
          "subtitle": "市场机会与行动建议",
          "slides": [
            {
              "title": "市场概览",
              "bullets": ["全球销量持续增长", "**智能化**成为核心卖点", "价格竞争加剧"]
            },
            {
              "title": "关键机会",
              "bullets": ["补能网络下沉", "软件订阅服务", "海外市场拓展"]
            }
          ]
        }
        """;

    [Fact]
    public void PptxBuilder_CreatesValidPresentationWithAllSections()
    {
        using var temp = new TempDir();
        var outline = new PptOutline
        {
            Title = "2026 新能源汽车趋势",
            Subtitle = "市场机会与行动建议",
            Theme = PptThemes.Business,
            Language = Texts.DefaultCulture,
            Sources = new[] { "行业报告.pdf", "销量数据.xlsx" },
            Slides = new[]
            {
                new PptSlide { Title = "市场概览", Bullets = new[] { "全球销量持续增长", "智能化成为核心卖点" } },
                new PptSlide { Title = "关键机会", Bullets = new[] { "补能网络下沉", "海外市场拓展" } },
                new PptSlide { Title = "行动建议", Bullets = new[] { "聚焦核心技术", "完善服务网络" } }
            }
        };
        var path = Path.Combine(temp.Path, "deck.pptx");

        var slides = PptxBuilder.Create(outline, path);

        // 封面 + 目录 + 3 页正文 + 参考资料 + 结束页
        Assert.Equal(7, slides);
        Assert.True(File.Exists(path));

        using var document = PresentationDocument.Open(path, false);
        Assert.Equal(7, document.PresentationPart!.Presentation.SlideIdList!.Elements().Count());
        var validationErrors = new OpenXmlValidator().Validate(document).ToList();
        Assert.True(validationErrors.Count == 0,
            string.Join(Environment.NewLine, validationErrors.Select(e => $"{e.Path?.XPath}: {e.Description}")));

        var allText = ExtractAllText(document);
        Assert.Contains("2026 新能源汽车趋势", allText);
        Assert.Contains("市场机会与行动建议", allText);
        Assert.Contains("目录", allText);
        Assert.Contains("市场概览", allText);
        Assert.Contains("行动建议", allText);
        Assert.Contains("参考资料", allText);
        Assert.Contains("行业报告.pdf", allText);
        Assert.Contains("谢谢聆听", allText);

        var themeXml = document.PresentationPart.SlideMasterParts.First().ThemePart!.Theme!.OuterXml;
        Assert.Contains("0F2B46", themeXml);
        Assert.Contains("2E7BE6", themeXml);
        var size = document.PresentationPart.Presentation.SlideSize!;
        Assert.Equal(12192000, size.Cx!.Value);
        Assert.Equal(6858000, size.Cy!.Value);
    }

    [Fact]
    public void PptxBuilder_EnglishOutline_UsesEnglishChromeLabelsAndTheme()
    {
        using var temp = new TempDir();
        var outline = new PptOutline
        {
            Title = "AI Roadmap",
            Subtitle = "From pilot to production",
            Theme = PptThemes.Warm,
            Language = Texts.EnglishCulture,
            Slides = new[]
            {
                new PptSlide { Title = "Why now", Bullets = new[] { "Costs are falling", "Models are improving" } },
                new PptSlide { Title = "Next steps", Bullets = new[] { "Pick one workflow", "Measure quality" } }
            }
        };
        var path = Path.Combine(temp.Path, "english.pptx");

        var slides = PptxBuilder.Create(outline, path);

        Assert.Equal(5, slides);
        using var document = PresentationDocument.Open(path, false);
        var allText = ExtractAllText(document);
        Assert.Contains("Agenda", allText);
        Assert.Contains("Thank You", allText);
        Assert.Contains("Questions & Discussion", allText);
        Assert.Contains("AI-assisted presentation", allText);
        Assert.DoesNotContain("谢谢聆听", allText);
        Assert.Empty(new OpenXmlValidator().Validate(document));
    }

    [Fact]
    public void Parse_ExtractsJsonFromFencesAndPreamble()
    {
        var raw = "好的，以下是大纲：\n```json\n" + SampleJson + "\n```\n希望有帮助。";

        var outline = PptOutlineParser.Parse(raw, "兜底主题", maxSlides: 8);

        Assert.Equal("2026 新能源汽车趋势", outline.Title);
        Assert.Equal("市场机会与行动建议", outline.Subtitle);
        Assert.Equal(2, outline.Slides.Count);
        Assert.Equal("市场概览", outline.Slides[0].Title);
        Assert.Contains("智能化成为核心卖点", outline.Slides[0].Bullets);
        Assert.DoesNotContain(outline.Slides[0].Bullets, b => b.Contains("**"));
    }

    [Fact]
    public void Parse_ClampsSlidesAndBulletsToLimits()
    {
        var raw = """
            {
              "title": "长大纲",
              "slides": [
                {"title":"一","bullets":["a","b","c","d","e","f","g","h"]},
                {"title":"二","bullets":["a"]},
                {"title":"三","bullets":["a"]},
                {"title":"四","bullets":["a"]}
              ]
            }
            """;

        var outline = PptOutlineParser.Parse(raw, "兜底", maxSlides: 2);

        Assert.Equal(2, outline.Slides.Count);
        Assert.Equal(6, outline.Slides[0].Bullets.Count);
    }

    [Fact]
    public void Parse_FallsBackToMarkdownStructure()
    {
        var raw = """
            # 年度技术分享
            ## 架构演进
            - 单体到分层
            - **可观测性**补齐
            ## 下一步计划
            1. 引入自动化测试
            2. 建立发布流程
            """;

        var outline = PptOutlineParser.Parse(raw, "兜底主题", maxSlides: 8);

        Assert.Equal("年度技术分享", outline.Title);
        Assert.Equal(2, outline.Slides.Count);
        Assert.Equal("架构演进", outline.Slides[0].Title);
        Assert.Equal(new[] { "单体到分层", "可观测性补齐" }, outline.Slides[0].Bullets);
        Assert.Equal("下一步计划", outline.Slides[1].Title);
        Assert.Equal(new[] { "引入自动化测试", "建立发布流程" }, outline.Slides[1].Bullets);
    }

    [Fact]
    public void Parse_EmptyOrInvalid_Throws()
    {
        Assert.Throws<PptOutlineParseException>(() => PptOutlineParser.Parse("   ", "主题"));
        Assert.Throws<PptOutlineParseException>(() =>
            PptOutlineParser.Parse("not json at all", "主题", allowPlainTextFallback: false));
        Assert.Throws<PptOutlineParseException>(() =>
            PptOutlineParser.Parse("{\"title\":\"x\",\"slides\":[]}", "主题", allowPlainTextFallback: false));
    }

    [Fact]
    public async Task Service_GeneratesDeck_WithKnowledgeContextAndProgress()
    {
        using var temp = new TempDir();
        var retrieval = new FakeRetrieval
        {
            Results = new[]
            {
                new SearchResult
                {
                    Score = 0.9,
                    Chunk = new TextChunk
                    {
                        DocumentId = Guid.NewGuid(),
                        KnowledgeBaseId = Guid.NewGuid(),
                        Content = "2026 年新能源汽车销量预计增长 20%",
                        DocumentName = "行业报告.pdf"
                    }
                }
            }
        };
        var engine = new FakeEngine(SampleJson);
        var service = new PptGenerationService(retrieval, temp.Path);
        var stages = new List<PptGenerationStage>();
        var progress = new InlineProgress<PptGenerationStage>(stages.Add);

        var result = await service.GenerateAsync(new PptGenerateRequest
        {
            Topic = "2026 新能源汽车趋势",
            Requirements = "面向管理层",
            Theme = PptThemes.Warm,
            SlideCount = 5,
            Language = Texts.DefaultCulture,
            UseKnowledgeBase = true,
            KnowledgeBaseId = retrieval.Results[0].Chunk.KnowledgeBaseId
        }, engine, progress);

        Assert.True(File.Exists(result.FilePath));
        Assert.EndsWith(".pptx", result.FilePath);
        Assert.Equal("2026 新能源汽车趋势", result.Outline.Title);
        Assert.Equal(PptThemes.Warm, result.Outline.Theme);
        Assert.Equal(Texts.DefaultCulture, result.Outline.Language);
        Assert.Equal(new[] { "行业报告.pdf" }, result.Outline.Sources);
        Assert.Equal(2, result.ContentSlides);
        // 封面 + 目录 + 2 页正文 + 参考资料 + 结束页
        Assert.Equal(6, result.TotalSlides);
        Assert.Equal(1, retrieval.Calls);
        Assert.Contains("面向管理层", retrieval.LastQuestion);

        var request = Assert.Single(engine.Requests);
        Assert.Single(request.Context);
        Assert.NotNull(request.SystemPrompt);
        Assert.Contains("5 页正文", request.SystemPrompt);
        Assert.Contains("简体中文", request.SystemPrompt);
        Assert.Contains("2026 新能源汽车趋势", request.Question);
        Assert.Contains("面向管理层", request.Question);

        Assert.Equal(
            new[]
            {
                PptGenerationStage.Retrieving, PptGenerationStage.Generating,
                PptGenerationStage.Parsing, PptGenerationStage.Rendering
            },
            stages);
    }

    [Fact]
    public async Task Service_RetrievalFailure_ContinuesWithoutSources()
    {
        using var temp = new TempDir();
        var service = new PptGenerationService(new FakeRetrieval { Throw = true }, temp.Path);
        var engine = new FakeEngine(SampleJson);

        var result = await service.GenerateAsync(new PptGenerateRequest
        {
            Topic = "趋势/AI:报告",
            SlideCount = 6,
            Language = Texts.EnglishCulture,
            UseKnowledgeBase = true
        }, engine);

        Assert.True(File.Exists(result.FilePath));
        Assert.Empty(result.Outline.Sources);
        var fileName = Path.GetFileName(result.FilePath);
        Assert.DoesNotContain("/", fileName);
        Assert.DoesNotContain(":", fileName);
        var request = Assert.Single(engine.Requests);
        Assert.Empty(request.Context);
    }

    [Fact]
    public async Task Service_EmptyTopic_ThrowsLocalizedError()
    {
        using var temp = new TempDir();
        var service = new PptGenerationService(new FakeRetrieval(), temp.Path);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GenerateAsync(new PptGenerateRequest { Topic = "  " }, new FakeEngine(SampleJson)));
        Assert.Equal(Texts.Get("ppt.error.topicRequired"), ex.Message);
    }

    [Fact]
    public async Task PptTool_GeneratesDeckFromStructuredInput_AndRejectsPlainText()
    {
        using var temp = new TempDir();
        var tool = new PptTool(temp.Path);
        Assert.Equal("generate_ppt", tool.Name);
        Assert.False(tool.IsEnabled(new AgentRequest { Question = "q", History = Array.Empty<ChatMessage>(), Mode = AgentMode.Direct }));
        Assert.True(tool.IsEnabled(new AgentRequest { Question = "q", History = Array.Empty<ChatMessage>(), Mode = AgentMode.Direct, UsePpt = true }));

        var result = await tool.ExecuteAsync(SampleJson);
        Assert.False(result.Failed);
        Assert.Contains(".pptx", result.Observation);
        Assert.Single(Directory.GetFiles(temp.Path, "*.pptx"));

        var invalid = await tool.ExecuteAsync("帮我做一个 PPT");
        Assert.True(invalid.Failed);
        Assert.NotEmpty(invalid.Observation);
        Assert.Single(Directory.GetFiles(temp.Path, "*.pptx"));
    }

    private static string ExtractAllText(PresentationDocument document)
    {
        var builder = new StringBuilder();
        foreach (var slidePart in document.PresentationPart!.SlideParts)
        {
            foreach (var text in slidePart.Slide.Descendants<DocumentFormat.OpenXml.Drawing.Text>())
                builder.AppendLine(text.Text);
        }
        return builder.ToString();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "aikb-ppt-tests-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响断言结果
            }
        }
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;
        public InlineProgress(Action<T> report) => _report = report;
        public void Report(T value) => _report(value);
    }

    private sealed class FakeRetrieval : IRetrievalService
    {
        public IReadOnlyList<SearchResult> Results { get; init; } = Array.Empty<SearchResult>();
        public bool Throw { get; init; }
        public int Calls { get; private set; }
        public string LastQuestion { get; private set; } = "";

        public Task<IReadOnlyList<SearchResult>> RetrieveAsync(
            string question, RetrievalScope scope, CancellationToken ct)
        {
            Calls++;
            LastQuestion = question;
            if (Throw)
                throw new InvalidOperationException("vector store unavailable");
            return Task.FromResult(Results);
        }
    }

    private sealed class FakeEngine : IInferenceEngine
    {
        private readonly string _response;
        public List<ChatRequest> Requests { get; } = new();

        public FakeEngine(string response) => _response = response;

        public EngineKind Kind => EngineKind.Local;

        public async IAsyncEnumerable<string> GenerateAsync(
            ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(request);
            // 模拟流式分片，验证服务能正确拼接
            var half = _response.Length / 2;
            yield return _response[..half];
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return _response[half..];
        }
    }
}
