namespace AIKnowledgeBase.Infrastructure.AI;

using Grpc.Net.Client;
using Milvus.Client;

internal readonly record struct MilvusAuth(string? Username, string? Password, string? ApiKey);

internal sealed record MilvusFieldSpec(string Name, bool IsPrimaryKey, bool IsVector, int Size);

internal sealed record MilvusVectorRow(string ChunkId, string KnowledgeBaseId, string DocumentId, float[] Vector);

internal sealed record MilvusSearchHit(string Id, float Score);

/// <summary>Milvus 操作抽象：生产实现为官方 C# SDK（gRPC），测试可替换为内存实现。</summary>
internal interface IMilvusGateway : IDisposable
{
    Task<bool> HasCollectionAsync(string collection, CancellationToken ct);
    Task CreateCollectionAsync(
        string collection,
        IReadOnlyList<MilvusFieldSpec> fields,
        string vectorField,
        string indexName,
        CancellationToken ct);
    Task<int> DescribeDimensionAsync(string collection, string vectorField, CancellationToken ct);
    Task LoadCollectionAsync(string collection, CancellationToken ct);
    Task DropCollectionAsync(string collection, CancellationToken ct);
    Task UpsertAsync(string collection, IReadOnlyList<MilvusVectorRow> rows, CancellationToken ct);
    Task DeleteAsync(string collection, string expression, CancellationToken ct);
    Task<IReadOnlyList<MilvusSearchHit>> SearchAsync(
        string collection,
        string vectorField,
        float[] query,
        int topK,
        string? expression,
        CancellationToken ct);
}

/// <summary>基于官方 Milvus.Client SDK（gRPC）的网关实现。</summary>
internal sealed class MilvusSdkGateway : IMilvusGateway
{
    private readonly MilvusClient _client;
    private readonly GrpcChannel _channel;

    public MilvusSdkGateway(MilvusOptions options)
    {
        (_client, _channel) = CreateClient(options);
    }

    public async Task<bool> HasCollectionAsync(string collection, CancellationToken ct)
        => await _client.HasCollectionAsync(collection, 0, ct).ConfigureAwait(false);

    public async Task CreateCollectionAsync(
        string collection,
        IReadOnlyList<MilvusFieldSpec> fields,
        string vectorField,
        string indexName,
        CancellationToken ct)
    {
        var schema = fields.Select(field => field.IsVector
            ? FieldSchema.CreateFloatVector(field.Name, field.Size)
            : FieldSchema.CreateVarchar(field.Name, field.Size, isPrimaryKey: field.IsPrimaryKey)).ToArray();

        await _client.CreateCollectionAsync(collection, schema, cancellationToken: ct).ConfigureAwait(false);
        await _client.GetCollection(collection).CreateIndexAsync(
            vectorField,
            IndexType.AutoIndex,
            SimilarityMetricType.Cosine,
            indexName: indexName,
            cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<int> DescribeDimensionAsync(string collection, string vectorField, CancellationToken ct)
    {
        var description = await _client.GetCollection(collection).DescribeAsync(ct).ConfigureAwait(false);
        var field = description.Schema?.Fields?
            .FirstOrDefault(f => string.Equals(f.Name, vectorField, StringComparison.Ordinal));
        return field?.Dimension ?? 0;
    }

    public async Task LoadCollectionAsync(string collection, CancellationToken ct)
        => await _client.GetCollection(collection).LoadAsync(cancellationToken: ct).ConfigureAwait(false);

    public async Task DropCollectionAsync(string collection, CancellationToken ct)
        => await _client.GetCollection(collection).DropAsync(ct).ConfigureAwait(false);

    public async Task UpsertAsync(string collection, IReadOnlyList<MilvusVectorRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var fieldData = new FieldData[]
        {
            FieldData.CreateVarChar("chunk_id", rows.Select(r => r.ChunkId).ToList()),
            FieldData.CreateVarChar("knowledge_base_id", rows.Select(r => r.KnowledgeBaseId).ToList()),
            FieldData.CreateVarChar("document_id", rows.Select(r => r.DocumentId).ToList()),
            FieldData.CreateFloatVector(
                "embedding", rows.Select(r => (ReadOnlyMemory<float>)r.Vector).ToList())
        };
        await _client.GetCollection(collection)
            .UpsertAsync(fieldData, cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string collection, string expression, CancellationToken ct)
        => await _client.GetCollection(collection)
            .DeleteAsync(expression, cancellationToken: ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<MilvusSearchHit>> SearchAsync(
        string collection,
        string vectorField,
        float[] query,
        int topK,
        string? expression,
        CancellationToken ct)
    {
        var parameters = new SearchParameters();
        if (!string.IsNullOrEmpty(expression)) parameters.Expression = expression;

        var results = await _client.GetCollection(collection).SearchAsync(
            vectorField,
            new ReadOnlyMemory<float>[] { query },
            SimilarityMetricType.Cosine,
            topK,
            parameters,
            ct).ConfigureAwait(false);

        var hits = new List<MilvusSearchHit>();
        if (results is null || results.NumQueries <= 0) return hits;
        foreach (var hit in results.GetHits(0))
        {
            var id = hit.Id switch
            {
                string text => text,
                Guid guid => guid.ToString(),
                _ => hit.Id?.ToString()
            };
            if (string.IsNullOrWhiteSpace(id)) continue;
            hits.Add(new MilvusSearchHit(id, hit.Score));
        }
        return hits;
    }

    public void Dispose()
    {
        _client.Dispose();
        _channel.Dispose();
    }

    /// <summary>解析配置令牌：含冒号视为自建鉴权 user:password，否则视为 Zilliz Cloud API Key。</summary>
    internal static MilvusAuth ResolveAuth(string? token)
    {
        var value = token?.Trim() ?? "";
        if (value.Length == 0) return new MilvusAuth(null, null, null);
        var separator = value.IndexOf(':');
        return separator > 0
            ? new MilvusAuth(value[..separator], value[(separator + 1)..], null)
            : new MilvusAuth(null, null, value);
    }

    private static (MilvusClient Client, GrpcChannel Channel) CreateClient(MilvusOptions options)
    {
        var endpointText = string.IsNullOrWhiteSpace(options.Endpoint)
            ? "http://localhost:19530" : options.Endpoint.Trim();
        var endpoint = new Uri(endpointText);
        var database = string.IsNullOrWhiteSpace(options.Database) ? "default" : options.Database.Trim();
        var auth = ResolveAuth(options.Token);
        var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                // 本机 Milvus 的 h2c 连接不能被系统 HTTP 代理接管
                UseProxy = !endpoint.IsLoopback,
                EnableMultipleHttp2Connections = true
            }
        });

        if (auth.Username is not null)
        {
            // 自建 Milvus 开启鉴权时配置为 user:password
            return (new MilvusClient(
                channel,
                username: auth.Username,
                password: auth.Password ?? "",
                database: database), channel);
        }

        if (auth.ApiKey is not null)
        {
            // Zilliz Cloud 使用 API Key
            return (new MilvusClient(channel, apiKey: auth.ApiKey, database: database), channel);
        }

        return (new MilvusClient(channel, database: database), channel);
    }
}
