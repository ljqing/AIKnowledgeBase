namespace AIKnowledgeBase.Infrastructure.Ppt;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIKnowledgeBase.Core;

/// <summary>模型返回的大纲无法解析时抛出。</summary>
public sealed class PptOutlineParseException : Exception
{
    public PptOutlineParseException(string message) : base(message)
    {
    }
}

/// <summary>
/// 把模型返回的文本解析成演示大纲：优先读取 JSON（容忍代码块与前后说明），
/// 失败时退回 Markdown 标题/要点结构，尽量不让一次格式偏差毁掉整份 PPT。
/// </summary>
public static partial class PptOutlineParser
{
    public const int MaxSlides = 20;
    private const int MaxBulletsPerSlide = 6;
    private const int MaxTitleLength = 60;
    private const int MaxDeckTitleLength = 80;
    private const int MaxSubtitleLength = 120;
    private const int MaxBulletLength = 120;

    /// <summary>解析大纲。</summary>
    /// <param name="raw">模型原始输出。</param>
    /// <param name="fallbackTitle">大纲缺少标题时使用的主题。</param>
    /// <param name="maxSlides">最多保留的正文页数。</param>
    /// <param name="allowPlainTextFallback">
    /// 为 false 时只接受结构化 JSON（供 generate_ppt 工具校验输入使用）。
    /// </param>
    public static PptOutline Parse(
        string raw, string fallbackTitle, int maxSlides = 12, bool allowPlainTextFallback = true)
    {
        var fallback = string.IsNullOrWhiteSpace(fallbackTitle)
            ? Texts.Get("ppt.tool.defaultTitle")
            : fallbackTitle.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            throw new PptOutlineParseException(Texts.Get("ppt.error.emptyOutput"));

        var limit = Math.Clamp(maxSlides <= 0 ? 12 : maxSlides, 1, MaxSlides);
        var json = ExtractJsonObject(raw);

        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var outline = ReadJsonOutline(doc.RootElement, fallback, limit);
                    if (outline.Slides.Count > 0)
                        return outline;
                    if (!allowPlainTextFallback)
                        throw new PptOutlineParseException(Texts.Get("ppt.error.parse"));
                }
            }
            catch (JsonException)
            {
                // JSON 格式坏了，继续尝试 Markdown 兜底（工具模式直接报错）
            }
        }

        if (!allowPlainTextFallback)
            throw new PptOutlineParseException(Texts.Get("ppt.error.parse"));

        var plain = ReadPlainOutline(raw, fallback, limit);
        if (plain.Slides.Count == 0)
            throw new PptOutlineParseException(Texts.Get("ppt.error.parse"));
        return plain;
    }

    /// <summary>尝试只按 JSON 解析（不启用 Markdown 兜底），供工具输入校验。</summary>
    public static bool TryParseStructured(
        string raw, string fallbackTitle, int maxSlides, out PptOutline outline, out string error)
    {
        try
        {
            outline = Parse(raw, fallbackTitle, maxSlides, allowPlainTextFallback: false);
            error = "";
            return true;
        }
        catch (PptOutlineParseException ex)
        {
            outline = new PptOutline();
            error = ex.Message;
            return false;
        }
    }

    private static PptOutline ReadJsonOutline(JsonElement root, string fallbackTitle, int limit)
    {
        var deckTitle = CleanInline(ReadString(root, "title", "deckTitle", "name", "topic"));
        if (deckTitle.Length == 0)
            deckTitle = fallbackTitle;
        var subtitle = CleanInline(ReadString(root, "subtitle", "subTitle", "description", "tagline"));
        var theme = ReadString(root, "theme", "style").Trim().ToLowerInvariant();
        if (!PptThemes.Contains(theme))
            theme = PptThemes.Business;

        var slides = new List<PptSlide>();
        if (TryGetProperty(root, out var slidesElement, "slides", "pages", "sections", "content") &&
            slidesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in slidesElement.EnumerateArray())
            {
                PptSlide? slide = null;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var title = Truncate(CleanInline(ReadString(item, "title", "heading", "name", "pageTitle")),
                        MaxTitleLength);
                    var bullets = ReadBullets(item);
                    if (title.Length > 0 || bullets.Count > 0)
                    {
                        slide = new PptSlide
                        {
                            Title = title.Length > 0 ? title : fallbackTitle,
                            Bullets = bullets
                        };
                    }
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    slide = new PptSlide
                    {
                        Title = fallbackTitle,
                        Bullets = NormalizeBullets(new[] { item.GetString() ?? "" })
                    };
                }

                if (slide is { Bullets.Count: > 0 } && slides.Count < limit)
                    slides.Add(slide);
            }
        }

        return new PptOutline
        {
            Title = Truncate(deckTitle, MaxDeckTitleLength),
            Subtitle = Truncate(subtitle, MaxSubtitleLength),
            Theme = theme,
            Slides = slides
        };
    }

    private static List<string> ReadBullets(JsonElement slide)
    {
        var raw = new List<string>();
        if (TryGetProperty(slide, out var bulletsElement, "bullets", "points", "items", "content", "body", "details"))
        {
            switch (bulletsElement.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var entry in bulletsElement.EnumerateArray())
                    {
                        if (entry.ValueKind == JsonValueKind.String)
                            raw.AddRange(SplitLines(entry.GetString()));
                        else if (entry.ValueKind == JsonValueKind.Object)
                            raw.AddRange(SplitLines(ReadString(entry, "text", "content", "point", "title", "value")));
                    }
                    break;
                case JsonValueKind.String:
                    raw.AddRange(SplitLines(bulletsElement.GetString()));
                    break;
            }
        }
        return NormalizeBullets(raw);
    }

    private static List<string> NormalizeBullets(IEnumerable<string> raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in raw)
        {
            var cleaned = CleanBullet(line);
            if (cleaned.Length == 0)
                continue;
            cleaned = Truncate(cleaned, MaxBulletLength);
            if (!seen.Add(cleaned))
                continue;
            result.Add(cleaned);
            if (result.Count >= MaxBulletsPerSlide)
                break;
        }
        return result;
    }

    private static PptOutline ReadPlainOutline(string raw, string fallbackTitle, int limit)
    {
        var slides = new List<PptSlide>();
        var bullets = new List<string>();
        string? currentTitle = null;
        string? deckTitle = null;

        var rawLines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal))
            .ToList();

        // 首个 # 标题在存在更深层标题时视为整份演示文稿标题
        var first = rawLines.Count > 0 ? HeadingRegex().Match(rawLines[0]) : Match.Empty;
        var hasDeeperHeading = rawLines.Skip(1).Any(l =>
        {
            var m = HeadingRegex().Match(l);
            return m.Success && m.Groups[1].Value.Length >= 2;
        });

        void FlushSlide()
        {
            if ((currentTitle is null && bullets.Count == 0) || bullets.Count == 0)
            {
                bullets.Clear();
                return;
            }
            var title = currentTitle ?? fallbackTitle;
            slides.Add(new PptSlide
            {
                Title = Truncate(CleanInline(title), MaxTitleLength),
                Bullets = NormalizeBullets(bullets)
            });
            bullets.Clear();
        }

        var startIndex = 0;
        if (first.Success && first.Groups[1].Value.Length == 1 && hasDeeperHeading)
        {
            deckTitle = CleanInline(first.Groups[2].Value);
            startIndex = 1;
        }

        for (var i = startIndex; i < rawLines.Count; i++)
        {
            var line = rawLines[i];
            if (slides.Count >= limit)
                break;

            var heading = HeadingRegex().Match(line);
            if (heading.Success && line.Length > heading.Groups[1].Value.Length)
            {
                FlushSlide();
                currentTitle = CleanInline(heading.Groups[2].Value).TrimEnd(':', '：');
                continue;
            }

            var pageHeading = PageHeadingRegex().Match(line);
            if (pageHeading.Success)
            {
                FlushSlide();
                currentTitle = CleanInline(pageHeading.Groups[1].Value).TrimEnd(':', '：');
                continue;
            }

            if (BulletRegex().IsMatch(line))
            {
                bullets.Add(BulletRegex().Replace(line, "", 1));
                continue;
            }

            // 普通文本：已有页面时视为上一条要点的续行，否则新建一页兜底
            if (bullets.Count > 0)
            {
                bullets[^1] = bullets[^1] + " " + line;
            }
            else
            {
                currentTitle ??= fallbackTitle;
                bullets.Add(line);
            }
        }
        FlushSlide();

        if (slides.Count == 0 && rawLines.Count > 0)
        {
            var fallbackBullets = NormalizeBullets(rawLines);
            if (fallbackBullets.Count > 0)
            {
                slides.Add(new PptSlide { Title = fallbackTitle, Bullets = fallbackBullets });
            }
        }

        return new PptOutline
        {
            Title = Truncate(deckTitle ?? fallbackTitle, MaxDeckTitleLength),
            Subtitle = "",
            Slides = slides.Take(limit).ToList()
        };
    }

    /// <summary>从任意文本中截取第一个完整 JSON 对象（忽略字符串内的花括号）。</summary>
    private static string? ExtractJsonObject(string raw)
    {
        var start = raw.IndexOf('{');
        if (start < 0)
            return null;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            switch (ch)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                        return raw.Substring(start, i - start + 1);
                    break;
            }
        }
        return null;
    }

    private static bool TryGetProperty(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string ReadString(JsonElement element, params string[] names)
    {
        if (!TryGetProperty(element, out var value, names))
            return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => ""
        };
    }

    private static IEnumerable<string> SplitLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                yield return trimmed;
        }
    }

    private static string CleanBullet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var cleaned = CleanInline(text);
        cleaned = BulletPrefixRegex().Replace(cleaned, "", 1);
        return cleaned.Trim().TrimEnd('；', ';').Trim();
    }

    private static string CleanInline(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
                continue;
            builder.Append(ch);
        }
        var cleaned = builder.ToString()
            .Replace("**", "")
            .Replace("__", "")
            .Replace("`", "")
            .Replace('\u00a0', ' ');
        return WhitespaceRegex().Replace(cleaned, " ").Trim();
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        return text[..(maxLength - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(?:第\s*\d+\s*页|Slide\s*\d+|Page\s*\d+)\s*[:：\-—]?\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PageHeadingRegex();

    [GeneratedRegex(@"^(?:[-*+•·]\s+|\d+\s*[\.、\)）]\s*)")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(?:[-*+•·]\s+|\d+\s*[\.、\)）]\s*)")]
    private static partial Regex BulletPrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
