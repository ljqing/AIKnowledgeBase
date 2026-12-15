namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Grpc.Core;
using Milvus.Client;

/// <summary>
/// 向量数据库：基于 Milvus 官方 C# SDK（gRPC）的分块向量存储与检索。
/// SQLite 仅保留原始向量备份（Chunks.Vector），用于历史数据迁移与缺失回填；
/// 向量写入、按知识库过滤与相似度检索由 Milvus 完成，服务不可用时由检索服务降级关键词检索。
/// </summary>
public sealed class MilvusVectorStore : IVectorStore, IDisposable
{
    private const string ChunkIdField = "chunk_id";
    private const string KnowledgeBaseField = "knowledge_base_id";
    private const string DocumentIdField = "document_id";
    private const string VectorField = "embedding";
    private const string IndexName = "embedding_idx";
    private const int IdMaxLength = 64;
    private const int InsertBatchSize = 100;

    private readonly AppDbContext _db;
    private readonly MilvusOptions _options;
    private readonly IAppLogger _log;
    private readonly SqliteVectorStore _raw;
    private readonly IMilvusGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private bool _initialized;
    private int _activeDimensions;

    public MilvusVectorStore(
        AppDbContext db,
        MilvusOptions options,
        IAppLogger? logger = null)
        : this(db, options, logger, new MilvusSdkGateway(options))
    {
    }

    internal MilvusVectorStore(
        AppDbContext db,
        MilvusOptions options,
        IAppLogger? logger,
        IMilvusGateway gateway)
    {
        _db = db;
        _options = options;
        _log = logger ?? NullAppLogger.Instance;
        _raw = new SqliteVectorStore(db);
        _gateway = gateway;
    }

    /// <summary>当前集合使用的向量维度；未初始化时为 0。</summary>
    public int Dimensions => _activeDimensions;

    public string Collection => _options.Collection;

    public async Task UpsertAsync(IReadOnlyList<TextChunk> chunks, IReadOnlyList<float[]> vectors, CancellationToken ct)
    {
        if (chunks.Count == 0) return;
        if (vectors.Count != chunks.Count)
            throw new ArgumentException(Texts.Get("milvusvector.0402"));

        var dim = vectors.FirstOrDefault(v => v.Length > 0)?.Length ?? 0;
        if (dim == 0) return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureReadyCoreAsync(dim, ct).ConfigureAwait(false);

            var rows = new List<MilvusVectorRow>(chunks.Count);
            for (var i = 0; i < chunks.Count; i++)
            {
                var vector = vectors[i];
                if (vector.Length == 0 || vector.Length != _activeDimensions) continue;
                rows.Add(new MilvusVectorRow(
                    chunks[i].Id.ToString(),
                    chunks[i].KnowledgeBaseId.ToString(),
                    chunks[i].DocumentId.ToString(),
                    vector));
            }

            foreach (var batch in rows.Chunk(InsertBatchSize))
            {
                ct.ThrowIfCancellationRequested();
                await UpsertCoreAsync(batch, ct).ConfigureAwait(false);
            }

            // Milvus 写成功后再落本地原始向量：写入失败时回填任务凭 Chunks.Vector 为空发现并重试
            await _raw.UpsertAsync(chunks, vectors, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        float[] query, int topK, Guid? knowledgeBaseId, CancellationToken ct)
    {
        if (query.Length == 0 || topK <= 0) return Array.Empty<SearchResult>();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureReadyCoreAsync(query.Length, ct).ConfigureAwait(false);

            var searchResults = await CallAsync("Search", token => _gateway.SearchAsync(
                _options.Collection,
                VectorField,
                query,
                topK,
                knowledgeBaseId.HasValue
                    ? $"{KnowledgeBaseField} == \"{knowledgeBaseId.Value}\""
                    : null,
                token), ct).ConfigureAwait(false);

            var hits = searchResults
                .Select(hit => (hit.Id, Score: Math.Clamp(hit.Score, -1f, 1f)))
                .ToList();

            if (hits.Count == 0) return Array.Empty<SearchResult>();

            var ids = hits
                .Select(h => Guid.TryParse(h.Id, out var g) ? g : (Guid?)null)
                .Where(g => g.HasValue)
                .Select(g => g!.Value)
                .Distinct()
                .ToList();
            var chunks = await LoadChunksAsync(ids, ct).ConfigureAwait(false);

            var results = new List<SearchResult>(hits.Count);
            foreach (var (id, score) in hits)
            {
                if (!Guid.TryParse(id, out var chunkId) || !chunks.TryGetValue(chunkId, out var chunk)) continue;
                results.Add(new SearchResult { Chunk = chunk, Score = score });
            }
            return results;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteByDocumentAsync(Guid documentId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                if (await HasCollectionCoreAsync(ct).ConfigureAwait(false))
                    await DeleteByFilterCoreAsync($"{DocumentIdField} == \"{documentId}\"", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Milvus 暂不可用时不阻断本地删除；残留向量按文档 ID 过滤不会被检索到，后续可整库重建清理
                _log.Warn("Milvus", Texts.Get("log.milvus.deleteFailed"), ex);
            }

            await _raw.DeleteByDocumentAsync(documentId, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>删除并重建 Milvus 集合，把 SQLite 中保存的原始向量全量导入；返回导入条数。</summary>
    public async Task<int> RebuildAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dim = _options.Dimensions > 0 ? _options.Dimensions : DetectDimensionFromChunks();
            if (dim <= 0) dim = _activeDimensions;
            if (dim <= 0) return 0;

            if (await HasCollectionCoreAsync(ct).ConfigureAwait(false))
                await DropCollectionCoreAsync(ct).ConfigureAwait(false);
            await CreateCollectionCoreAsync(dim, ct).ConfigureAwait(false);
            _activeDimensions = dim;
            _initialized = true;
            await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            var imported = await ImportFromChunksCoreAsync(ct).ConfigureAwait(false);
            _log.Info("Milvus", Texts.Format("log.milvus.rebuilt", _options.Collection, imported));
            return imported;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gateway.Dispose();
        _gate.Dispose();
    }

    private async Task EnsureReadyCoreAsync(int incomingDimension, CancellationToken ct)
    {
        var desired = _options.Dimensions > 0 ? _options.Dimensions : incomingDimension;
        if (desired <= 0) return;
        if (_initialized && _activeDimensions == desired) return;

        if (!await HasCollectionCoreAsync(ct).ConfigureAwait(false))
        {
            await CreateCollectionCoreAsync(desired, ct).ConfigureAwait(false);
            _activeDimensions = desired;
            _initialized = true;
            await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            var imported = await ImportFromChunksCoreAsync(ct).ConfigureAwait(false);
            _log.Info("Milvus", Texts.Format("log.milvus.collectionCreated",
                _options.Collection, desired, imported));
            return;
        }

        var existing = await DescribeDimensionCoreAsync(ct).ConfigureAwait(false);
        if (existing > 0 && existing != desired)
        {
            _log.Info("Milvus", Texts.Format("log.milvus.dimensionChanged", existing, desired));
            await DropCollectionCoreAsync(ct).ConfigureAwait(false);
            await CreateCollectionCoreAsync(desired, ct).ConfigureAwait(false);
            _activeDimensions = desired;
            _initialized = true;
            await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
            var imported = await ImportFromChunksCoreAsync(ct).ConfigureAwait(false);
            _log.Info("Milvus", Texts.Format("log.milvus.collectionRebuilt", _options.Collection, imported));
            return;
        }

        _activeDimensions = existing > 0 ? existing : desired;
        _initialized = true;
        await EnsureLoadedCoreAsync(ct).ConfigureAwait(false);
        _log.Info("Milvus", Texts.Format("log.milvus.connected",
            _options.Endpoint, _options.Collection, _activeDimensions));
    }

    private async Task<bool> HasCollectionCoreAsync(CancellationToken ct)
        => await CallAsync("HasCollection", token =>
            _gateway.HasCollectionAsync(_options.Collection, token), ct).ConfigureAwait(false);

    private async Task CreateCollectionCoreAsync(int dimensions, CancellationToken ct)
    {
        var fields = new MilvusFieldSpec[]
        {
            new(ChunkIdField, IsPrimaryKey: true, IsVector: false, IdMaxLength),
            new(KnowledgeBaseField, IsPrimaryKey: false, IsVector: false, IdMaxLength),
            new(DocumentIdField, IsPrimaryKey: false, IsVector: false, IdMaxLength),
            new(VectorField, IsPrimaryKey: false, IsVector: true, dimensions)
        };
        await CallAsync("CreateCollection", token =>
            _gateway.CreateCollectionAsync(
                _options.Collection, fields, VectorField, IndexName, token), ct).ConfigureAwait(false);
    }

    private async Task<int> DescribeDimensionCoreAsync(CancellationToken ct)
        => await CallAsync("DescribeCollection", token =>
            _gateway.DescribeDimensionAsync(_options.Collection, VectorField, token), ct).ConfigureAwait(false);

    private async Task EnsureLoadedCoreAsync(CancellationToken ct)
        => await CallAsync("LoadCollection", token =>
            _gateway.LoadCollectionAsync(_options.Collection, token), ct).ConfigureAwait(false);

    private async Task DropCollectionCoreAsync(CancellationToken ct)
        => await CallAsync("DropCollection", token =>
            _gateway.DropCollectionAsync(_options.Collection, token), ct).ConfigureAwait(false);

    private async Task UpsertCoreAsync(IReadOnlyList<MilvusVectorRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        await CallAsync("Upsert", token =>
            _gateway.UpsertAsync(_options.Collection, rows, token), ct).ConfigureAwait(false);
    }

    private async Task DeleteByFilterCoreAsync(string filter, CancellationToken ct)
        => await CallAsync("Delete", token =>
            _gateway.DeleteAsync(_options.Collection, filter, token), ct).ConfigureAwait(false);

    private async Task<int> ImportFromChunksCoreAsync(CancellationToken ct)
    {
        var expectedBytes = _activeDimensions * sizeof(float);
        if (expectedBytes <= 0) return 0;

        var rows = new List<MilvusVectorRow>();
        await using (var cmd = _db.Connection.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, KnowledgeBaseId, DocumentId, Vector FROM Chunks WHERE Vector IS NOT NULL;";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.IsDBNull(3)) continue;
                var blob = (byte[])reader.GetValue(3);
                if (blob.Length != expectedBytes) continue;
                var vector = SqliteVectorStore.Deserialize(blob);
                if (vector.Length != _activeDimensions) continue;
                rows.Add(new MilvusVectorRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    vector));
            }
        }

        var imported = 0;
        foreach (var batch in rows.Chunk(InsertBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            await UpsertCoreAsync(batch, ct).ConfigureAwait(false);
            imported += batch.Length;
        }
        return imported;
    }

    private async Task<Dictionary<Guid, TextChunk>> LoadChunksAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var map = new Dictionary<Guid, TextChunk>();
        if (ids.Count == 0) return map;

        await using var cmd = _db.Connection.CreateCommand();
        var names = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$id" + i;
            names.Add(name);
            cmd.Parameters.AddWithValue(name, ids[i].ToString());
        }
        cmd.CommandText =
            "SELECT Id, DocumentId, KnowledgeBaseId, Content, TokenCount, SourceLocation, DocumentName " +
            $"FROM Chunks WHERE Id IN ({string.Join(", ", names)});";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var chunk = new TextChunk
            {
                Id = Guid.TryParse(reader.GetString(0), out var id) ? id : Guid.Empty,
                DocumentId = Guid.TryParse(reader.GetString(1), out var docId) ? docId : Guid.Empty,
                KnowledgeBaseId = Guid.TryParse(reader.GetString(2), out var kbId) ? kbId : Guid.Empty,
                Content = reader.GetString(3),
                TokenCount = reader.GetInt32(4),
                SourceLocation = reader.IsDBNull(5) ? "" : reader.GetString(5),
                DocumentName = reader.IsDBNull(6) ? "" : reader.GetString(6)
            };
            if (chunk.Id != Guid.Empty) map[chunk.Id] = chunk;
        }
        return map;
    }

    private int DetectDimensionFromChunks()
    {
        if (_options.Dimensions > 0) return _options.Dimensions;
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT Vector FROM Chunks WHERE Vector IS NOT NULL LIMIT 1;";
        if (cmd.ExecuteScalar() is not byte[] blob || blob.Length == 0) return 0;
        return blob.Length % sizeof(float) == 0 ? blob.Length / sizeof(float) : 0;
    }

    private async Task<T> CallAsync<T>(
        string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
        try
        {
            return await call(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new InvalidOperationException(
                Texts.Format("milvusvector.0403", _options.Endpoint, ex.Message), ex);
        }
        catch (RpcException ex) when (IsUnavailable(ex.Status.StatusCode))
        {
            throw new InvalidOperationException(
                Texts.Format("milvusvector.0403", _options.Endpoint,
                    string.IsNullOrWhiteSpace(ex.Status.Detail) ? ex.Message : ex.Status.Detail), ex);
        }
        catch (RpcException ex)
        {
            throw new InvalidOperationException(
                Texts.Format("milvusvector.0400", operation,
                    string.IsNullOrWhiteSpace(ex.Status.Detail) ? ex.Message : ex.Status.Detail), ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                Texts.Format("milvusvector.0403", _options.Endpoint, ex.Message), ex);
        }
        catch (MilvusException ex)
        {
            throw new InvalidOperationException(
                Texts.Format("milvusvector.0400", operation, ex.Message), ex);
        }
    }

    private async Task CallAsync(string operation, Func<CancellationToken, Task> call, CancellationToken ct)
    {
        await CallAsync<object?>(operation, async token =>
        {
            await call(token).ConfigureAwait(false);
            return null;
        }, ct).ConfigureAwait(false);
    }

    private static bool IsUnavailable(StatusCode code)
        => code is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Cancelled;

}
