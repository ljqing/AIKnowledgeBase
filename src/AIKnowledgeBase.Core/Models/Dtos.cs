namespace AIKnowledgeBase.Core.Models;

/// <summary>解析后的文档：纯文本 + 按来源分页/标题组织的内容块。</summary>
public sealed record ParsedDocument
{
    public required string FileName { get; init; }
    public required string FullText { get; init; }
    public IReadOnlyList<SourceBlock> Blocks { get; init; } = Array.Empty<SourceBlock>();
}

/// <summary>带来源位置的内容块，页码或标题路径。</summary>
public sealed record SourceBlock
{
    public required string Text { get; init; }
    public string? Location { get; init; }
}

public sealed record ChunkOptions
{
    public int MaxTokens { get; init; } = 512;
    public int OverlapTokens { get; init; } = 50;

    /// <summary>
    /// 分块下限：低于该 token 数的碎片（页脚、孤立题号）尝试并入同来源的相邻块，
    /// 无法合并时仍单独保留，避免内容丢失。
    /// </summary>
    public int MinTokens { get; init; } = 8;
}

public sealed record SearchResult
{
    public required TextChunk Chunk { get; init; }
    public double Score { get; init; }
}

public sealed record RetrievalScope
{
    public IReadOnlyList<Guid> KnowledgeBaseIds { get; init; } = Array.Empty<Guid>();
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public int TopK { get; init; } = 5;

    /// <summary>
    /// 最低相关性门槛：低于该分数的片段不进入上下文，也不会显示为回答来源。
    /// null 表示使用检索器默认值（向量与关键词各自取默认阈值）；
    /// 显式传 0 可关闭过滤，保留"总是返回 TopK"的旧行为。
    /// </summary>
    public double? MinScore { get; init; }

    /// <summary>启用多查询扩展（MQE）：LLM 生成等价表述提高召回。默认关闭。</summary>
    public bool EnableMqe { get; init; }
    /// <summary>MQE 扩展查询数量。</summary>
    public int MqeExpansions { get; init; } = 2;
    /// <summary>启用假设文档嵌入（HyDE）：用 LLM 生成的假设答案做检索。默认关闭。</summary>
    public bool EnableHyde { get; init; }
    /// <summary>候选池放大倍数，扩展检索时按此倍数取候选再融合。</summary>
    public int CandidatePoolMultiplier { get; init; } = 4;

    /// <summary>
    /// 常规检索零命中时是否启动降级阶梯（放宽门槛 + 双路召回融合 + 查询精简）。
    /// 默认开启；显式设为 false 可保留旧的"零命中即空"行为。
    /// </summary>
    public bool AllowFallback { get; init; } = true;

    /// <summary>降级阶梯使用的最低分数；null 表示用检索器默认值。</summary>
    public double? RelaxedMinScore { get; init; }

    /// <summary>降级阶梯是否允许借用查询扩展器生成额外查询（有 LLM 调用成本）。默认开启。</summary>
    public bool AllowAutoExpansion { get; init; } = true;
}

public sealed record ChatRequest
{
    public required string Question { get; init; }
    public required IReadOnlyList<ChatMessage> History { get; init; }
    public required IReadOnlyList<SearchResult> Context { get; init; }
    public string? SystemPrompt { get; init; }
    /// <summary>开放给模型原生函数调用的工具定义；为空时按普通文本推理。</summary>
    public IReadOnlyList<ToolDefinition> Tools { get; init; } = Array.Empty<ToolDefinition>();
    /// <summary>原生函数调用选择策略（如 auto / none）；为空使用服务端默认值。</summary>
    public string? ToolChoice { get; init; }
}

public sealed record ChatMessage
{
    public required MessageRole Role { get; init; }
    public required string Content { get; init; }
    /// <summary>assistant 消息携带的原生工具调用请求。</summary>
    public IReadOnlyList<ToolInvocation> ToolCalls { get; init; } = Array.Empty<ToolInvocation>();
    /// <summary>tool 消息对应的调用 Id。</summary>
    public string? ToolCallId { get; init; }
    /// <summary>tool 消息对应的工具名（Ollama 等协议需要）。</summary>
    public string? ToolName { get; init; }
}

public sealed record ModelDownloadRequest
{
    public required string ModelTag { get; init; }
    /// <summary>直连下载源（GGUF 文件 URL）。为空时走 Ollama pull 仓库路径。</summary>
    public string? SourceUrl { get; init; }
    /// <summary>期望的 SHA-256（不含 sha256: 前缀），下载完成后比对；为空则跳过校验。</summary>
    public string? ExpectedSha256 { get; init; }
    public ModelKind Kind { get; init; } = ModelKind.Generate;
}

public sealed record DownloadProgress
{
    public required string ModelTag { get; init; }
    public double Percent { get; init; }
    public long BytesDownloaded { get; init; }
    public long TotalBytes { get; init; }
    public required string Stage { get; init; }
}

public sealed record InstalledModel
{
    public required string ModelTag { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
    /// <summary>Ollama 返回的 sha256 摘要，用于完整性校验记录。</summary>
    public string? Digest { get; init; }
}
