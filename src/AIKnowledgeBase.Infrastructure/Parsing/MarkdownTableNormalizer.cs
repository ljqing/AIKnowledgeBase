namespace AIKnowledgeBase.Infrastructure.Parsing;

using System;
using System.Text;

/// <summary>
/// 规范化 Markdown 文本，保证管道表格被 Markdig 识别为独立块。
/// 模型常在段落文字后直接输出表格（中间没有空行），而 Markdig 只在段落起始行
/// 检查表头，这类表格会被当成普通段落，导致竖线原文直接显示在对话里。
/// 本类在表格块前后补空行，不改动表格内容本身：
/// 前补空行让表格成为独立块；后补空行防止紧跟的 --- / === 被当成 Setext
/// 标题下划线，把整张表格（含表头）吞成标题块。
/// </summary>
public static class MarkdownTableNormalizer
{
    public static string Normalize(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        // 预标记每行开始时是否处于 ``` / ~~~ 围栏内，避免破坏代码块中以 | 开头的行
        var fenceAt = new bool[lines.Length];
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            fenceAt[i] = inFence;
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
                inFence = !inFence;
        }

        var sb = new StringBuilder();
        var inTable = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var isTableLine = false;

            if (!fenceAt[i])
            {
                var isPipe = IsPipeRow(line);
                var isDelimiter = IsDelimiterRow(line);
                // 省略首尾竖线的表头：靠紧随其后的分隔行识别
                var isBareHeader = !isPipe && line.Contains('|') &&
                                   i + 1 < lines.Length && IsDelimiterRow(lines[i + 1]);
                // 表格块内部的数据行也可能省略首竖线
                var isContinuation = inTable && line.Contains('|');
                isTableLine = isPipe || isDelimiter || isBareHeader || isContinuation;
            }

            var previousIsBlank = i == 0 || string.IsNullOrWhiteSpace(lines[i - 1]);
            if (isTableLine)
            {
                if (!inTable && !previousIsBlank)
                    sb.Append('\n'); // 把表格从前置段落里分离出来
                inTable = true;
            }
            else
            {
                // 表格块刚结束、后面紧跟非空行时也要补空行。CommonMark 会把紧跟
                // 段落的 --- / === 解析成 Setext 标题下划线，Markdig 会因此把整张
                // 表格连同表头吞成一个标题块，竖线原文就会直接显示在对话里。
                if (inTable && !fenceAt[i] && !string.IsNullOrWhiteSpace(line))
                    sb.Append('\n');
                inTable = false;
            }

            sb.Append(line);
            if (i < lines.Length - 1) sb.Append('\n');
        }

        return sb.ToString();
    }

    private static bool IsPipeRow(string line)
        => line.TrimStart().StartsWith("|", StringComparison.Ordinal);

    /// <summary>分隔行只由 | - : 和空白组成，且至少含一个 | 和一个 -。</summary>
    private static bool IsDelimiterRow(string line)
    {
        if (!line.Contains('|') || !line.Contains('-')) return false;
        foreach (var ch in line)
            if (ch != '|' && ch != '-' && ch != ':' && ch != ' ' && ch != '\t')
                return false;
        return true;
    }
}
