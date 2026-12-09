namespace AIKnowledgeBase.Infrastructure.Parsing;

using AIKnowledgeBase.Core.Models;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using AIKnowledgeBase.Core;

/// <summary>
/// DOCX 文本解析：按段落提取（含表格单元格），保留标题样式路径作为 Location。
/// </summary>
internal static class DocxDocumentParser
{
    public static Task<(string, IReadOnlyList<SourceBlock>)> ParseAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var blocks = new List<SourceBlock>();

        using var document = WordprocessingDocument.Open(path, isEditable: false);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is not null)
        {
            foreach (var paragraph in body.Descendants<Paragraph>())
            {
                ct.ThrowIfCancellationRequested();
                var text = string.Concat(paragraph.Descendants<Text>().Select(t => t.Text)).Trim();
                if (text.Length == 0) continue;

                var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                var location = IsHeadingStyle(styleId) ? text : null;
                blocks.Add(new SourceBlock { Text = text, Location = location });
            }
        }

        return Task.FromResult<(string, IReadOnlyList<SourceBlock>)>(
            (string.Join("\n", blocks.Select(b => b.Text)), blocks));
    }

    /// <summary>识别 Word 内置标题样式（Heading1~9 或中文"标题 1"）。</summary>
    private static bool IsHeadingStyle(string? styleId)
    {
        if (string.IsNullOrWhiteSpace(styleId)) return false;
        return styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
            || styleId.StartsWith(Texts.Get("docxdocument.0269"), StringComparison.Ordinal);
    }
}
