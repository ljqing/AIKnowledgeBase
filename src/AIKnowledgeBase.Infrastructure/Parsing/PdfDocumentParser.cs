namespace AIKnowledgeBase.Infrastructure.Parsing;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Rendering.Skia;

/// <summary>
/// PDF 解析：优先提取文本层（每页一个 SourceBlock，Location 记录页码），
/// 文本层缺失或不可用时回退到渲染位图 + OCR。
///
/// 两遍扫描：
/// 1) 先按版面把每页解成「行」（按基线聚类），收集页首/页尾各行用于识别跨页页眉页脚；
/// 2) 再逐页清洗、剔除噪声、判定可用性，决定保留、走 OCR 还是跳过。
///
/// 正文用行重建而不是 PdfPig 的 <c>page.Text</c>：内容流顺序会把题号插进句子中间
/// （"1 位置与方向…2"），按行自上而下重排后才是人能读的顺序。
/// </summary>
internal static class PdfDocumentParser
{
    /// <summary>页数上限：扫描件 OCR 耗时高，避免超大文件卡死索引。0 表示不限制。</summary>
    private const int MaxOcrPages = 50;

    /// <summary>渲染缩放系数：2.0 约等于 144 DPI，兼顾 OCR 准确率与内存。</summary>
    private const float RenderScale = 2.0f;

    /// <summary>同一行的基线容差（pt）。行距通常 ≥12pt，4pt 内还会把上标数字并进本行。</summary>
    private const double LineTolerance = 4.0;

    /// <summary>页眉页脚判定取页首/页尾各几行。</summary>
    private const int EdgeLineCount = 2;

    /// <summary>跨页重复行的判定阈值：至少出现 3 页，且覆盖 30% 页数。</summary>
    private const double BoilerplatePageRatio = 0.3;

    /// <summary>参与页眉页脚统计的行长度上限，正文长行不参与。</summary>
    private const int BoilerplateMaxLineLength = 40;

    /// <summary>印刷页码与物理页号的最大偏移：教材常见「PDF 第 60 页 = 书上第 55 页」。</summary>
    private const int FolioTolerance = 20;

    /// <summary>页脚残行长度上限：只有足够短的末行才按“行尾页码”处理。</summary>
    private const int FooterLineMaxLength = 40;

    private static readonly Regex NumberOnlyLine = new(@"^[\d\s\.．、,，·\-—–]+$", RegexOptions.Compiled);

    // 1~2 个纯汉字的小行：竖排标题（"第一单元"）被逐字拆开时的特征，行序重建对这类版面不可靠
    private static readonly Regex CjkShortLine = new(@"^[\u4E00-\u9FFF]{1,2}$", RegexOptions.Compiled);

    /// <summary>行尾孤立页码：前面是汉字/句读/空白（排除算式与数字），后面就是行尾。</summary>
    private static readonly Regex TrailingFolio = new(
        "(?<=[\\u4E00-\\u9FFF。！？；，、）】”\"'’\\s])(\\d{1,3})$", RegexOptions.Compiled);

    /// <summary>算式或“答案/解”类末行不当作页脚，避免把正文里的结果数字当页码删掉。</summary>
    private static readonly Regex ArithmeticLike = new(
        @"[=＝×÷+\-<>＜＞]|(?:答案|答[：:]|解[：:])", RegexOptions.Compiled);

    public static async Task<(string, IReadOnlyList<SourceBlock>)> ParseAsync(
        string path, IOcrService? ocr, IAppLogger? logger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var log = logger ?? NullAppLogger.Instance;

        // 渲染需要 Skia 页面工厂；仅在 OCR 可用时启用
        var needRender = ocr?.IsAvailable == true;
        using var document = PdfDocument.Open(path);
        if (needRender)
            document.AddSkiaPageFactory();

        var pages = new List<PageSource>(document.NumberOfPages);
        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            pages.Add(ReadPage(page, log));
        }

        var boilerplate = DetectBoilerplate(pages);
        if (boilerplate.Count > 0)
            log.Info("Parsing", Texts.Format("log.pdf.boilerplateDetected", boilerplate.Count, pages.Count));

        var blocks = new List<SourceBlock>();
        var seenTexts = new HashSet<string>(StringComparer.Ordinal);
        var ocrPageCount = 0;

        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();

            var cleaned = CleanPageText(page.Text, page.Number, boilerplate);
            var usedOcr = false;

            // 文本层为空或只是乱码：交给 OCR，而不是把噪声当正文入库
            if (!TextNormalizer.IsUsableText(cleaned, out _))
            {
                if (needRender && ocrPageCount < MaxOcrPages)
                {
                    ocrPageCount++;
                    var ocrText = await OcrPageAsync(document, page.Number, ocr!, ct);
                    if (TextNormalizer.IsUsableText(ocrText, out _) &&
                        TextNormalizer.MeaningfulChars(ocrText) > TextNormalizer.MeaningfulChars(cleaned))
                    {
                        cleaned = TextNormalizer.Normalize(ocrText);
                        usedOcr = true;
                        log.Info("Parsing", Texts.Format("log.pdf.ocrFallback", page.Number,
                            TextNormalizer.MeaningfulChars(cleaned)));
                    }
                }
                // OCR 不可用、失败或没有识别出更多内容：跳过该页，伪文本不进入索引
                if (!usedOcr)
                {
                    log.Warn("Parsing", Texts.Format("log.pdf.pageSkipped", page.Number));
                    continue;
                }
            }

            // 封面/版权页：噪声多、无正文，入库只会污染检索
            if (!usedOcr && TextNormalizer.LooksLikeMetadata(cleaned))
            {
                log.Info("Parsing", Texts.Format("log.pdf.metadataPageSkipped", page.Number));
                continue;
            }

            // 目录页：点线与页码密布，检索命中只会返回「第几课在第几页」这种错位片段
            if (!usedOcr && TextNormalizer.LooksLikeTableOfContents(cleaned, page.Number))
            {
                log.Info("Parsing", Texts.Format("log.pdf.tocPageSkipped", page.Number));
                continue;
            }

            // 同一本书的正反面封面文本完全相同，重复内容只保留第一份
            if (!seenTexts.Add(cleaned))
            {
                log.Info("Parsing", Texts.Format("log.pdf.duplicatePageSkipped", page.Number));
                continue;
            }

            blocks.Add(new SourceBlock
            {
                Text = cleaned,
                Location = usedOcr
                    ? Texts.Format("pdfdocument.0274", page.Number)
                    : Texts.Format("pdfdocument.0270", page.Number)
            });
        }

        if (blocks.Count == 0)
            throw new InvalidOperationException(Texts.Get("pdfdocument.0275"));

        log.Info("Parsing", Texts.Format("log.pdf.parsed", blocks.Count, pages.Count,
            pages.Count - blocks.Count));

        return (string.Join("\n\n", blocks.Select(b => b.Text)), blocks);
    }

    /// <summary>
    /// 单页解成「行」：按基线聚类 → 自上而下 → 行内自左向右。
    /// 纯数字行（题号）并入下一行；页首/页尾与物理页号接近的数字行视为页码丢弃。
    /// </summary>
    private static PageSource ReadPage(Page page, IAppLogger log)
    {
        var original = page.Text ?? string.Empty;
        List<string> lines;
        try
        {
            lines = BuildLines(page);
        }
        catch (Exception ex)
        {
            // 版面分析失败不影响正文：退回内容流文本
            log.Debug("Parsing", Texts.Format("log.pdf.layoutFallback", page.Number, ex.Message));
            return new PageSource(page.Number, original, Array.Empty<string>());
        }

        var rebuilt = lines.Count > 0 ? string.Join("\n", lines) : original;

        // 两种情况退回内容流顺序：
        // 1) 行重建后字量大跌——取词失败，宁乱勿丢；
        // 2) 出现大量一两个字的小行——竖排标题（"第一单元" 逐字竖排）、侧边注音之类，
        //    按 Y 排序会把它们插进正文中间，反而不如原始内容流顺序。
        var shortLines = lines.Count(l => CjkShortLine.IsMatch(l));
        var lostTooMuch = TextNormalizer.MeaningfulChars(original) > 0 &&
                          TextNormalizer.MeaningfulChars(rebuilt) < TextNormalizer.MeaningfulChars(original) * 0.6;
        if (lostTooMuch || shortLines >= 3)
        {
            rebuilt = original;
            lines = original.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        }

        var edge = lines.Count <= EdgeLineCount * 2
            ? lines
            : lines.Take(EdgeLineCount).Concat(lines.Skip(lines.Count - EdgeLineCount)).ToList();

        return new PageSource(page.Number, rebuilt, edge);
    }

    private static List<string> BuildLines(Page page)
    {
        var buckets = new List<(double Y, List<Word> Words)>();
        foreach (var word in page.GetWords())
        {
            var bottom = word.BoundingBox.Bottom;
            var index = buckets.FindIndex(b => Math.Abs(b.Y - bottom) <= LineTolerance);
            if (index >= 0) buckets[index].Words.Add(word);
            else buckets.Add((bottom, new List<Word> { word }));
        }

        var rawLines = buckets
            .OrderByDescending(b => b.Y)
            .Select(b => JoinLine(b.Words))
            .Where(l => l.Length > 0)
            .ToList();

        // 页首/页尾的孤立数字＝页码（印刷页码可能比物理页号小几页），先丢掉
        if (rawLines.Count > 0 && IsFolioLine(rawLines[0], page.Number)) rawLines.RemoveAt(0);
        if (rawLines.Count > 0 && IsFolioLine(rawLines[^1], page.Number)) rawLines.RemoveAt(rawLines.Count - 1);

        // 其余的纯数字行是题号，并到下一行，别让它单独成段
        var merged = new List<string>(rawLines.Count);
        for (var i = 0; i < rawLines.Count; i++)
        {
            if (NumberOnlyLine.IsMatch(rawLines[i]) && i + 1 < rawLines.Count &&
                !NumberOnlyLine.IsMatch(rawLines[i + 1]))
            {
                merged.Add(rawLines[i] + " " + rawLines[i + 1]);
                i++;
                continue;
            }
            merged.Add(rawLines[i]);
        }

        return merged;
    }

    /// <summary>
    /// 行内取词按空格拼接再清洗：英文/数字保持词间空格，汉字之间的伪空格由 Normalize 去掉。
    /// 直接 Concat 会把英文整行粘成一个词，词典与检索都匹配不上。
    /// </summary>
    private static string JoinLine(IEnumerable<Word> words)
        => TextNormalizer.Normalize(string.Join(" ",
            words.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)));

    private static bool IsFolioLine(string line, int pageNumber)
    {
        if (!NumberOnlyLine.IsMatch(line)) return false;
        var digits = new string(line.Where(char.IsDigit).ToArray());
        if (digits.Length == 0 || digits.Length > 3) return false;
        return int.TryParse(digits, out var value) && Math.Abs(value - pageNumber) <= FolioTolerance;
    }

    /// <summary>按页清洗：去页眉页脚、去页码、统一空白。</summary>
    private static string CleanPageText(
        string rawText, int pageNumber, IReadOnlyList<string?> boilerplate)
    {
        var text = rawText;
        foreach (var line in boilerplate)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 3) continue;
            if (text.Contains(line, StringComparison.Ordinal))
                text = text.Replace(line, " ", StringComparison.Ordinal);
        }

        text = StripPageNumber(text, pageNumber);
        return TextNormalizer.Normalize(text);
    }

    /// <summary>
    /// 剔页码：既处理 "第 N 页"、"- N -" 这类带装饰的写法，也处理印在页尾、
    /// 与物理页号相差几页的孤立数字（教材 PDF 常见偏移）。
    /// 不对正文做裸数字的 StartsWith/EndsWith——"100以内…" 这类正文会被截断。
    /// </summary>
    private static string StripPageNumber(string text, int pageNumber)
    {
        var number = pageNumber.ToString(CultureInfo.InvariantCulture);
        var trimmed = text.Trim();

        foreach (var pattern in new[]
                 {
                     Texts.Format("pdfdocument.0272", number),
                     "- " + number + " -",
                     "— " + number + " —"
                 })
        {
            if (trimmed.Length <= pattern.Length) continue;
            if (trimmed.StartsWith(pattern, StringComparison.Ordinal))
                trimmed = trimmed[pattern.Length..].Trim();
            else if (trimmed.EndsWith(pattern, StringComparison.Ordinal))
                trimmed = trimmed[..^pattern.Length].Trim();
        }

        // 页脚的"统编版"标记常和页码连在一起（"…第五单元 63统编版"），
        // 先摘掉标记，后面才能认出被粘住的页码
        var lastLineStart = trimmed.LastIndexOf('\n') + 1;
        var lastLine = trimmed[lastLineStart..];
        if (lastLine.EndsWith("统编版", StringComparison.Ordinal))
            lastLine = lastLine[..^3].TrimEnd();

        // 印刷页码与物理页号不一致：只认页尾短行、前面是汉字（不含拉丁词/算式/答案）的孤立数字
        if (lastLine.Length <= FooterLineMaxLength && !ArithmeticLike.IsMatch(lastLine))
        {
            var match = TrailingFolio.Match(lastLine);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var folio) &&
                Math.Abs(folio - pageNumber) <= FolioTolerance)
            {
                var prefix = lastLine[..match.Index];
                var hasCjk = prefix.Any(c => c is >= '\u4E00' and <= '\u9FFF');
                var hasLatin = prefix.Any(char.IsAsciiLetter);
                if (hasCjk && !hasLatin)
                {
                    lastLine = prefix.TrimEnd();
                    trimmed = (trimmed[..lastLineStart] + lastLine).Trim();
                }
            }
        }

        return trimmed;
    }

    /// <summary>
    /// 识别跨页重复的页眉/页脚：只统计页首页尾各两行的短行，
    /// 归一化数字后出现页数超过阈值即判定为模板行。返回需要剔除的原始行文本。
    /// </summary>
    private static IReadOnlyList<string?> DetectBoilerplate(IReadOnlyList<PageSource> pages)
    {
        if (pages.Count < 3) return Array.Empty<string>();

        var stats = new Dictionary<string, (HashSet<int> Pages, HashSet<string> Originals)>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            foreach (var line in page.EdgeLines)
            {
                var trimmed = line?.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.Length > BoilerplateMaxLineLength) continue;

                var key = NormalizeLineKey(trimmed);
                // 纯数字/符号行（页码、装饰符）不参与统计：把它们当模板行会在正文里
                // 全局删掉 "2022"、"12" 这类数字，破坏年份与题号
                if (key.Length < 4) continue;
                if (key.Count(char.IsLetter) < 2) continue;

                if (!stats.TryGetValue(key, out var entry))
                    entry = (new HashSet<int>(), new HashSet<string>(StringComparer.Ordinal));
                entry.Pages.Add(page.Number);
                entry.Originals.Add(trimmed);
                stats[key] = entry;
            }
        }

        var threshold = Math.Max(3, (int)Math.Ceiling(pages.Count * BoilerplatePageRatio));
        var result = new List<string?>();
        foreach (var entry in stats.Values)
        {
            if (entry.Pages.Count < threshold) continue;
            result.AddRange(entry.Originals);
        }
        return result;
    }

    /// <summary>行归一化：去空白、小写、数字统一成 #，让 "第 12 页" 与 "第 13 页" 归为一行。</summary>
    private static string NormalizeLineKey(string line)
    {
        var sb = new StringBuilder(line.Length);
        foreach (var c in line)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(char.IsDigit(c) ? '#' : char.ToLowerInvariant(c));
        }
        return sb.ToString();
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

    private sealed record PageSource(int Number, string Text, IReadOnlyList<string> EdgeLines);
}