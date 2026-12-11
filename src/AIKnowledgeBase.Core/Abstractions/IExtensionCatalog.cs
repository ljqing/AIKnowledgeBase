namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>
/// 技能目录：技能的增删改查，以及把启用中的技能拼成 system prompt 片段。
/// 片段为空表示当前没有任何启用技能，调用方无需额外判断。
/// </summary>
public interface ISkillCatalog
{
    Task<IReadOnlyList<SkillDefinition>> ListAsync(CancellationToken ct = default);

    /// <summary>新建或按 Id 覆盖更新。</summary>
    Task SaveAsync(SkillDefinition skill, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>启用技能的提示词片段；没有启用项时返回空串。</summary>
    Task<string> BuildPromptAsync(CancellationToken ct = default);
}

/// <summary>MCP 服务器配置的持久化存储。</summary>
public interface IMcpServerStore
{
    Task<IReadOnlyList<McpServerDefinition>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(McpServerDefinition server, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}