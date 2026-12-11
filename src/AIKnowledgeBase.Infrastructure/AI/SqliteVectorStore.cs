namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using AIKnowledgeBase.Core;

/// <summary>
/// 纯托管向量存储：向量以 float BLOB 存入 Chunks.Vector 列，检索时在内存计算余弦相似度。
/// 规避 sqlite-vec 原生扩展的跨平台部署问题；小规模知识库（万级 Chunk）性能可接受。
/// 接口保持 IVectorStore 抽象，后续可替换为 sqlite-vec / 专用向量库而不影响上层。
/// </summary>
public sealed class SqliteVectorStore : IVectorStore
{
    private readonly AppDbContext _db;

    public SqliteVectorStore(AppDbContext db) => _db = db;

    public async Task UpsertAsync(
        IReadOnlyList<TextChunk> chunks,
        IReadOnlyList<float[]> vectors,
        CancellationToken ct)
    {
        if (chunks.Count == 0) return;
        if (vectors.Count != chunks.Count)
            throw new ArgumentException(Texts.Get("sqlitevector.0238"));

        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();
        for (var i = 0; i < chunks.Count; i++)
        {
            var vector = vectors[i];
            if (vector.Length == 0) continue;

            await using var cmd = _db.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Chunks SET Vector = $vec WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$vec", Serialize(vector));
            cmd.Parameters.AddWithValue("$id", chunks[i].Id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        float[] query,
        int topK,
        Guid? knowledgeBaseId,
        CancellationToken ct)
    {
        if (query.Length == 0 || topK <= 0) return Array.Empty<SearchResult>();

        await using var cmd = _db.Connection.CreateCommand();
        // 只比较维度相同的向量：换嵌入模型后历史向量长度不同，混在一起算余弦会得出无意义的分数
        var dimFilter = " AND length(Vector) = $bytes";
        cmd.CommandText = knowledgeBaseId.HasValue
            ? "SELECT * FROM Chunks WHERE KnowledgeBaseId = $kb AND Vector IS NOT NULL" + dimFilter + ";"
            : "SELECT * FROM Chunks WHERE Vector IS NOT NULL" + dimFilter + ";";
        if (knowledgeBaseId.HasValue)
            cmd.Parameters.AddWithValue("$kb", knowledgeBaseId.Value.ToString());
        cmd.Parameters.AddWithValue("$bytes", query.Length * sizeof(float));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var scored = new List<SearchResult>();
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            var blob = reader.IsDBNull(reader.GetOrdinal("Vector"))
                ? null : (byte[])reader["Vector"];
            if (blob is null) continue;

            var vector = Deserialize(blob);
            if (vector.Length == 0) continue;

            var score = CosineSimilarity(query, vector);
            scored.Add(new SearchResult
            {
                Chunk = new TextChunk
                {
                    Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
                    DocumentId = Guid.Parse(reader.GetString(reader.GetOrdinal("DocumentId"))),
                    KnowledgeBaseId = Guid.Parse(reader.GetString(reader.GetOrdinal("KnowledgeBaseId"))),
                    Content = reader.GetString(reader.GetOrdinal("Content")),
                    TokenCount = reader.GetInt32(reader.GetOrdinal("TokenCount")),
                    SourceLocation = reader.IsDBNull(reader.GetOrdinal("SourceLocation"))
                        ? null : reader.GetString(reader.GetOrdinal("SourceLocation")),
                    DocumentName = reader.IsDBNull(reader.GetOrdinal("DocumentName"))
                        ? null : reader.GetString(reader.GetOrdinal("DocumentName"))
                },
                Score = score
            });
        }

        return scored.OrderByDescending(s => s.Score).Take(topK).ToList();
    }

    public async Task DeleteByDocumentAsync(Guid documentId, CancellationToken ct)
    {
        // 向量与 Chunk 同行存储，删除 Chunk 即删除向量（由 DocumentStore 级联处理）。
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "UPDATE Chunks SET Vector = NULL WHERE DocumentId = $id;";
        cmd.Parameters.AddWithValue("$id", documentId.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>余弦相似度，返回 [-1,1]；零向量返回 0。</summary>
    public static float CosineSimilarity(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        if (n == 0) return 0;
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        if (normA <= 0 || normB <= 0) return 0;
        return (float)(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }

    public static byte[] Serialize(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[] Deserialize(byte[] blob)
    {
        if (blob.Length == 0 || blob.Length % sizeof(float) != 0) return Array.Empty<float>();
        var vector = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, vector, 0, blob.Length);
        return vector;
    }
}
