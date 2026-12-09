namespace AIKnowledgeBase.Infrastructure.Parsing;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Rendering.Skia;
using AIKnowledgeBase.Core;

/// <summary>
/// PDF 解析：优先提取文本层（每页一个 SourceBlock，Location 记录页码）。
/// 无文本层的扫描页回退到渲染位图 + OCR，Location 标注"第 N 页（OCR）"以区分来源。
/// </summary>
internal static class PdfDocumentParser
{
    /// <summary>页数上限：扫描件 OCR 耗时高，避免超大文件卡死索引。0 表示不限制。</summary>
    private const int MaxOcrPages = 50;

    /// <summary>渲染缩放系数：2.0 约等于 144 DPI，兼顾 OCR 准确率与内存。</summary>
    private const float RenderScale = 2.0f;

    public static async Task<(string, IReadOnlyList<SourceBlock>)> ParseAsync(
        string path, IOcrService? ocr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var blocks = new List<SourceBlock>();
        var ocrPageCount = 0;

        // 渲染需要 Skia 页面工厂；仅在 OCR 可用时启用（默认解析选项即可）
        var needRender = ocr?.IsAvailable == true;
        using var document = PdfDocument.Open(path);
        if (needRender)
            document.AddSkiaPageFactory();

        foreach (Page page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var text = page.Text?.Trim() ?? string.Empty;
            if (text.Length > 0)
            {
                blocks.Add(new SourceBlock { Text = text, Location = Texts.Format("pdfdocument.0270", page.Number) });
                continue;
            }

            // 文本层为空 → 判定为扫描页，走 OCR 回退
            if (!needRender || ocrPageCount >= MaxOcrPages)
            {
                blocks.Add(new SourceBlock
                {
                    Text = Texts.Get("pdfdocument.0271"),
                    Location = Texts.Format("pdfdocument.0272", page.Number)
                });
                continue;
            }

            ocrPageCount++;
            var ocrText = await OcrPageAsync(document, page.Number, ocr!, ct);
            blocks.Add(new SourceBlock
            {
                Text = ocrText.Length > 0 ? ocrText : Texts.Get("pdfdocument.0273"),
                Location = Texts.Format("pdfdocument.0274", page.Number)
            });
        }

        return (string.Join("\n\n", blocks.Select(b => b.Text)), blocks);
    }

    private static async Task<string> OcrPageAsync(
        PdfDocument document, int pageNumber, IOcrService ocr, CancellationToken ct)
    {
        try
        {
            using var png = document.GetPageAsPng(pageNumber, RenderScale, 100);
            using var ms = new MemoryStream();
            await png.CopyToAsync(ms, ct);
            return await ocr.RecognizeAsync(ms.ToArray(), ct);
        }
        catch (Exception)
        {
            // 单页渲染/OCR 失败隔离：不影响其它页与整篇文档入库
            return string.Empty;
        }
    }
}
