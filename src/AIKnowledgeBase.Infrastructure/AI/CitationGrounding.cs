namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 判断答案是否真的建立在检索到的资料上。
///
/// 分数门槛解决不了"闲聊也挂来源"：中文短句的向量相似度基线很高，
/// 无关片段也能过 0.35。改用文本证据——答案里有没有出现资料中的连续片段。
/// 实测：教材原题答案能共享 2~23 个 4 字片段，而"我是问答助手…"这类回答共享 0 个。
/// 英文答案按连续 3 个词判定，中英文分别检查。
/// </summary>
public static class CitationGrounding
{
    /// <summary>中文判定用的连续片段长度：太短容易撞词，4 字足够区分。</summary>
    public const int NGram = 4;

    /// <summary>
    /// 中文答案太短时不判定（例如只回答"100""平方米"），
    /// 这类简短事实回答本来就不该因为没有长片段重合而丢掉来源。
    /// </summary>
    public const int MinAnswerCjk = 12;

    /// <summary>英文答案的最少词数：过短的英文回答同样不判定。</summary>
    public const int MinAnswerWords = 8;

    /// <summary>英文判定用的连续词组长度：3 个词比 2 个词更不容易撞常见搭配。</summary>
    public const int WordNGram = 3;

    /// <summary>答案与资料是否有文本级重合；答案过短时一律视为成立。</summary>
    public static bool IsGrounded(string? answer, IEnumerable<SearchResult> chunks)
    {
        var answerCjk = CjkOnly(answer);
        var answerWords = LatinWords(answer);
        if (answerCjk.Length < MinAnswerCjk && answerWords.Count < MinAnswerWords) return true;
        if (chunks is null) return false;

        var texts = chunks.Select(c => c.Chunk.Content).ToList();

        if (answerCjk.Length >= MinAnswerCjk)
        {
            var corpus = new HashSet<string>(StringComparer.Ordinal);
            foreach (var text in texts)
            {
                var cjk = CjkOnly(text);
                for (var i = 0; i + NGram <= cjk.Length; i++)
                    corpus.Add(cjk.Substring(i, NGram));
            }
            if (corpus.Count > 0)
            {
                for (var i = 0; i + NGram <= answerCjk.Length; i++)
                    if (corpus.Contains(answerCjk.Substring(i, NGram)))
                        return true;
            }
        }

        if (answerWords.Count >= MinAnswerWords)
        {
            var corpus = new HashSet<string>(StringComparer.Ordinal);
            foreach (var text in texts)
            {
                var words = LatinWords(text);
                for (var i = 0; i + WordNGram <= words.Count; i++)
                    corpus.Add(string.Join(' ', words.Skip(i).Take(WordNGram)));
            }
            if (corpus.Count > 0)
            {
                for (var i = 0; i + WordNGram <= answerWords.Count; i++)
                    if (corpus.Contains(string.Join(' ', answerWords.Skip(i).Take(WordNGram))))
                        return true;
            }
        }

        return false;
    }

    private static string CjkOnly(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c is >= '\u4E00' and <= '\u9FFF') sb.Append(c);
        return sb.ToString();
    }

    private static List<string> LatinWords(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) return words;
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                FlushWord(words, sb);
            }
        }
        FlushWord(words, sb);
        return words;
    }

    /// <summary>
    /// 纯数字不算英文词：中文回答里的编号（1 2 3）和教材词语表的序号会撞出
    /// 相同的三元组，把无关页面误判为来源。
    /// </summary>
    private static void FlushWord(List<string> words, StringBuilder sb)
    {
        if (sb.Length == 0) return;
        var hasLetter = false;
        for (var i = 0; i < sb.Length; i++)
        {
            if (char.IsAsciiLetter(sb[i]))
            {
                hasLetter = true;
                break;
            }
        }
        if (hasLetter) words.Add(sb.ToString());
        sb.Clear();
    }
}
