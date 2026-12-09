namespace AIKnowledgeBase.Infrastructure.Parsing;

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using Markdig;
using AIKnowledgeBase.Core;

/// <summary>
/// 文档解析统一入口：按扩展名分发到对应解析器。
/// 支持 PDF / DOCX / Markdown / TXT / HTML，解析失败由上层索引服务隔离处理。
/// 来源位置（页码 / 标题路径）保留在 SourceBlock.Location，用于引用溯源。
/// </summary>
public sealed class CompositeDocumentParser : IDocumentParser
{
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".text", ".md", ".markdown", ".html", ".htm", ".pdf", ".docx",
        // 图片格式走 OCR（Tesseract/Leptonica 支持）
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp"
    };

    private static readonly MarkdownPipeline MarkdownPipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    private readonly IOcrService? _ocr;

    public CompositeDocumentParser(IOcrService? ocr = null)
    {
        _ocr = ocr;
    }

    public bool CanParse(string extension)
        => Supported.Contains(extension.StartsWith('.') ? extension : "." + extension.TrimStart('.'));

    public async Task<ParsedDocument> ParseAsync(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(filePath))
            throw new FileNotFoundException(Texts.Get("compositedocument.0262"), filePath);

        var ext = Path.GetExtension(filePath);
        var fileName = Path.GetFileName(filePath);

        var (fullText, blocks) = ext.ToLowerInvariant() switch
        {
            ".pdf" => await PdfDocumentParser.ParseAsync(filePath, _ocr, ct),
            ".docx" => await DocxDocumentParser.ParseAsync(filePath, ct),
            ".md" or ".markdown" => ParseMarkdown(await ReadAllTextAsync(filePath, ct)),
            ".html" or ".htm" => ParseHtml(await ReadAllTextAsync(filePath, ct)),
            _ when ImageExtensions.Contains(ext) => await ParseImageAsync(filePath, ct),
            _ => ParsePlainText(await ReadAllTextAsync(filePath, ct))
        };

        return new ParsedDocument
        {
            FileName = fileName,
            FullText = fullText,
            Blocks = blocks
        };
    }

    /// <summary>图片：整张图走 OCR，作为单一来源块（Location 标注"图片 OCR"）。</summary>
    private async Task<(string, IReadOnlyList<SourceBlock>)> ParseImageAsync(string path, CancellationToken ct)
    {
        if (_ocr?.IsAvailable != true)
        {
            var msg = Texts.Get("compositedocument.0263");
            return (msg, new List<SourceBlock> { new() { Text = msg, Location = Texts.Get("compositedocument.0264") } });
        }

        var bytes = await File.ReadAllBytesAsync(path, ct);
        var text = await _ocr.RecognizeAsync(bytes, ct);
        if (string.IsNullOrWhiteSpace(text))
            text = Texts.Get("compositedocument.0265");
        var blocks = new List<SourceBlock> { new() { Text = text, Location = Texts.Get("compositedocument.0266") } };
        return (text, blocks);
    }

    private static async Task<string> ReadAllTextAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>纯文本：按空行分段，Location 记录段落序号。</summary>
    private static (string, IReadOnlyList<SourceBlock>) ParsePlainText(string text)
    {
        var blocks = new List<SourceBlock>();
        var index = 0;
        foreach (var chunk in Regex.Split(text.Replace("\r\n", "\n"), @"\n\s*\n"))
        {
            var t = chunk.Trim();
            if (t.Length == 0) continue;
            index++;
            blocks.Add(new SourceBlock { Text = t, Location = Texts.Format("compositedocument.0267", index) });
        }
        return (string.Join("\n\n", blocks.Select(b => b.Text)), blocks);
    }

    /// <summary>
    /// Markdown：先按行扫描保留标题路径作为 Location，再给出清洗后的纯文本片段。
    /// </summary>
    private static (string, IReadOnlyList<SourceBlock>) ParseMarkdown(string markdown)
    {
        var blocks = new List<SourceBlock>();
        var headings = new Stack<(int Level, string Text)>();
        var paragraph = new StringBuilder();

        void Flush()
        {
            var text = paragraph.ToString().Trim();
            paragraph.Clear();
            if (text.Length == 0) return;
            text = MarkdownToPlainText(text);
            var location = string.Join(" › ", headings.Reverse().Select(h => h.Text));
            blocks.Add(new SourceBlock
            {
                Text = text,
                Location = string.IsNullOrEmpty(location) ? null : location
            });
        }

        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var headingMatch = Regex.Match(rawLine, @"^(#{1,6})\s+(.*)$");
            if (headingMatch.Success)
            {
                Flush();
                var level = headingMatch.Groups[1].Length;
                var title = headingMatch.Groups[2].Value.Trim();
                while (headings.Count > 0 && headings.Peek().Level >= level)
                    headings.Pop();
                headings.Push((level, title));
                continue;
            }

            if (string.IsNullOrWhiteSpace(rawLine))
            {
                Flush();
                continue;
            }

            var line = StripMarkdownInline(rawLine).Trim();
            if (line.Length == 0) continue;
            paragraph.Append(paragraph.Length == 0 ? "" : " ").Append(line);
        }
        Flush();

        return (string.Join("\n\n", blocks.Select(b => b.Text)), blocks);
    }

    /// <summary>用 Markdig 把 Markdown 片段渲染为 HTML 再剥离标签，规范化行内格式。</summary>
    private static string MarkdownToPlainText(string markdown)
    {
        var html = Markdown.ToHtml(markdown, MarkdownPipeline);
        var text = Regex.Replace(html, @"(?s)<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"[ \t]+", " ").Trim();
    }

    /// <summary>去除行内 Markdown 标记（加粗/斜体/代码/链接），保留可读文本。</summary>
    private static string StripMarkdownInline(string line)
    {
        var s = Regex.Replace(line, @"!?\[([^\]]*)\]\([^)]*\)", "$1"); // 链接/图片
        s = Regex.Replace(s, @"[*_`~]{1,3}", "");                       // 强调/代码/删除线
        s = Regex.Replace(s, @"<[^>]+>", "");                           // 行内 HTML
        return s;
    }

    /// <summary>HTML：借助 Markdig 的 HTML 块解析思路，直接剥离脚本/样式与标签。</summary>
    private static (string, IReadOnlyList<SourceBlock>) ParseHtml(string html)
    {
        var cleaned = Regex.Replace(html, @"(?is)<(script|style|noscript)\b.*?</\1>", " ");
        cleaned = Regex.Replace(cleaned, @"(?is)<br\s*/?>|</p>|</div>|</li>|</h[1-6]>", "\n");
        cleaned = Regex.Replace(cleaned, @"(?s)<[^>]+>", " ");
        cleaned = WebUtility.HtmlDecode(cleaned);
        cleaned = Regex.Replace(cleaned, @"[ \t]+", " ");
        cleaned = Regex.Replace(cleaned, @"\n\s*\n+", "\n\n").Trim();

        var blocks = new List<SourceBlock>();
        var index = 0;
        foreach (var part in cleaned.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = part.Trim();
            if (t.Length == 0) continue;
            index++;
            blocks.Add(new SourceBlock { Text = t, Location = Texts.Format("compositedocument.0268", index) });
        }
        return (string.Join("\n\n", blocks.Select(b => b.Text)), blocks);
    }
}
