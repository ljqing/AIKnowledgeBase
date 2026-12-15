namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.OCR;
using AIKnowledgeBase.Infrastructure.Parsing;
using Xunit;

public class OcrTests
{
    #region 假引擎：验证分发与降级逻辑（不依赖原生库）

    private sealed class FakeOcrService : IOcrService
    {
        public bool IsAvailable { get; set; } = true;
        public string EngineName => "Fake OCR";
        public string TextToReturn { get; set; } = "识别出的文字";
        public int CallCount { get; private set; }
        public byte[]? LastImage { get; private set; }

        public Task<string> RecognizeAsync(byte[] imageBytes, CancellationToken ct)
        {
            CallCount++;
            LastImage = imageBytes;
            return Task.FromResult(IsAvailable ? TextToReturn : string.Empty);
        }
    }

    [Fact]
    public void CompositeParser_SupportsImageExtensions()
    {
        var parser = new CompositeDocumentParser(new FakeOcrService());
        Assert.True(parser.CanParse(".png"));
        Assert.True(parser.CanParse(".JPG"));
        Assert.True(parser.CanParse("tiff"));
        Assert.True(parser.CanParse(".webp"));
        Assert.True(parser.CanParse(".pdf")); // 原有格式不受影响
    }

    [Fact]
    public async Task CompositeParser_Image_UsesOcrAndRecordsLocation()
    {
        var fake = new FakeOcrService { TextToReturn = "人工智能导论" };
        var parser = new CompositeDocumentParser(fake);
        var path = Path.Combine(Path.GetTempPath(), $"ocr_{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4 });
        try
        {
            var result = await parser.ParseAsync(path, CancellationToken.None);

            Assert.Equal(1, fake.CallCount);
            Assert.Equal("人工智能导论", result.FullText);
            Assert.Single(result.Blocks);
            Assert.Equal("图片 OCR", result.Blocks[0].Location);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, fake.LastImage);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CompositeParser_Image_WhenOcrUnavailable_FailsWithClearMessage()
    {
        // 行为契约：OCR 不可用时直接失败，不再写入占位文本。
        // 占位文本一旦入库就会变成可检索、可引用的"内容"，比索引失败更有害。
        var fake = new FakeOcrService { IsAvailable = false };
        var parser = new CompositeDocumentParser(fake);
        var path = Path.Combine(Path.GetTempPath(), $"ocr_{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(path, new byte[] { 1 });
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => parser.ParseAsync(path, CancellationToken.None));

            Assert.Equal(0, fake.CallCount);
            Assert.Contains("OCR", ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    #endregion

    #region Tesseract 可用性检测（不依赖真实语言包内容）

    [Fact]
    public void TesseractOcrService_WhenLanguagePackMissing_IsNotAvailable()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), $"tessdata_missing_{Guid.NewGuid():N}");
        using var service = new TesseractOcrService(missingDir, "chi_sim");

        Assert.False(service.IsAvailable);
        Assert.Contains("语言包缺失", service.InitializationError);
    }

    [Fact]
    public async Task TesseractOcrService_WhenUnavailable_ReturnsEmpty()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), $"tessdata_missing_{Guid.NewGuid():N}");
        using var service = new TesseractOcrService(missingDir, "chi_sim");

        var result = await service.RecognizeAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
        Assert.Equal(string.Empty, result);
    }

    #endregion

    #region 真实 OCR（如果环境具备原生库 + 语言包则验证，否则跳过）

    [Fact]
    public async Task TesseractOcrService_RealChineseImage_WhenReady_RecognizesText()
    {
        // 语言包位置：源码树下的 Assets/tessdata（测试从仓库根目录运行）
        var tessdata = FindRepoTessdata();
        if (tessdata is null || !File.Exists(Path.Combine(tessdata, "chi_sim.traineddata")))
            return; // 环境未分发语言包，跳过（不失败）

        using var service = new TesseractOcrService(tessdata, "chi_sim");
        if (!service.IsAvailable)
            return; // 原生库不支持当前平台（如 loongarch64 未装系统 tesseract），优雅跳过

        // 使用真实中文字体渲染的测试图（SkiaSharp 默认字体无中文字形，不能用于验证）
        var samplePath = Path.Combine(AppContext.BaseDirectory, "testdata", "ocr-chinese.png");
        if (!File.Exists(samplePath))
            return;
        var png = await File.ReadAllBytesAsync(samplePath);
        var text = await service.RecognizeAsync(png, CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains("人工智能", text);
    }

    [Fact]
    public async Task CompositeParser_ScannedPdf_WhenReady_FallsBackToOcr()
    {
        var tessdata = FindRepoTessdata();
        if (tessdata is null || !File.Exists(Path.Combine(tessdata, "chi_sim.traineddata")))
            return;

        using var service = new TesseractOcrService(tessdata, "chi_sim");
        if (!service.IsAvailable)
            return;

        var pdfPath = Path.Combine(AppContext.BaseDirectory, "testdata", "scanned-chinese.pdf");
        if (!File.Exists(pdfPath))
            return;

        var parser = new CompositeDocumentParser(service);
        var result = await parser.ParseAsync(pdfPath, CancellationToken.None);

        Assert.NotEmpty(result.Blocks);
        Assert.Contains("OCR", result.Blocks[0].Location); // 标注来源为 OCR
        Assert.Contains("第 1 页", result.Blocks[0].Location);
        Assert.False(string.IsNullOrWhiteSpace(result.FullText));
        Assert.Contains("扫描件", result.FullText);
    }

    private static string? FindRepoTessdata()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "AIKnowledgeBase.App", "Assets", "tessdata");
            if (Directory.Exists(candidate)) return candidate;
            var candidate2 = Path.Combine(dir.FullName, "tessdata");
            if (File.Exists(Path.Combine(candidate2, "chi_sim.traineddata"))) return candidate2;
            dir = dir.Parent;
        }
        return null;
    }

    #endregion
}
