namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 文本切分：按来源块（段落/页码）聚合，按 Token 上限切分，块间带重叠，保留来源位置。
/// Token 用轻量估算（中文按字符、英文按 4 字符/词），避免引入分词器依赖。
/// </summary>
public sealed class TextChunker : ITextChunker
{
    public IReadOnlyList<TextChunk> Chunk(ParsedDocument doc, ChunkOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var max = Math.Max(32, options.MaxTokens);
        var overlap = Math.Clamp(options.OverlapTokens, 0, max / 2);
        var result = new List<TextChunk>();

        foreach (var block in doc.Blocks)
        {
            var text = block.Text.Trim();
            if (text.Length == 0) continue;

            // 估算 token 上限对应的字符窗口（混合中英文取折中：每 token 约 1.5 字符）
            var maxChars = Math.Max(64, (int)(max * 1.5));
            var overlapChars = (int)(overlap * 1.5);

            if (text.Length <= maxChars)
            {
                result.Add(CreateChunk(doc.FileName, block.Location, text));
                continue;
            }

            var start = 0;
            while (start < text.Length)
            {
                var end = Math.Min(start + maxChars, text.Length);
                var piece = text[start..end];

                // 尽量在句末/标点处收尾，提升语义完整性
                if (end < text.Length)
                    piece = TrimToSentenceBoundary(piece);

                if (piece.Trim().Length > 0)
                    result.Add(CreateChunk(doc.FileName, block.Location, piece.Trim()));

                if (end >= text.Length) break;
                start = Math.Max(start + 1, end - overlapChars);
            }
        }

        // 无来源块时退化为整篇切分
        if (result.Count == 0 && !string.IsNullOrWhiteSpace(doc.FullText))
        {
            var pseudo = new ParsedDocument
            {
                FileName = doc.FileName,
                FullText = doc.FullText,
                Blocks = new[] { new SourceBlock { Text = doc.FullText, Location = null } }
            };
            return Chunk(pseudo, options);
        }

        return result;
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

    /// <summary>在窗口内寻找最后一个句末标点，避免把句子拦腰截断。</summary>
    private static string TrimToSentenceBoundary(string text)
    {
        var chars = new[] { '。', '！', '？', '；', '.', '!', '?', ';', '\n' };
        for (var i = text.Length - 1; i >= Math.Max(1, text.Length / 2); i--)
        {
            if (Array.IndexOf(chars, text[i]) >= 0)
                return text[..(i + 1)];
        }
        return text;
    }

    /// <summary>轻量 Token 估算：CJK 字符按 1，其余按空白词数 + 长词拆分。</summary>
    internal static int EstimateTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var cjk = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c >= 0x4E00 && c <= 0x9FFF) cjk++;
            else other++;
        }
        return cjk + (int)Math.Ceiling(other / 4.0);
    }
}
