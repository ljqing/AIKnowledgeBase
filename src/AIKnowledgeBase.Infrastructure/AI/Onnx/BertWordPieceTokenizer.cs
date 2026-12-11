namespace AIKnowledgeBase.Infrastructure.AI.Onnx;

using System.Globalization;
using System.Text;

/// <summary>
/// 中文 BERT 分词（BasicTokenizer + WordPiece），只覆盖 bge-zh 这类模型需要的部分：
/// 文本清洗、小写化、CJK 单字切分、标点切分、贪心最长匹配。
/// 自己实现而不引入分词库，是为了离线可用、行为可测。
/// </summary>
public sealed class BertWordPieceTokenizer
{
    private const int MaxCharsPerWord = 100;

    private readonly Dictionary<string, int> _vocab;
    private readonly int _clsId;
    private readonly int _sepId;
    private readonly int _unkId;

    public BertWordPieceTokenizer(IEnumerable<string> tokens)
    {
        _vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = 0;
        foreach (var raw in tokens)
        {
            var token = raw.TrimEnd('\r', '\n');
            // 重复 token 时保留第一次出现的下标（与 HF 的 vocab 读取一致）
            if (!_vocab.ContainsKey(token))
                _vocab[token] = index;
            index++;
        }

        if (_vocab.Count == 0)
            throw new ArgumentException("vocab is empty", nameof(tokens));

        _clsId = Lookup("[CLS]", 101);
        _sepId = Lookup("[SEP]", 102);
        _unkId = Lookup("[UNK]", 100);
    }

    /// <summary>词表大小（含 [PAD]/[UNK] 等特殊符号）。</summary>
    public int VocabSize => _vocab.Count;

    public static BertWordPieceTokenizer FromFile(string path)
        => new(File.ReadLines(path, Encoding.UTF8));

    /// <summary>
    /// 把一段文本编码成 [CLS] + WordPiece + [SEP] 的 id 序列。
    /// maxLength 含两个特殊符号；超长截断，不会抛异常。
    /// </summary>
    public int[] Encode(string? text, int maxLength = 512)
    {
        var limit = Math.Max(2, maxLength);
        var ids = new List<int>(Math.Min(limit, 512)) { _clsId };

        foreach (var piece in WordPiece(BasicTokenize(text ?? "")))
        {
            if (ids.Count >= limit - 1) break;
            ids.Add(_vocab.TryGetValue(piece, out var id) ? id : _unkId);
        }

        ids.Add(_sepId);
        return ids.ToArray();
    }

    private int Lookup(string token, int fallback)
        => _vocab.TryGetValue(token, out var id) ? id : fallback;

    // ---- BasicTokenizer ----

    private static IEnumerable<string> BasicTokenize(string text)
    {
        var cleaned = CleanText(text).ToLowerInvariant();
        var spaced = SeparateChineseChars(cleaned);

        foreach (var token in spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var part in SplitPunctuation(token))
                yield return part;
        }
    }

    /// <summary>去控制字符：\0、U+FFFD 丢弃，其余空白统一成半角空格。</summary>
    private static string CleanText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp == 0 || cp == 0xFFFD) continue;
            if (IsControl(rune)) continue;
            if (IsWhitespace(rune))
            {
                sb.Append(' ');
                continue;
            }
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    /// <summary>在每个 CJK 字符两侧补空格，使中文按字切分。</summary>
    private static string SeparateChineseChars(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsChineseChar(rune))
            {
                sb.Append(' ');
                sb.Append(rune.ToString());
                sb.Append(' ');
            }
            else
            {
                sb.Append(rune.ToString());
            }
        }
        return sb.ToString();
    }

    /// <summary>把标点单独拆成 token（与 HF BasicTokenizer 行为一致）。</summary>
    private static IEnumerable<string> SplitPunctuation(string token)
    {
        var buffer = new StringBuilder();
        foreach (var rune in token.EnumerateRunes())
        {
            if (IsPunctuation(rune))
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                }
                yield return rune.ToString();
            }
            else
            {
                buffer.Append(rune.ToString());
            }
        }
        if (buffer.Length > 0)
            yield return buffer.ToString();
    }

    // ---- WordPiece ----

    private IEnumerable<string> WordPiece(IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
        {
            if (token.Length > MaxCharsPerWord)
            {
                yield return "[UNK]";
                continue;
            }

            var pieces = new List<string>();
            var start = 0;
            var matched = true;

            while (start < token.Length)
            {
                var end = token.Length;
                string? current = null;
                while (start < end)
                {
                    var sub = token.Substring(start, end - start);
                    if (start > 0) sub = "##" + sub;
                    if (_vocab.ContainsKey(sub))
                    {
                        current = sub;
                        break;
                    }
                    end--;
                }

                if (current is null)
                {
                    matched = false;
                    break;
                }

                pieces.Add(current);
                start = end;
            }

            if (!matched)
            {
                yield return "[UNK]";
                continue;
            }

            foreach (var piece in pieces)
                yield return piece;
        }
    }

    // ---- 字符分类 ----

    private static bool IsWhitespace(Rune rune)
    {
        if (rune.Value is ' ' or '\t' or '\n' or '\r') return true;
        return Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator;
    }

    private static bool IsControl(Rune rune)
    {
        var cat = Rune.GetUnicodeCategory(rune);
        if (cat == UnicodeCategory.Control)
            return rune.Value is not ('\t' or '\n' or '\r');
        return cat is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned;
    }

    private static bool IsPunctuation(Rune rune)
    {
        var cp = rune.Value;
        if ((cp >= 33 && cp <= 47) || (cp >= 58 && cp <= 64) ||
            (cp >= 91 && cp <= 96) || (cp >= 123 && cp <= 126))
            return true;

        var cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;
    }

    private static bool IsChineseChar(Rune rune)
    {
        var cp = rune.Value;
        return (cp >= 0x4E00 && cp <= 0x9FFF) ||
               (cp >= 0x3400 && cp <= 0x4DBF) ||
               (cp >= 0x20000 && cp <= 0x2A6DF) ||
               (cp >= 0x2A700 && cp <= 0x2B73F) ||
               (cp >= 0x2B740 && cp <= 0x2B81F) ||
               (cp >= 0x2B820 && cp <= 0x2CEAF) ||
               (cp >= 0xF900 && cp <= 0xFAFF) ||
               (cp >= 0x2F800 && cp <= 0x2FA1F);
    }
}