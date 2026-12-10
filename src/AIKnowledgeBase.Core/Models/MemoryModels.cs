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
    /// <summary>
    /// 记忆内容的向量表示（长期记忆用于语义召回）。为空表示尚未生成，
    /// 检索时该条只能靠词法评分命中；工作记忆不使用向量。
    /// </summary>
    public float[]? Vector { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();

    public MemoryItem Touch() => Touch(DateTimeOffset.Now);

    /// <summary>按指定时刻刷新访问时间（检索侧可注入时间，便于 TTL 与衰减的一致性验证）。</summary>
    public MemoryItem Touch(DateTimeOffset now) => this with
    {
        LastAccessedAt = now,
        AccessCount = AccessCount + 1
    };
}

/// <summary>记忆检索过滤条件。</summary>
public sealed record MemoryQuery
{
    public required string Query { get; init; }
    public int Limit { get; init; } = 5;
    public IReadOnlyList<MemoryKind>? Kinds { get; init; }
    /// <summary>
    /// 当前会话。仅用于工作记忆隔离，以及给同会话的长期记忆一点排序加成；
    /// 长期记忆本身跨会话可见，否则换个会话就"失忆"。
    /// </summary>
    public Guid? SessionId { get; init; }
    public double MinImportance { get; init; } = 0.1;
    /// <summary>
    /// 相关性门槛。低于此值的命中视为无关，不返回。
    /// 情景记忆带近因加成，若不做门槛，任何新记忆都会挤进提示词。
    /// </summary>
    public double MinScore { get; init; } = 0.15;
    /// <summary>向量余弦低于此值时不计入语义相关性（不同嵌入模型可调）。</summary>
    public double MinVectorSimilarity { get; init; } = 0.5;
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
    /// <summary>情景记忆近因性半衰期（天）。长期记忆不该一周就衰减到零。</summary>
    public double EpisodicHalfLifeDays { get; init; } = 30;
    /// <summary>同一会话内的记忆命中加成系数（1.0 表示不加成）。</summary>
    public double SameSessionBoost { get; init; } = 1.1;
    public double ConsolidateToEpisodicThreshold { get; init; } = 0.7;
    public double ConsolidateToSemanticThreshold { get; init; } = 0.8;
    /// <summary>是否把对话自动写入记忆。</summary>
    public bool AutoRecord { get; init; } = true;
}
