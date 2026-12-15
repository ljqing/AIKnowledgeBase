namespace AIKnowledgeBase.Infrastructure.AI;

/// <summary>Milvus 连接与集合配置。</summary>
public sealed record MilvusOptions
{
    /// <summary>Milvus gRPC 端点，如 http://localhost:19530。</summary>
    public string Endpoint { get; init; } = "http://localhost:19530";
    /// <summary>访问令牌；自建开启鉴权时为 user:password，Zilliz Cloud 为 API Key。</summary>
    public string Token { get; init; } = "";
    /// <summary>数据库名。</summary>
    public string Database { get; init; } = "default";
    /// <summary>分块向量集合名。</summary>
    public string Collection { get; init; } = "aikb_chunk_vectors";
    /// <summary>向量维度；0 表示从第一条向量自动推断。</summary>
    public int Dimensions { get; init; }
    /// <summary>单次请求超时秒数。</summary>
    public int TimeoutSeconds { get; init; } = 5;
}
