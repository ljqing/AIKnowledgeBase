namespace AIKnowledgeBase.Infrastructure.Memory;

/// <summary>
/// 记忆系统共用的轻量词法评分：中文 bigram + 英文词元切分、TF-IDF 余弦、
/// 关键词覆盖率、时间衰减与近因性。纯托管实现，无外部依赖，离线可用。
/// </summary>
public static class LexicalScorer
{
    /// <summary>中文 bigram + 英文/数字词元切分（与检索服务保持一致）。</summary>
    public static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return tokens;

        var buffer = new System.Text.StringBuilder();
        void Flush()
        {
            if (buffer.Length == 0) return;
            tokens.Add(buffer.ToString().ToLowerInvariant());
            buffer.Clear();
        }

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) && c < 0x4E00)
                buffer.Append(c);
            else
            {
                Flush();
                if (c is >= '一' and <= '鿿')
                    tokens.Add(c.ToString());
            }
        }
        Flush();

        var cjk = text.Where(c => c is >= '一' and <= '鿿').ToList();
        for (var i = 0; i < cjk.Count - 1; i++)
            tokens.Add(string.Concat(cjk[i], cjk[i + 1]));

        return tokens;
    }

    /// <summary>构建 IDF：idf(t) = ln(1 + N / (1 + df(t)))。</summary>
    public static Dictionary<string, double> BuildIdf(IEnumerable<IReadOnlyList<string>> documents)
    {
        var docs = documents.ToList();
        var df = new Dictionary<string, int>();
        foreach (var doc in docs)
            foreach (var term in doc.Distinct())
                df[term] = df.TryGetValue(term, out var n) ? n + 1 : 1;

        var docCount = Math.Max(1, docs.Count);
        return df.ToDictionary(kv => kv.Key, kv => Math.Log(1.0 + docCount / (1.0 + kv.Value)));
    }

    /// <summary>TF-IDF 向量余弦相似度。</summary>
    public static double TfidfCosine(
        IReadOnlyList<string> queryTokens, IReadOnlyList<string> docTokens,
        IReadOnlyDictionary<string, double> idf)
    {
        if (queryTokens.Count == 0 || docTokens.Count == 0) return 0;

        var q = Tf(queryTokens);
        var d = Tf(docTokens);
        double dot = 0, normQ = 0, normD = 0;
        foreach (var (term, tf) in q)
        {
            var w = tf * GetIdf(term, idf);
            dot += w * d.GetValueOrDefault(term, 0) * GetIdf(term, idf);
            normQ += w * w;
        }
        foreach (var (term, tf) in d)
        {
            var w = tf * GetIdf(term, idf);
            normD += w * w;
        }
        if (normQ <= 0 || normD <= 0) return 0;
        return dot / (Math.Sqrt(normQ) * Math.Sqrt(normD));
    }

    private static double GetIdf(string term, IReadOnlyDictionary<string, double> idf)
        => idf.TryGetValue(term, out var v) ? v : Math.Log(2.0);

    private static Dictionary<string, int> Tf(IReadOnlyList<string> tokens)
    {
        var result = new Dictionary<string, int>();
        foreach (var t in tokens)
            result[t] = result.TryGetValue(t, out var n) ? n + 1 : 1;
        return result;
    }

    /// <summary>查询词元在文档中的覆盖率（0..1）。</summary>
    public static double KeywordCoverage(IReadOnlyList<string> queryTokens, IReadOnlyList<string> docTokens)
    {
        var query = queryTokens.Distinct().ToList();
        if (query.Count == 0) return 0;
        var set = new HashSet<string>(docTokens);
        return query.Count(set.Contains) / (double)query.Count;
    }

    /// <summary>时间衰减 exp(-ln2 × age / halfLife)，半衰期默认 30 分钟。</summary>
    public static double TimeDecay(DateTimeOffset timestamp, double halfLifeMinutes = 30,
        DateTimeOffset? now = null)
    {
        var minutes = Math.Max(0, ((now ?? DateTimeOffset.Now) - timestamp).TotalMinutes);
        return Math.Exp(-Math.Log(2.0) * minutes / Math.Max(1, halfLifeMinutes));
    }

    /// <summary>近因性打分（情景记忆用），半衰期默认 7 天。</summary>
    public static double Recency(DateTimeOffset timestamp, double halfLifeDays = 7,
        DateTimeOffset? now = null)
    {
        var days = Math.Max(0, ((now ?? DateTimeOffset.Now) - timestamp).TotalDays);
        return Math.Exp(-Math.Log(2.0) * days / Math.Max(0.1, halfLifeDays));
    }

    /// <summary>重要性权重：0.8 + importance × 0.4（教程公式）。</summary>
    public static double ImportanceWeight(double importance)
        => 0.8 + Math.Clamp(importance, 0, 1) * 0.4;
}
