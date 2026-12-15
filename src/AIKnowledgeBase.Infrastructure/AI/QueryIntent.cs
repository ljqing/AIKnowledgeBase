namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text;

/// <summary>
/// 问题意图判定：决定这一轮要不要去知识库检索。
///
/// 背景：向量相似度对中文短句有很高的基线（无关文本也能到 0.46~0.58），
/// "你是谁""今天几号"这类问题检索出来的片段分数不比真问题低，
/// 单靠分数门槛筛不掉，结果是闲聊回答下方挂着一串教材页码来源。
/// 这类问题本来就不该查资料，所以在检索之前先用意图挡掉。
/// </summary>
public static class QueryIntent
{
    /// <summary>寒暄、身份、能力询问、致谢告别：去掉这些词后若没有实际内容，就不必检索。</summary>
    private static readonly string[] ChineseConversationalMarkers =
    {
        "你是谁", "你是什么", "你叫什么", "你的名字", "你哪位",
        "介绍一下你自己", "介绍你自己", "自我介绍", "你能做什么", "你会做什么",
        "你能干什么", "你会干什么", "你能帮我做什么", "你有什么功能", "你有什么能力",
        "你好", "您好", "哈喽", "嗨", "在吗", "在不在",
        "谢谢", "多谢", "感谢", "辛苦了",
        "再见", "拜拜", "晚安", "早上好", "中午好", "下午好", "晚上好",
        "测试一下", "测试"
    };

    /// <summary>英文寒暄/身份询问，按整词/整短语匹配，避免 "hi" 命中 "this"。</summary>
    private static readonly string[] EnglishConversationalMarkers =
    {
        "hello", "hi", "hey", "hi there", "thanks", "thank you", "bye", "goodbye",
        "good morning", "good afternoon", "good evening", "good night",
        "how are you", "who are you", "what can you do", "what is your name", "whats your name",
        "test"
    };

    /// <summary>时间/日期类问题：交给 time 工具，不该拿教材页码当依据。</summary>
    private static readonly string[] ChineseSystemMarkers =
    {
        "今天几号", "今天日期", "今天的日期", "今天星期几", "今天周几", "今天是几月几号",
        "现在几点", "几点了", "现在时间", "当前时间", "今天是星期几", "本周第几周"
    };

    private static readonly string[] EnglishSystemMarkers =
    {
        "what time is it", "what is the time", "whats the time",
        "what is the date", "what date is it", "what day is it", "whats the date"
    };

    /// <summary>去掉寒暄/系统事实类词之后，还剩多少个有效字符（不足 3 个就当作没有实际内容）。</summary>
    private const int MinResidualChars = 3;

    /// <summary>本轮是否需要检索知识库。</summary>
    public static bool ShouldSearchKnowledge(string? question)
        => !IsConversationalOrSystem(question);

    /// <summary>是否属于闲聊 / 身份询问 / 时间日期这类"与知识库无关"的问题。</summary>
    public static bool IsConversationalOrSystem(string? question)
    {
        if (string.IsNullOrWhiteSpace(question)) return true;

        var normalized = Normalize(question);
        if (normalized.Length == 0) return true;

        foreach (var marker in ChineseConversationalMarkers.Concat(ChineseSystemMarkers)
                     .OrderByDescending(m => m.Length))
        {
            if (normalized.Contains(marker, StringComparison.Ordinal))
                normalized = normalized.Replace(marker, string.Empty, StringComparison.Ordinal);
        }
        foreach (var marker in EnglishConversationalMarkers.Concat(EnglishSystemMarkers)
                     .OrderByDescending(m => m.Length))
            normalized = RemoveEnglishMarker(normalized, marker);

        var residual = 0;
        foreach (var c in normalized)
            if (c != ' ') residual++;

        return residual < MinResidualChars;
    }

    private static string RemoveEnglishMarker(string text, string marker)
    {
        var padded = " " + text + " ";
        var target = " " + marker + " ";
        while (padded.Contains(target, StringComparison.Ordinal))
            padded = padded.Replace(target, " ", StringComparison.Ordinal);
        return padded.Trim();
    }

    /// <summary>
    /// 只保留小写字母、数字和汉字；英文词之间保留一个空格作为词边界，
    /// 撇号直接去掉，让 "what's" 与 "whats" 等价。
    /// </summary>
    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= '\u4E00' and <= '\u9FFF')
                sb.Append(c);
            else if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
            else if (c is '\'' or '’')
                continue;
            else if (sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
        }
        return sb.ToString().Trim();
    }
}
