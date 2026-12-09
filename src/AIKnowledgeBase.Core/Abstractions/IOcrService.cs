namespace AIKnowledgeBase.Core.Abstractions;

/// <summary>
/// OCR 抽象：把图片字节流识别为文字。默认实现为 Tesseract，预留 RapidOCR 等引擎插槽。
/// 引擎未就绪（原生库/语言包缺失）时 <see cref="IsAvailable"/> 为 false，上层应优雅降级而非报错。
/// </summary>
public interface IOcrService
{
    /// <summary>引擎当前是否可用（原生库与语言包就绪）。</summary>
    bool IsAvailable { get; }

    /// <summary>引擎标识，如 "Tesseract 5 (chi_sim)"，用于状态展示。</summary>
    string EngineName { get; }

    /// <summary>
    /// 识别图片字节流（PNG/JPEG/TIFF/BMP 等 Tesseract/Leptonica 支持的格式）。
    /// 无法识别时返回空字符串，由调用方决定是否降级。
    /// </summary>
    Task<string> RecognizeAsync(byte[] imageBytes, CancellationToken ct);
}
