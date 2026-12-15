namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Microsoft.Data.Sqlite;

/// <summary>基于 AppDbContext 的 KnowledgeBases / Documents / Chunks 持久化实现。</summary>
public sealed class SqliteDocumentStore : IDocumentStore
{
    private readonly AppDbContext _db;
    private readonly IAppLogger _log;
    private readonly SemaphoreSlim _ftsGate = new(1, 1);

    public SqliteDocumentStore(AppDbContext db, IAppLogger? logger = null)
    {
        _db = db;
        _log = logger ?? NullAppLogger.Instance;
    }

    #region 知识库

    public async Task<IReadOnlyList<KnowledgeBase>> ListKnowledgeBasesAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM KnowledgeBases ORDER BY UpdatedAt DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<KnowledgeBase>();
        while (await reader.ReadAsync(ct))
            result.Add(MapKb(reader));
        return result;
    }

    public async Task<KnowledgeBase?> GetKnowledgeBaseAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM KnowledgeBases WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapKb(reader) : null;
    }

    public async Task CreateKnowledgeBaseAsync(KnowledgeBase kb, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO KnowledgeBases (Id, Name, Description, CreatedAt, UpdatedAt)
            VALUES ($id, $name, $desc, $created, $updated);
            """;
        BindKb(cmd, kb);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateKnowledgeBaseAsync(KnowledgeBase kb, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            UPDATE KnowledgeBases SET Name = $name, Description = $desc, UpdatedAt = $updated
            WHERE Id = $id;
            """;
        BindKb(cmd, kb);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteKnowledgeBaseAsync(Guid id, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();

        await DeleteFtsByScopeAsync(tx, "KnowledgeBaseId", id, ct);
        await ExecAsync(tx, "DELETE FROM Chunks WHERE KnowledgeBaseId = $id;", id, ct);
        await ExecAsync(tx, "DELETE FROM Documents WHERE KnowledgeBaseId = $id;", id, ct);
        await ExecAsync(tx, "DELETE FROM KnowledgeBases WHERE Id = $id;", id, ct);

        await tx.CommitAsync(ct);
    }

    #endregion

    #region 文档

    public async Task<IReadOnlyList<Document>> ListDocumentsAsync(Guid knowledgeBaseId, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Documents WHERE KnowledgeBaseId = $kb ORDER BY IndexedAt DESC, rowid DESC;";
        cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Document>();
        while (await reader.ReadAsync(ct))
            result.Add(MapDoc(reader));
        return result;
    }

    public async Task<Document?> GetDocumentAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Documents WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapDoc(reader) : null;
    }

    public async Task<Document?> FindByHashAsync(Guid knowledgeBaseId, string hash, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Documents WHERE KnowledgeBaseId = $kb AND FileHash = $hash LIMIT 1;";
        cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.ToString());
        cmd.Parameters.AddWithValue("$hash", hash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapDoc(reader) : null;
    }

    public async Task CreateDocumentAsync(Document document, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Documents (Id, KnowledgeBaseId, FileName, FilePath, FileHash, Status, ErrorMessage, ChunkCount, IndexedAt)
            VALUES ($id, $kb, $name, $path, $hash, $status, $error, $chunks, $indexed);
            """;
        BindDoc(cmd, document);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateDocumentAsync(Document document, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Documents SET FileName = $name, FilePath = $path, FileHash = $hash, Status = $status,
                                 ErrorMessage = $error, ChunkCount = $chunks, IndexedAt = $indexed
            WHERE Id = $id;
            """;
        BindDoc(cmd, document);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteDocumentAsync(Guid id, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();
        await DeleteFtsByScopeAsync(tx, "DocumentId", id, ct);
        await ExecAsync(tx, "DELETE FROM Chunks WHERE DocumentId = $id;", id, ct);
        await ExecAsync(tx, "DELETE FROM Documents WHERE Id = $id;", id, ct);
        await tx.CommitAsync(ct);
    }

    #endregion

    #region 分块

    public async Task ReplaceChunksAsync(Guid documentId, Guid knowledgeBaseId,
        IReadOnlyList<TextChunk> chunks, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();

        await DeleteFtsByScopeAsync(tx, "DocumentId", documentId, ct);

        await using (var del = _db.Connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM Chunks WHERE DocumentId = $id;";
            del.Parameters.AddWithValue("$id", documentId.ToString());
            await del.ExecuteNonQueryAsync(ct);
        }

        foreach (var chunk in chunks)
        {
            await using var ins = _db.Connection.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO Chunks (Id, DocumentId, KnowledgeBaseId, Content, TokenCount, SourceLocation, DocumentName, Vector)
                VALUES ($id, $doc, $kb, $content, $tokens, $loc, $docName, $vector);
                """;
            ins.Parameters.AddWithValue("$id", chunk.Id.ToString());
            ins.Parameters.AddWithValue("$doc", documentId.ToString());
            ins.Parameters.AddWithValue("$kb", knowledgeBaseId.ToString());
            ins.Parameters.AddWithValue("$content", chunk.Content);
            ins.Parameters.AddWithValue("$tokens", chunk.TokenCount);
            ins.Parameters.AddWithValue("$loc", (object?)chunk.SourceLocation ?? DBNull.Value);
            ins.Parameters.AddWithValue("$docName", (object?)chunk.DocumentName ?? DBNull.Value);
            ins.Parameters.AddWithValue("$vector", DBNull.Value); // 向量由 VectorStore 单独回填
            await ins.ExecuteNonQueryAsync(ct);
        }

        await InsertFtsAsync(tx, chunks, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<TextChunk>> ListChunksAsync(Guid knowledgeBaseId, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Chunks WHERE KnowledgeBaseId = $kb;";
        cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TextChunk>();
        while (await reader.ReadAsync(ct))
            result.Add(MapChunk(reader));
        return result;
    }

    public async Task DeleteChunksAsync(Guid documentId, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();
        await DeleteFtsByScopeAsync(tx, "DocumentId", documentId, ct);
        await ExecAsync(tx, "DELETE FROM Chunks WHERE DocumentId = $id;", documentId, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// 取出还没有向量的分块。向量列一直是"写了才读"的旁路数据，
    /// 历史数据（向量化失败期间索引的文档）需要回填一次才能参与向量召回。
    /// </summary>
    public async Task<IReadOnlyList<TextChunk>> ListChunksMissingVectorAsync(int limit, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Chunks WHERE Vector IS NULL LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TextChunk>();
        while (await reader.ReadAsync(ct))
        {
            var chunk = MapChunk(reader);
            if (!string.IsNullOrWhiteSpace(chunk.Content))
                result.Add(chunk);
        }
        return result;
    }

    /// <summary>
    /// 取出需要重建向量的分块：向量为空，或长度与当前模型维度不符
    /// （换过嵌入模型时，旧维度的向量在检索里是废数据）。
    /// </summary>
    public async Task<IReadOnlyList<TextChunk>> ListChunksNeedingVectorAsync(
        int expectedDimensions, int limit, CancellationToken ct)
    {
        if (expectedDimensions <= 0)
            return await ListChunksMissingVectorAsync(limit, ct);

        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Chunks WHERE Vector IS NULL OR length(Vector) <> $bytes LIMIT $limit;";
        cmd.Parameters.AddWithValue("$bytes", expectedDimensions * sizeof(float));
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TextChunk>();
        while (await reader.ReadAsync(ct))
        {
            var chunk = MapChunk(reader);
            if (!string.IsNullOrWhiteSpace(chunk.Content))
                result.Add(chunk);
        }
        return result;
    }

    /// <summary>统计维度过期的向量条数：Vector 非空但长度不等于当前维度。</summary>
    public async Task<int> CountChunksWithStaleVectorAsync(int expectedDimensions, CancellationToken ct)
    {
        if (expectedDimensions <= 0) return 0;

        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Chunks WHERE Vector IS NOT NULL AND length(Vector) <> $bytes;";
        cmd.Parameters.AddWithValue("$bytes", expectedDimensions * sizeof(float));
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is long count ? (int)count : 0;
    }

    /// <summary>
    /// 回填向量后清掉「向量化已跳过」这类历史提示：
    /// 文档的分块如果全部有向量了，那条警告就是过期信息，留着只会误导。
    /// </summary>
    public async Task<int> ClearVectorWarningsAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Documents
            SET ErrorMessage = NULL
            WHERE ErrorMessage IS NOT NULL
              AND NOT EXISTS (
                    SELECT 1 FROM Chunks c
                    WHERE c.DocumentId = Documents.Id AND c.Vector IS NULL
              );
            """;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    #endregion

    #region 关键词索引（FTS5）

    private bool FtsEnabled => _db.KeywordIndexAvailable;

    /// <summary>把分块词元写入 FTS 索引（与 Chunks 同事务，保证两边一致）。</summary>
    private async Task InsertFtsAsync(
        SqliteTransaction tx, IReadOnlyList<TextChunk> chunks, CancellationToken ct)
    {
        if (!FtsEnabled || chunks.Count == 0) return;

        foreach (var chunk in chunks)
        {
            var tokens = TextTokenizer.BuildTokensDocument(chunk.Content);
            if (tokens.Length == 0) continue;

            await using var ins = _db.Connection.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO ChunksFts (ChunkId, Tokens) VALUES ($id, $tokens);";
            ins.Parameters.AddWithValue("$id", chunk.Id.ToString());
            ins.Parameters.AddWithValue("$tokens", tokens);
            await ins.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>按 Chunks 的某个外键范围删掉对应 FTS 行；必须在删 Chunks 之前调用。</summary>
    private async Task DeleteFtsByScopeAsync(
        SqliteTransaction tx, string column, Guid id, CancellationToken ct)
    {
        if (!FtsEnabled) return;
        // column 只会是 DocumentId / KnowledgeBaseId 这两个内部常量，不接受外部输入
        await using var cmd = _db.Connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"DELETE FROM ChunksFts WHERE ChunkId IN (SELECT Id FROM Chunks WHERE {column} = $id);";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 按关键词查候选分块，bm25 排序。返回 null 表示索引不可用（或尚未建好），
    /// 由调用方退回全表扫描；返回空列表表示索引可用但确实没有命中。
    /// </summary>
    public async Task<IReadOnlyList<TextChunk>?> SearchChunksByKeywordsAsync(
        string matchQuery, Guid? knowledgeBaseId, int limit, CancellationToken ct)
    {
        if (!FtsEnabled || string.IsNullOrWhiteSpace(matchQuery)) return null;

        // 首次使用（或历史库里还没有 FTS 数据）时按 Chunks 重建一次
        if (!await EnsureKeywordIndexAsync(ct)) return null;

        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = knowledgeBaseId is null
            ? """
              SELECT c.* FROM ChunksFts f
              JOIN Chunks c ON c.Id = f.ChunkId
              WHERE ChunksFts MATCH $q
              ORDER BY bm25(ChunksFts)
              LIMIT $limit;
              """
            : """
              SELECT c.* FROM ChunksFts f
              JOIN Chunks c ON c.Id = f.ChunkId
              WHERE ChunksFts MATCH $q AND c.KnowledgeBaseId = $kb
              ORDER BY bm25(ChunksFts)
              LIMIT $limit;
              """;
        cmd.Parameters.AddWithValue("$q", matchQuery);
        if (knowledgeBaseId is not null)
            cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.Value.ToString());
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));

        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var result = new List<TextChunk>();
            while (await reader.ReadAsync(ct))
                result.Add(MapChunk(reader));
            return result;
        }
        catch (SqliteException ex)
        {
            // MATCH 语法异常（词元里混进了非法字符）不该让检索整体失败
            _log.Debug("Retrieval", Texts.Get("log.retrieval.ftsFallback"), ex);
            return null;
        }
    }

    private bool _keywordIndexChecked;

    /// <summary>FTS 行数与 Chunks 行数不一致时重建索引；返回索引是否可用。</summary>
    private async Task<bool> EnsureKeywordIndexAsync(CancellationToken ct)
    {
        if (_keywordIndexChecked) return true;

        // 并发检索可能在首轮同时触发重建：加锁并二次检查，避免重复 DELETE/INSERT FTS
        await _ftsGate.WaitAsync(ct);
        try
        {
            if (_keywordIndexChecked) return true;

            var chunkCount = await ScalarAsync("SELECT COUNT(*) FROM Chunks;", ct);
            var ftsCount = await ScalarAsync("SELECT COUNT(*) FROM ChunksFts;", ct);
            if (chunkCount != ftsCount)
            {
                var chunks = new List<TextChunk>();
                await using (var cmd = _db.Connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM Chunks;";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                        chunks.Add(MapChunk(reader));
                }

                await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();
                await using (var del = _db.Connection.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM ChunksFts;";
                    await del.ExecuteNonQueryAsync(ct);
                }
                await InsertFtsAsync(tx, chunks, ct);
                await tx.CommitAsync(ct);
            }

            _keywordIndexChecked = true;
            return true;
        }
        finally
        {
            _ftsGate.Release();
        }
    }

    private async Task<long> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is long l ? l : 0;
    }

    #endregion

    private async Task ExecAsync(SqliteTransaction tx, string sql, Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void BindKb(SqliteCommand cmd, KnowledgeBase kb)
    {
        cmd.Parameters.AddWithValue("$id", kb.Id.ToString());
        cmd.Parameters.AddWithValue("$name", kb.Name);
        cmd.Parameters.AddWithValue("$desc", (object?)kb.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", kb.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", kb.UpdatedAt.ToString("O"));
    }

    private static void BindDoc(SqliteCommand cmd, Document d)
    {
        cmd.Parameters.AddWithValue("$id", d.Id.ToString());
        cmd.Parameters.AddWithValue("$kb", d.KnowledgeBaseId.ToString());
        cmd.Parameters.AddWithValue("$name", d.FileName);
        cmd.Parameters.AddWithValue("$path", d.FilePath);
        cmd.Parameters.AddWithValue("$hash", (object?)d.FileHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (int)d.Status);
        cmd.Parameters.AddWithValue("$error", (object?)d.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$chunks", d.ChunkCount);
        cmd.Parameters.AddWithValue("$indexed", d.IndexedAt == default ? DBNull.Value : (object)d.IndexedAt.ToString("O"));
    }

    private static KnowledgeBase MapKb(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(r.GetOrdinal("Id"))),
        Name = r.GetString(r.GetOrdinal("Name")),
        Description = r.IsDBNull(r.GetOrdinal("Description")) ? null : r.GetString(r.GetOrdinal("Description")),
        CreatedAt = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
        UpdatedAt = DateTimeOffset.Parse(r.GetString(r.GetOrdinal("UpdatedAt")))
    };

    private static Document MapDoc(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(r.GetOrdinal("Id"))),
        KnowledgeBaseId = Guid.Parse(r.GetString(r.GetOrdinal("KnowledgeBaseId"))),
        FileName = r.GetString(r.GetOrdinal("FileName")),
        FilePath = r.GetString(r.GetOrdinal("FilePath")),
        FileHash = r.IsDBNull(r.GetOrdinal("FileHash")) ? null : r.GetString(r.GetOrdinal("FileHash")),
        Status = (DocumentStatus)r.GetInt32(r.GetOrdinal("Status")),
        ErrorMessage = r.IsDBNull(r.GetOrdinal("ErrorMessage")) ? null : r.GetString(r.GetOrdinal("ErrorMessage")),
        ChunkCount = r.GetInt32(r.GetOrdinal("ChunkCount")),
        IndexedAt = r.IsDBNull(r.GetOrdinal("IndexedAt")) ? default : DateTimeOffset.Parse(r.GetString(r.GetOrdinal("IndexedAt")))
    };

    private static TextChunk MapChunk(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(r.GetOrdinal("Id"))),
        DocumentId = Guid.Parse(r.GetString(r.GetOrdinal("DocumentId"))),
        KnowledgeBaseId = Guid.Parse(r.GetString(r.GetOrdinal("KnowledgeBaseId"))),
        Content = r.GetString(r.GetOrdinal("Content")),
        TokenCount = r.GetInt32(r.GetOrdinal("TokenCount")),
        SourceLocation = r.IsDBNull(r.GetOrdinal("SourceLocation")) ? null : r.GetString(r.GetOrdinal("SourceLocation")),
        DocumentName = r.IsDBNull(r.GetOrdinal("DocumentName")) ? null : r.GetString(r.GetOrdinal("DocumentName"))
    };
}
