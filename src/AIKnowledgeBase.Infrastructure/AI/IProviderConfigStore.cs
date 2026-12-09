namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;

/// <summary>在线 Provider 配置持久化边界。</summary>
public interface IProviderConfigStore
{
    Task<IReadOnlyList<ProviderConfig>> ListAsync(CancellationToken ct);

    Task<ProviderConfig?> GetByIdAsync(Guid id, CancellationToken ct);

    Task<ProviderConfig?> GetDefaultAsync(CancellationToken ct);

    Task UpsertAsync(ProviderConfig config, CancellationToken ct);

    Task DeleteAsync(Guid id, CancellationToken ct);
}
