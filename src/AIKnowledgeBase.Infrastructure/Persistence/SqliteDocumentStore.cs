namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core.Models;
using Microsoft.Data.Sqlite;

/// <summary>基于 AppDbContext 的 KnowledgeBases / Documents / Chunks 持久化实现。</summary>
public sealed class SqliteDocumentStore : IDocumentStore
{
    private readonly AppDbContext _db;

    public SqliteDocumentStore(AppDbContext db) => _db = db;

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
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Chunks WHERE DocumentId = $id;";
        cmd.Parameters.AddWithValue("$id", documentId.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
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
