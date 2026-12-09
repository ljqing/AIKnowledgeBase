namespace AIKnowledgeBase.Infrastructure.Memory;

using System.Text.Json;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

/// <summary>
/// 长期记忆的 SQLite 持久化：情景 / 语义 / 感知三种类型共用 Memories 表，
/// 通过 Kind 过滤。向量以 BLOB 存储，复用 CosineSimilarity 计算。
/// </summary>
public sealed class SqliteMemoryStore
{
    private readonly AppDbContext _db;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public SqliteMemoryStore(AppDbContext db) => _db = db;

    public async Task<Guid> AddAsync(MemoryItem item, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Memories
              (Id, Kind, Content, Importance, CreatedAt, LastAccessedAt, AccessCount,
               SessionId, Modality, RawDataPath, KnowledgeType, MetadataJson, Vector, ConsolidatedTo)
            VALUES
              ($id, $kind, $content, $importance, $created, $lastAccess, $access,
               $session, $modality, $rawPath, $knowledgeType, $metadata, $vector, $consolidatedTo);
            """;
        cmd.Parameters.AddWithValue("$id", item.Id.ToString());
        cmd.Parameters.AddWithValue("$kind", (int)item.Kind);
        cmd.Parameters.AddWithValue("$content", item.Content);
        cmd.Parameters.AddWithValue("$importance", item.Importance);
        cmd.Parameters.AddWithValue("$created", item.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$lastAccess", item.LastAccessedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$access", item.AccessCount);
        cmd.Parameters.AddWithValue("$session", (object?)item.SessionId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$modality", (object?)item.Modality ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawPath", (object?)item.RawDataPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$knowledgeType", (object?)item.KnowledgeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(item.Metadata, JsonOpts));
        cmd.Parameters.AddWithValue("$vector", item.Metadata.TryGetValue("vector", out var v)
            ? Convert.FromBase64String(v) : DBNull.Value);
        cmd.Parameters.AddWithValue("$consolidatedTo", item.ConsolidatedTo.HasValue
            ? (int)item.ConsolidatedTo.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        return item.Id;
    }

    public async Task<IReadOnlyList<MemoryItem>> ListAsync(MemoryKind? kind = null, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = kind.HasValue
            ? "SELECT * FROM Memories WHERE Kind = $kind;"
            : "SELECT * FROM Memories;";
        if (kind.HasValue) cmd.Parameters.AddWithValue("$kind", (int)kind.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<MemoryItem>();
        while (await reader.ReadAsync(ct)) result.Add(ReadItem(reader));
        return result;
    }

    public async Task<MemoryItem?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Memories WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadItem(reader) : null;
    }

    public async Task<bool> TouchAsync(Guid id, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Memories
            SET AccessCount = AccessCount + 1, LastAccessedAt = $now
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.Now.ToString("O"));
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> MarkConsolidatedAsync(Guid id, MemoryKind target, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "UPDATE Memories SET ConsolidatedTo = $target WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$target", (int)target);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<int> DeleteAsync(Func<MemoryItem, bool> predicate, CancellationToken ct = default)
    {
        var items = await ListAsync(null, ct);
        var ids = items.Where(predicate).Select(i => i.Id).ToList();
        foreach (var id in ids)
        {
            await using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = "DELETE FROM Memories WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return ids.Count;
    }

    private static MemoryItem ReadItem(SqliteDataReader reader)
    {
        var metadataJson = reader.IsDBNull(reader.GetOrdinal("MetadataJson"))
            ? "{}" : reader.GetString(reader.GetOrdinal("MetadataJson"));
        Dictionary<string, string> metadata;
        try { metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson) ?? new(); }
        catch (JsonException) { metadata = new(); }

        return new MemoryItem
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
            Kind = (MemoryKind)reader.GetInt32(reader.GetOrdinal("Kind")),
            Content = reader.GetString(reader.GetOrdinal("Content")),
            Importance = reader.GetDouble(reader.GetOrdinal("Importance")),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAt"))),
            LastAccessedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("LastAccessedAt"))),
            AccessCount = reader.GetInt32(reader.GetOrdinal("AccessCount")),
            SessionId = reader.IsDBNull(reader.GetOrdinal("SessionId"))
                ? null : Guid.Parse(reader.GetString(reader.GetOrdinal("SessionId"))),
            Modality = reader.IsDBNull(reader.GetOrdinal("Modality"))
                ? null : reader.GetString(reader.GetOrdinal("Modality")),
            RawDataPath = reader.IsDBNull(reader.GetOrdinal("RawDataPath"))
                ? null : reader.GetString(reader.GetOrdinal("RawDataPath")),
            KnowledgeType = reader.IsDBNull(reader.GetOrdinal("KnowledgeType"))
                ? null : reader.GetString(reader.GetOrdinal("KnowledgeType")),
            ConsolidatedTo = reader.IsDBNull(reader.GetOrdinal("ConsolidatedTo"))
                ? null : (MemoryKind)reader.GetInt32(reader.GetOrdinal("ConsolidatedTo")),
            Metadata = metadata
        };
    }
}
