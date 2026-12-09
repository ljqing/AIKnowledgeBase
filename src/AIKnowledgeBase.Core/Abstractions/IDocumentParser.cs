namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>按扩展名把文档解析为纯文本与来源元数据。</summary>
public interface IDocumentParser
{
    bool CanParse(string extension);

    Task<ParsedDocument> ParseAsync(string filePath, CancellationToken ct);
}
