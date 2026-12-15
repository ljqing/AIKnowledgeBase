namespace AIKnowledgeBase.Infrastructure.Parsing;

using System.Globalization;
using System.Text;

/// <summary>
/// 解析产物统一的文本清洗与质量判定。
/// 解析器只负责把文件读成字符，凡是「这段文字能不能当正文」的判断都收在这里，
/// 避免每个解析器各写一套空格/乱码规则。
/// </summary>
public static class TextNormalizer
{
    /// <summary>封面/版权页的强特征，出现一个就基本能确定不是正文。</summary>
    private static readonly string[] StrongMetadataMarkers =
    {
        "定价", "版权所有", "绿色印刷", "ISBN", "全国优秀教材", "违者必究"
    };

    /// <summary>版权页的弱特征，需要凑够若干个才判定。</summary>
    private static readonly string[] WeakMetadataMarkers =
    {
        "责任编辑", "美术编辑", "主编", "编写人员", "出版", "发行", "印刷",
        "版次", "印张", "字数", "开本", "印次", "邮编", "教材编委会"
    };

    /// <summary>
    /// 清洗一段解析文本：去控制字符与私用区乱码、统一空白、去掉汉字之间的伪空格。
    /// 不做语义改写，只保证字符层面干净。
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.Replace("\r\n", "\n").Replace('\r', '\n').EnumerateRunes())
        {
            var cp = rune.Value;

            // 私用区（PDF 字体映射失败时的典型产物）、替换符、零宽字符、软连字符
            if (cp is >= 0xE000 and <= 0xF8FF) continue;
            if (cp is 0xFFFD or 0x200B or 0x200C or 0x200D or 0xFEFF or 0x00AD) continue;

            var cat = Rune.GetUnicodeCategory(rune);
            if (cat == UnicodeCategory.Control && cp is not ('\n' or '\t')) continue;
            if (cat is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned) continue;

            sb.Append(cp switch
            {
                '\t' => ' ',
                '\u00A0' or '\u3000' => ' ',
                _ => rune.ToString()
            });
        }

        var cleaned = CollapseWhitespace(sb.ToString());
        return RemoveSpacesBetweenCjk(cleaned);
    }

    /// <summary>连续空格压成一个，行首行尾去空格，连续空行最多保留一个空行（段落分隔）。</summary>
    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        var newlines = 0;
        var pendingSpace = false;

        foreach (var c in text)
        {
            if (c == '\n')
            {
                newlines++;
                if (newlines <= 2 && sb.Length > 0) sb.Append('\n');
                pendingSpace = false;
                continue;
            }
            if (c == ' ')
            {
                pendingSpace = true;
                continue;
            }
            if (pendingSpace && newlines == 0 && sb.Length > 0) sb.Append(' ');
            pendingSpace = false;
            newlines = 0;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 两个汉字之间的空格是 PDF 取词的副产物（"数学 数学"），去掉不影响阅读；
    /// 汉字与拉丁字母/数字之间保留空格，避免把 "第 3 页" 粘成一串。
    /// </summary>
    private static string RemoveSpacesBetweenCjk(string text)
    {
        if (text.IndexOf(' ') < 0) return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != ' ')
            {
                sb.Append(text[i]);
                continue;
            }

            var prev = LastNonSpace(sb);
            var next = NextNonSpace(text, i + 1);
            if (prev is not null && next is not null && IsCjk(prev.Value) && IsCjk(next.Value))
                continue; // 跳过这个空格

            sb.Append(' ');
        }
        return sb.ToString();
    }

    private static char? LastNonSpace(StringBuilder sb)
    {
        for (var i = sb.Length - 1; i >= 0; i--)
            if (sb[i] != ' ') return sb[i];
        return null;
    }

    private static char? NextNonSpace(string text, int index)
    {
        for (var i = index; i < text.Length; i++)
            if (text[i] != ' ') return text[i];
        return null;
    }

    private static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF';

    /// <summary>
    /// 是否为目录页：目录靠点线和页码对齐，正文里几乎没有这种结构。
    /// 判据任一成立即可——点线 ≥4 处；或前 10 页里出现「目录」字样且篇幅短；
    /// 或前 10 页里数字密度 ≥20% 且篇幅很短（有些教材目录用空格对齐、没有点线）。
    /// 目录块被检索命中只会返回「第几课在第几页」这种错位片段，不如不入库。
    /// </summary>
    public static bool LooksLikeTableOfContents(string? text, int pageNumber)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var dotGroups = 0;
        for (var i = 0; i + 2 < text.Length; i++)
        {
            if (text[i] == '.' && text[i + 1] == '.' && text[i + 2] == '.')
            {
                dotGroups++;
                i += 2;
            }
        }
        if (dotGroups >= 4) return true;

        if (pageNumber > 10 || text.Length > 600) return false;

        if (text.Contains("目录")) return true;

        var digits = 0;
        var cjk = 0;
        foreach (var c in text)
        {
            if (char.IsDigit(c)) digits++;
            else if (IsCjk(c)) cjk++;
        }
        return cjk > 0 && digits / (double)(digits + cjk) >= 0.2;
    }

    /// <summary>有效字符数（汉字 + 字母 + 数字），用于判断文本层是否真的解出了内容。</summary>
    public static int MeaningfulChars(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 0;
        foreach (var c in text)
        {
            if (IsCjk(c) || char.IsLetterOrDigit(c)) count++;
        }
        return count;
    }

    /// <summary>
    /// 文本层是否可用：扫描件常见两种坏情况——空文本，以及只有零散字符/符号的伪文本
    /// （教材页残留的 "附页109" 就属于后者）。这类页应当交给 OCR，而不是当正文入库。
    /// <paramref name="minMeaningful"/> 是有效字符下限：整页正文用 12，
    /// 单张图片 OCR 结果可能本来就很短，放宽到 2。
    /// </summary>
    public static bool IsUsableText(string? text, out int meaningful) =>
        IsUsableText(text, 12, out meaningful);

    /// <inheritdoc cref="IsUsableText(string?, out int)"/>
    public static bool IsUsableText(string? text, int minMeaningful, out int meaningful)
    {
        meaningful = MeaningfulChars(text);
        if (meaningful < Math.Max(1, minMeaningful)) return false;

        var nonSpace = 0;
        foreach (var c in text!)
            if (!char.IsWhiteSpace(c)) nonSpace++;
        if (nonSpace == 0) return false;

        return meaningful / (double)nonSpace >= 0.45;
    }

    /// <summary>
    /// 是否为无意义的碎片块：有效字符不足 12、不含句末/句中标点、也不是多行内容，
    /// 且是版面残留——这类块基本是扫描页残留的页码/页脚残字
    /// （"附页109"、"114统编版"），没有任何可检索、可引用的信息，入库只会稀释召回。
    ///
    /// 英文/数字短块（标题、术语、答案）是有效内容，一律保留；
    /// 纯中文短块多半也是小标题（"分数的初步认识"），只把 1~3 个字、
    /// 没有任何标点的纯汉字块（"附页"、"目录"这类版面标记）当碎片。
    /// </summary>
    public static bool IsFragment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (MeaningfulChars(text) >= 12) return false;

        var letters = 0;
        var digits = 0;
        var cjk = 0;
        foreach (var c in text)
        {
            if (c is '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';' or '，' or ',' or '\n')
                return false;
            if (c is >= '0' and <= '9') digits++;
            else if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z') letters++;
            else if (c is >= '\u4E00' and <= '\u9FFF') cjk++;
        }

        if (letters > 0) return false;   // 英文/术语短块
        if (cjk == 0) return false;      // 纯数字/符号块
        if (digits == 0) return cjk <= 3; // 1~3 个纯汉字版面标记
        if (text.TrimStart().StartsWith('第')) return false; // "第123课"这类序号标题

        // 汉字与多位数字混排的极短残块（"附页109"、"114统编版"）
        return digits >= 3 && cjk <= 3;
    }

    /// <summary>
    /// 是否为封面/版权页这类元数据页：噪声多、几乎不含正文，检索命中只会误导。
    /// 依赖特征词而非页码位置，因为封面常同时出现在首页和末页。
    /// </summary>
    public static bool LooksLikeMetadata(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > 900) return false; // 正文页偶尔出现"出版"字样，长文本一律放行

        // 扉页/书名页：篇幅很短且带出版机构署名，正文页不会这么写
        if (text.Length <= 200 &&
            (text.Contains("教育部组织编写") ||
             text.Contains("人民教育出版社课程教材研究所") ||
             (text.Contains("义务教育教科书") && text.Length <= 120)))
            return true;

        var strong = StrongMetadataMarkers.Count(text.Contains);
        var weak = WeakMetadataMarkers.Count(text.Contains);
        return strong switch
        {
            >= 2 => true,
            1 => weak >= 1,
            _ => weak >= 4
        };
    }
}