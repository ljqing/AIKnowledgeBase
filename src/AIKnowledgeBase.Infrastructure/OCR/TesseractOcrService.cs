namespace AIKnowledgeBase.Infrastructure.OCR;

using AIKnowledgeBase.Core.Abstractions;
using Tesseract;
using AIKnowledgeBase.Core;

/// <summary>
/// 基于 Tesseract 5 的 OCR 实现。
/// - NuGet 包自带 Windows x86/x64 原生 DLL，复制到输出目录即开箱可用；Linux 需系统安装 tesseract-ocr。
/// - 语言包（如 chi_sim.traineddata）由应用随包分发到 <c>tessdataDirectory</c>。
/// - 引擎延迟初始化：原生库/语言包缺失时 IsAvailable=false，不阻断应用启动。
/// </summary>
public sealed class TesseractOcrService : IOcrService, IDisposable
{
    private readonly string _tessdataDirectory;
    private readonly string _language;
    private readonly object _sync = new();
    private TesseractEngine? _engine;
    private bool? _available;
    private string? _initError;

    public TesseractOcrService(string tessdataDirectory, string language = "chi_sim")
    {
        _tessdataDirectory = tessdataDirectory;
        _language = string.IsNullOrWhiteSpace(language) ? "chi_sim" : language;
    }

    public string EngineName => $"Tesseract 5 ({_language})";

    public bool IsAvailable
    {
        get
        {
            EnsureEngine();
            return _available == true;
        }
    }

    /// <summary>初始化失败原因，供 UI/日志诊断（如语言包缺失、原生库不支持）。</summary>
    public string? InitializationError => _initError;

    public Task<string> RecognizeAsync(byte[] imageBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (imageBytes is null || imageBytes.Length == 0)
            return Task.FromResult(string.Empty);
        if (!IsAvailable || _engine is null)
            return Task.FromResult(string.Empty);

        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var pix = Pix.LoadFromMemory(imageBytes);
                using var page = _engine.Process(pix, PageSegMode.Auto);
                var text = page.GetText() ?? string.Empty;
                return Task.FromResult(Clean(text));
            }
            catch (Exception ex)
            {
                // 单张图片识别失败不应中断批量索引，记下错误并返回空串由上层降级
                _initError = Texts.Format("tesseractocr.0259", ex.Message);
                return Task.FromResult(string.Empty);
            }
        }
    }

    private void EnsureEngine()
    {
        if (_available.HasValue) return;
        lock (_sync)
        {
            if (_available.HasValue) return;
            try
            {
                // 实测 Tesseract 5.2 直接在传入目录下找 <lang>.traineddata（非 <dir>/tessdata）
                var trainedData = Path.Combine(_tessdataDirectory, _language + ".traineddata");
                if (!File.Exists(trainedData))
                {
                    _available = false;
                    _initError = Texts.Format("tesseractocr.0260", trainedData);
                    return;
                }

                _engine = new TesseractEngine(_tessdataDirectory, _language, EngineMode.LstmOnly);
                _available = true;
            }
            catch (Exception ex)
            {
                _available = false;
                _initError = Texts.Format("tesseractocr.0261", ex.Message);
            }
        }
    }

    /// <summary>清洗识别文本：去掉 Tesseract 的分辨率提示行与多余空白。</summary>
    private static string Clean(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Where(l => !l.StartsWith("Estimating resolution", StringComparison.OrdinalIgnoreCase))
            .Where(l => !l.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase))
            .Where(l => !l.StartsWith("Detected ", StringComparison.OrdinalIgnoreCase))
            .Where(l => !System.Text.RegularExpressions.Regex.IsMatch(l, @"^Estimating resolution as \d+$"));
        return string.Join("\n", lines);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }
}
