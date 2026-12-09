namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>检索编排：问题向量化 + 相似度检索 + 可选重排序。</summary>
public interface IRetrievalService
{
    Task<IReadOnlyList<SearchResult>> RetrieveAsync(
        string question,
        RetrievalScope scope,
        CancellationToken ct);
}
