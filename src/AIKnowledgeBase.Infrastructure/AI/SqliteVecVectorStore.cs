namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text.RegularExpressions;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using AIKnowledgeBase.Core;

/// <summary>
/// 本地向量数据库：基于 sqlite-vec（vec0 虚拟表）的精确 KNN 检索。
/// 向量索引独立于 Chunks 表存放，支持按知识库元数据过滤、动态维度与旧数据迁移。
/// 扩展不可用时自动降级为纯托管扫描（SqliteVectorStore），保证应用跨平台可用。
/// </summary>
public sealed class SqliteVecVectorStore : IVectorStore
{
    private const string TableName = "ChunkVectors";

    private readonly AppDbContext _db;
    private readonly int _configuredDimensions;
    private readonly SqliteVectorStore _fallback;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private bool _initialized;
    private int _activeDimensions;

    /// <param name="db">共享的 SQLite 上下文（已尝试加载 sqlite-vec）。</param>
    /// <param name="dimensions">向量维度；0 表示从第一条数据自动推断。</param>
    public SqliteVecVectorStore(AppDbContext db, int dimensions = 0)
    {
        _db = db;
        _configuredDimensions = Math.Max(0, dimensions);
        _fallback = new SqliteVectorStore(db);
    }

    /// <summary>是否正在使用 sqlite-vec 原生索引（false 表示降级扫描）。</summary>
    public bool IsNativeIndex => _db.VectorExtensionAvailable;

    /// <summary>当前索引维度；未初始化时为 0。</summary>
    public int Dimensions => _activeDimensions;

    /// <summary>扩展加载失败原因。</summary>
    public string? DegradationReason => _db.VectorExtensionError;

    public async Task UpsertAsync(
        IReadOnlyList<TextChunk> chunks,
        IReadOnlyList<float[]> vectors,
        CancellationToken ct)
    {
        if (chunks.Count == 0) return;
        if (vectors.Count != chunks.Count)
            throw new ArgumentException(Texts.Get("sqlitevecvector.0239"));

        // 原始向量始终写回 Chunks.Vector：可供迁移、重建索引以及降级路径使用。
        await _fallback.UpsertAsync(chunks, vectors, ct);

        if (!IsNativeIndex) return;

        var dim = vectors.FirstOrDefault(v => v.Length > 0)?.Length ?? 0;
        if (dim == 0) return;

        await EnsureReadyAsync(dim, ct);
        await _gate.WaitAsync(ct);
        try
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var vector = vectors[i];
                if (vector.Length == 0 || vector.Length != _activeDimensions) continue;

                await using var cmd = _db.Connection.CreateCommand();
                cmd.CommandText = $"""
                    DELETE FROM {TableName} WHERE chunk_id = $id;
                    INSERT INTO {TableName}(chunk_id, knowledge_base_id, embedding)
                    VALUES ($id, $kb, vec_f32($vec));
                    """;
                cmd.Parameters.AddWithValue("$id", chunks[i].Id.ToString());
                cmd.Parameters.AddWithValue("$kb", chunks[i].KnowledgeBaseId.ToString());
                cmd.Parameters.AddWithValue("$vec", SqliteVectorStore.Serialize(vector));
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        float[] query,
        int topK,
        Guid? knowledgeBaseId,
        CancellationToken ct)
    {
        if (!IsNativeIndex || query.Length == 0 || topK <= 0)
            return await _fallback.SearchAsync(query, topK, knowledgeBaseId, ct);

        await EnsureReadyAsync(query.Length, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var sql = $"""
                SELECT v.chunk_id, v.distance,
                       c.DocumentId, c.KnowledgeBaseId, c.Content, c.TokenCount,
                       c.SourceLocation, c.DocumentName
                FROM (
                    SELECT chunk_id, distance
                    FROM {TableName}
                    WHERE {(knowledgeBaseId.HasValue ? "knowledge_base_id = $kb AND " : "")}
                          embedding MATCH vec_f32($q) AND k = {Math.Max(1, topK)}
                    ORDER BY distance
                ) v
                INNER JOIN Chunks c ON c.Id = v.chunk_id
                ORDER BY v.distance;
                """;

            await using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$q", SqliteVectorStore.Serialize(query));
            if (knowledgeBaseId.HasValue)
                cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.Value.ToString());

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var results = new List<SearchResult>(topK);
            while (await reader.ReadAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                var distance = reader.GetDouble(reader.GetOrdinal("distance"));
                results.Add(new SearchResult
                {
                    Chunk = new TextChunk
                    {
                        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("chunk_id"))),
                        DocumentId = Guid.Parse(reader.GetString(reader.GetOrdinal("DocumentId"))),
                        KnowledgeBaseId = Guid.Parse(reader.GetString(reader.GetOrdinal("KnowledgeBaseId"))),
                        Content = reader.GetString(reader.GetOrdinal("Content")),
                        TokenCount = reader.GetInt32(reader.GetOrdinal("TokenCount")),
                        SourceLocation = reader.IsDBNull(reader.GetOrdinal("SourceLocation"))
                            ? null : reader.GetString(reader.GetOrdinal("SourceLocation")),
                        DocumentName = reader.IsDBNull(reader.GetOrdinal("DocumentName"))
                            ? null : reader.GetString(reader.GetOrdinal("DocumentName"))
                    },
                    // vec0 的 COSINE distance 范围为 [0,2]，转换为 [-1,1] 的余弦相似度。
                    Score = Math.Clamp(1.0 - distance, -1.0, 1.0)
                });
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
        await _fallback.DeleteByDocumentAsync(documentId, ct);
        if (!IsNativeIndex) return;

        await _gate.WaitAsync(ct);
        try
        {
            await using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = $"""
                DELETE FROM {TableName}
                WHERE chunk_id IN (SELECT Id FROM Chunks WHERE DocumentId = $id);
                """;
            cmd.Parameters.AddWithValue("$id", documentId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>从 Chunks.Vector 全量重建 vec0 索引（版本升级、维度变化或索引损坏时调用）。</summary>
    public async Task<int> RebuildAsync(CancellationToken ct = default)
    {
        if (!IsNativeIndex) return 0;

        await _gate.WaitAsync(ct);
        try
        {
            DropTable();
            var dim = DetectDimensionFromChunks();
            if (dim == 0) return 0;

            CreateTable(dim);
            _activeDimensions = dim;
            _initialized = true;
            return await ImportFromChunksCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureReadyAsync(int incomingDimension, CancellationToken ct)
    {
        if (!IsNativeIndex) return;

        await _gate.WaitAsync(ct);
        try
        {
            var existing = ReadTableDimension();
            if (!_initialized)
            {
                if (existing > 0 && existing != incomingDimension)
                {
                    // 维度变化：丢弃旧索引，从 Chunks.Vector 重新导入
                    DropTable();
                    existing = 0;
                }

                if (existing == 0)
                {
                    var dim = _configuredDimensions > 0 ? _configuredDimensions : incomingDimension;
                    CreateTable(dim);
                    existing = dim;
                }

                _activeDimensions = existing;
                _initialized = true;
                await ImportFromChunksCoreAsync(ct);
            }
            else if (_activeDimensions != incomingDimension)
            {
                DropTable();
                CreateTable(incomingDimension);
                _activeDimensions = incomingDimension;
                await ImportFromChunksCoreAsync(ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把 Chunks.Vector 中维度匹配的向量导入 vec0 表；已存在的 chunk 先删后插。</summary>
    private async Task<int> ImportFromChunksCoreAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT Id, KnowledgeBaseId, Vector FROM Chunks WHERE Vector IS NOT NULL;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var rows = new List<(string Id, string Kb, byte[] Blob)>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(reader.GetOrdinal("Vector"))) continue;
            var blob = (byte[])reader["Vector"];
            if (blob.Length == _activeDimensions * sizeof(float))
                rows.Add((reader.GetString(reader.GetOrdinal("Id")),
                    reader.GetString(reader.GetOrdinal("KnowledgeBaseId")), blob));
        }

        var imported = 0;
        foreach (var (id, kb, blob) in rows)
        {
            ct.ThrowIfCancellationRequested();
            await using var write = _db.Connection.CreateCommand();
            write.CommandText = $"""
                DELETE FROM {TableName} WHERE chunk_id = $id;
                INSERT INTO {TableName}(chunk_id, knowledge_base_id, embedding)
                VALUES ($id, $kb, vec_f32($vec));
                """;
            write.Parameters.AddWithValue("$id", id);
            write.Parameters.AddWithValue("$kb", kb);
            write.Parameters.AddWithValue("$vec", blob);
            await write.ExecuteNonQueryAsync(ct);
            imported++;
        }
        return imported;
    }

    private void CreateTable(int dimensions)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = $"""
            CREATE VIRTUAL TABLE IF NOT EXISTS {TableName} USING vec0(
                chunk_id TEXT PRIMARY KEY,
                knowledge_base_id TEXT,
                embedding FLOAT[{dimensions}] DISTANCE_METRIC=COSINE
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private void DropTable()
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = $"DROP TABLE IF EXISTS {TableName};";
        cmd.ExecuteNonQuery();
    }

    private int ReadTableDimension()
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $n;";
        cmd.Parameters.AddWithValue("$n", TableName);
        if (cmd.ExecuteScalar() is not string sql) return 0;

        var match = Regex.Match(sql, @"FLOAT\s*\[\s*(\d+)\s*\]", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var dim) ? dim : 0;
    }

    private int DetectDimensionFromChunks()
    {
        if (_configuredDimensions > 0) return _configuredDimensions;
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT Vector FROM Chunks WHERE Vector IS NOT NULL LIMIT 1;";
        if (cmd.ExecuteScalar() is not byte[] blob || blob.Length == 0) return 0;
        if (blob.Length % sizeof(float) != 0) return 0;
        return blob.Length / sizeof(float);
    }
}
