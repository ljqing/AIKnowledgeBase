namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;

/// <summary>下载状态持久化边界，便于测试时用内存实现替换。</summary>
public interface IModelDownloadStore
{
    Task UpsertAsync(DownloadedModel model, CancellationToken ct);

    Task<DownloadedModel?> GetAsync(string modelTag, CancellationToken ct);

    Task<IReadOnlyList<DownloadedModel>> ListAsync(CancellationToken ct);

    Task DeleteAsync(string modelTag, CancellationToken ct);
}
