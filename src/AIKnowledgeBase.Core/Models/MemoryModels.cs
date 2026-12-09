namespace AIKnowledgeBase.Core.Models;

/// <summary>记忆类型：对齐 Hello-Agents 第八章的四层记忆架构。</summary>
public enum MemoryKind
{
    /// <summary>工作记忆：会话内临时信息，容量有限 + TTL。</summary>
    Working,
    /// <summary>情景记忆：具体的交互事件与经历，长期持久化。</summary>
    Episodic,
    /// <summary>语义记忆：抽象的事实、偏好与规则。</summary>
    Semantic,
    /// <summary>感知记忆：图片/音频/扫描件等多模态信息。</summary>
    Perceptual
}

/// <summary>遗忘策略。</summary>
public enum ForgetStrategy
{
    ImportanceBased,
    TimeBased,
    CapacityBased
}

/// <summary>标准化记忆项。所有类型共用同一数据结构，差异在存储与评分逻辑。</summary>
public sealed record MemoryItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public MemoryKind Kind { get; init; } = MemoryKind.Working;
    public required string Content { get; init; }
    /// <summary>重要程度 0..1，影响评分、整合与遗忘。</summary>
    public double Importance { get; init; } = 0.5;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset LastAccessedAt { get; init; } = DateTimeOffset.Now;
    public int AccessCount { get; init; }
    /// <summary>所属会话；工作记忆按会话隔离。</summary>
    public Guid? SessionId { get; init; }
    /// <summary>模态：image / audio / pdf；仅感知记忆使用。</summary>
    public string? Modality { get; init; }
    /// <summary>原始数据文件路径。</summary>
    public string? RawDataPath { get; init; }
    /// <summary>语义记忆知识类型：factual / preference / rule。</summary>
    public string? KnowledgeType { get; init; }
    /// <summary>已整合到的目标类型，避免重复提升。</summary>
    public MemoryKind? ConsolidatedTo { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();

    public MemoryItem Touch() => this with
    {
        LastAccessedAt = DateTimeOffset.Now,
        AccessCount = AccessCount + 1
    };
}

/// <summary>记忆检索过滤条件。</summary>
public sealed record MemoryQuery
{
    public required string Query { get; init; }
    public int Limit { get; init; } = 5;
    public IReadOnlyList<MemoryKind>? Kinds { get; init; }
    public Guid? SessionId { get; init; }
    public double MinImportance { get; init; } = 0.1;
    public string? Modality { get; init; }
    public string? KnowledgeType { get; init; }
}

/// <summary>记忆评分结果，Score 为最终排序分。</summary>
public sealed record MemoryHit
{
    public required MemoryItem Item { get; init; }
    public double Score { get; init; }
}

/// <summary>记忆系统配置。</summary>
public sealed record MemoryConfig
{
    public int WorkingMemoryCapacity { get; init; } = 50;
    /// <summary>工作记忆 TTL（分钟）。</summary>
    public int WorkingMemoryTtlMinutes { get; init; } = 60;
    /// <summary>工作记忆半衰期（分钟），用于时间衰减。</summary>
    public double WorkingHalfLifeMinutes { get; init; } = 30;
    public double ConsolidateToEpisodicThreshold { get; init; } = 0.7;
    public double ConsolidateToSemanticThreshold { get; init; } = 0.8;
    /// <summary>是否把对话自动写入记忆。</summary>
    public bool AutoRecord { get; init; } = true;
}
