namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text;

/// <summary>
/// 关键词检索用的词元切分：中文按「单字 + 相邻 bigram」，英文/数字按整词。
///
/// 单字保证召回（生僻组合也能命中），bigram 保证精度（"智能"不会因为两个常见字
/// 各自出现就被误判为强匹配）。同一套切分同时用于写 FTS 索引列和解析查询，
/// 两侧口径必须一致，否则 MATCH 永远对不上。
/// </summary>
public static class TextTokenizer
{
    /// <summary>MATCH 查询里最多拼多少个词元，避免长问句生成巨大的 OR 表达式。</summary>
    private const int MaxMatchTokens = 32;

    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrEmpty(text)) return tokens;

        var buffer = new StringBuilder();

        void FlushBuffer()
        {
            if (buffer.Length == 0) return;
            tokens.Add(buffer.ToString().ToLowerInvariant());
            buffer.Clear();
        }

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) && c < 0x4E00)
            {
                buffer.Append(c);
            }
            else
            {
                FlushBuffer();
                if (c is >= '\u4E00' and <= '\u9FFF')
                    tokens.Add(c.ToString()); // 单字兜底
            }
        }
        FlushBuffer();

        var cjkChars = text.Where(c => c is >= '\u4E00' and <= '\u9FFF').ToList();
        for (var i = 0; i < cjkChars.Count - 1; i++)
            tokens.Add(string.Concat(cjkChars[i], cjkChars[i + 1]));

        return tokens;
    }

    /// <summary>写入 FTS 索引列的词元串：去重后空格分隔（unicode61 按空格切词）。</summary>
    public static string BuildTokensDocument(string content)
    {
        var tokens = Tokenize(content);
        if (tokens.Count == 0) return string.Empty;
        return string.Join(' ', tokens.Distinct(StringComparer.Ordinal));
    }

    /// <summary>
    /// 生成 FTS5 MATCH 表达式：`"词1" OR "词2" ...`。
    /// 有 bigram/英文词时丢掉单字——单字在中文里几乎必中，会把候选集淹掉。
    /// 没有任何词元时返回 null（调用方跳过关键词召回）。
    /// </summary>
    public static string? BuildMatchQuery(string question)
    {
        var tokens = Tokenize(question);
        if (tokens.Count == 0) return null;

        var meaningful = tokens.Where(t => t.Length > 1).ToList();
        if (meaningful.Count == 0) meaningful = tokens;

        var distinct = meaningful.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count > MaxMatchTokens)
        {
            // 长问句均匀抽样（保留首尾），避免截断后只剩前半句关键词
            var sampled = new List<string>(MaxMatchTokens);
            for (var i = 0; i < MaxMatchTokens; i++)
            {
                var index = (int)Math.Round(i * (distinct.Count - 1) / (double)(MaxMatchTokens - 1));
                sampled.Add(distinct[index]);
            }
            distinct = sampled;
        }

        var query = string.Join(" OR ",
            distinct.Select(t => "\"" + t.Replace("\"", "\"\"") + "\""));
        return query.Length == 0 ? null : query;
    }
}