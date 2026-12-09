namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>把解析后的文档切分为可向量化的片段，保留来源位置用于引用溯源。</summary>
public interface ITextChunker
{
    IReadOnlyList<TextChunk> Chunk(ParsedDocument doc, ChunkOptions options);
}
