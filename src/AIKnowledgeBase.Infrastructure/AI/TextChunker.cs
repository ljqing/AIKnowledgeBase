namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 文本切分：按来源块（段落/页码）聚合，按 Token 上限切分，块间带重叠，保留来源位置。
///
/// 窗口大小按估算 token 精确控制，而不是按字符数：中文一个汉字算 1 个 token，
/// 英文约 4 个字符算 1 个，混排时用「代价」累加（汉字 4、其它 1，上限 = MaxTokens * 4）。
/// 重叠也按 token 从实际块尾往回退，保证截断处与下一块起点衔接、不漏字。
/// </summary>
public sealed class TextChunker : ITextChunker
{
    /// <summary>一个汉字在代价数组里占的单位数（4 个单位 = 1 token）。</summary>
    private const int CjkCost = 4;
    private const int OtherCost = 1;

    private static readonly char[] SentenceEnds = { '。', '！', '？', '；', '.', '!', '?', ';', '\n' };

    public IReadOnlyList<TextChunk> Chunk(ParsedDocument doc, ChunkOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var max = Math.Max(32, options.MaxTokens);
        var overlap = Math.Clamp(options.OverlapTokens, 0, max / 2);
        var min = Math.Clamp(options.MinTokens, 0, max);

        var pieces = new List<TextChunk>();
        foreach (var block in doc.Blocks)
        {
            var text = block.Text.Trim();
            if (text.Length == 0) continue;
            SplitBlock(block, text, max, overlap, doc.FileName, pieces);
        }

        // 无来源块时退化为整篇切分
        if (pieces.Count == 0 && !string.IsNullOrWhiteSpace(doc.FullText))
        {
            var pseudo = new ParsedDocument
            {
                FileName = doc.FileName,
                FullText = doc.FullText,
                Blocks = new[] { new SourceBlock { Text = doc.FullText, Location = null } }
            };
            return Chunk(pseudo, options);
        }

        return min > 0 ? MergeShortChunks(pieces, min, max) : pieces;
    }

    /// <summary>把单个来源块切成若干块；块间重叠按 token 从实际块尾回退，不跳字。</summary>
    private static void SplitBlock(
        SourceBlock block, string text, int max, int overlap, string fileName, List<TextChunk> output)
    {
        var cost = BuildCostPrefix(text);
        var totalCost = cost[^1];
        var limit = max * CjkCost;

        if (totalCost <= limit)
        {
            output.Add(CreateChunk(fileName, block.Location, text));
            return;
        }

        var start = 0;
        while (start < text.Length)
        {
            var budget = cost[start] + limit;
            var end = LastIndexWithin(cost, budget, start, text.Length);
            if (end <= start) end = Math.Min(start + 1, text.Length);

            if (end >= text.Length)
            {
                var tail = text[start..].Trim();
                if (tail.Length > 0) output.Add(CreateChunk(fileName, block.Location, tail));
                break;
            }

            // 尽量在句末收尾：只影响本块结尾，下一块起点由实际结尾反推，所以不会丢字
            var boundary = FindSentenceEnd(text, start, end);
            if (boundary > start) end = boundary;

            var piece = text[start..end].Trim();
            if (piece.Length > 0) output.Add(CreateChunk(fileName, block.Location, piece));

            var next = overlap > 0 ? OverlapStart(cost, end, overlap * CjkCost) : end;
            // 必须前进：即使重叠区间吞掉整块，也要至少跳过 1 个字符
            start = Math.Max(next, start + 1);
        }
    }

    /// <summary>字符代价前缀和：cost[i] = 前 i 个字符的总代价。</summary>
    private static int[] BuildCostPrefix(string text)
    {
        var cost = new int[text.Length + 1];
        for (var i = 0; i < text.Length; i++)
            cost[i + 1] = cost[i] + (IsCjk(text[i]) ? CjkCost : OtherCost);
        return cost;
    }

    /// <summary>返回满足 cost[end] - cost[start] &lt;= limit 的最大 end（至少 start+1）。</summary>
    private static int LastIndexWithin(int[] cost, int budget, int start, int length)
    {
        var lo = start;
        var hi = length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (cost[mid] <= budget) lo = mid;
            else hi = mid - 1;
        }
        return Math.Max(lo, start);
    }

    /// <summary>从 end 往回找不超过 overlapCost 代价的最远起点。</summary>
    private static int OverlapStart(int[] cost, int end, int overlapCost)
    {
        var target = cost[end] - overlapCost;
        var lo = 0;
        var hi = end;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (cost[mid] >= target) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>在 [start, end) 内找最后一个句末标点，返回其后的位置；找不到返回 end。</summary>
    private static int FindSentenceEnd(string text, int start, int end)
    {
        var lowest = start + (end - start) / 2;
        for (var i = end - 1; i >= lowest; i--)
        {
            if (Array.IndexOf(SentenceEnds, text[i]) >= 0)
                return i + 1;
        }
        return end;
    }

    /// <summary>
    /// 合并过短碎片：仅合并同来源位置、且合并后不超上限的相邻块。
    /// 来源位置不同就不动——位置是引用溯源的凭据，混在一起会让引用指向错误的页。
    /// </summary>
    private static List<TextChunk> MergeShortChunks(List<TextChunk> chunks, int minTokens, int maxTokens)
    {
        var merged = new List<TextChunk>(chunks.Count);
        foreach (var chunk in chunks)
        {
            if (merged.Count > 0 && chunk.TokenCount < minTokens)
            {
                var prev = merged[^1];
                if (string.Equals(prev.SourceLocation, chunk.SourceLocation, StringComparison.Ordinal))
                {
                    // 合并后的 token 数按实际拼接结果重算（包含换行与可能重复的重叠文本）
                    var joined = prev.Content + "\n" + chunk.Content;
                    var tokens = EstimateTokens(joined);
                    if (tokens <= maxTokens)
                    {
                        merged[^1] = prev with { Content = joined, TokenCount = tokens };
                        continue;
                    }
                }
            }
            merged.Add(chunk);
        }
        return merged;
    }

    private static TextChunk CreateChunk(string fileName, string? location, string content) => new()
    {
        DocumentId = Guid.Empty,      // 由索引服务写入时绑定真实 DocumentId
        KnowledgeBaseId = Guid.Empty, // 同上
        Content = content,
        TokenCount = EstimateTokens(content),
        SourceLocation = location,
        DocumentName = fileName
    };

    /// <summary>
    /// 轻量 Token 估算：CJK 字符按 1，其余按 4 字符折 1，
    /// 与窗口代价（汉字 4、其它 1）同口径，保证估算值不会超过窗口上限。
    /// </summary>
    internal static int EstimateTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var cjk = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (IsCjk(c)) cjk++;
            else other++;
        }
        return cjk + (int)Math.Ceiling(other / 4.0);
    }

    private static bool IsCjk(char c) => c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF';
}