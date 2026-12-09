namespace AIKnowledgeBase.Core.Models;

/// <summary>知识库主表，聚合一组文档与独立索引。</summary>
public sealed record KnowledgeBase
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>导入的文档。FileHash 用于增量索引去重。</summary>
public sealed record Document
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid KnowledgeBaseId { get; init; }
    public required string FileName { get; init; }
    public required string FilePath { get; init; }
    public string? FileHash { get; set; }
    public DocumentStatus Status { get; set; } = DocumentStatus.Pending;
    public string? ErrorMessage { get; set; }
    public int ChunkCount { get; set; }
    public DateTimeOffset IndexedAt { get; set; }
}

/// <summary>文本片段。SourceLocation 保存页码/标题路径用于引用溯源。</summary>
public sealed record TextChunk
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid DocumentId { get; init; }
    public required Guid KnowledgeBaseId { get; init; }
    public required string Content { get; init; }
    public int TokenCount { get; init; }
    public string? SourceLocation { get; init; }
    public string? DocumentName { get; init; }
}

public sealed record Conversation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Title { get; init; }
    public EngineKind EngineKind { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed record Message
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ConversationId { get; init; }
    public required MessageRole Role { get; init; }
    public required string Content { get; init; }
    /// <summary>引用来源 JSON，元素为文档名 + 来源位置。</summary>
    public string? CitationsJson { get; init; }
    /// <summary>本条回答使用的范式。旧记录为空，按 Direct 处理。</summary>
    public AgentMode? AgentMode { get; init; }
    /// <summary>Agent 轨迹步骤 JSON（AgentStepDto 数组），仅 Assistant 回答有值。</summary>
    public string? StepsJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>应用内下载的模型记录。</summary>
public sealed record DownloadedModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string ModelTag { get; init; }
    public required string DisplayName { get; init; }
    public ModelKind Kind { get; init; }
    public string? SourceUrl { get; init; }
    public long SizeBytes { get; init; }
    public string? LocalPath { get; init; }
    public DownloadStatus Status { get; set; }
    public string? Digest { get; init; }
    public DateTimeOffset DownloadedAt { get; set; }
}

public sealed record ProviderConfig
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string ProviderType { get; init; }
    public required string DisplayName { get; init; }
    public string? BaseUrl { get; init; }
    /// <summary>加密后的 API Key，实际明文存系统凭据存储。</summary>
    public string? ApiKeyEncrypted { get; init; }
    public string? DefaultModel { get; init; }
    public bool IsDefault { get; init; }
}
