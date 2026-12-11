namespace AIKnowledgeBase.Infrastructure.Memory;

using System.Text.Json;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

/// <summary>
/// 长期记忆的 SQLite 持久化：情景 / 语义 / 感知三种类型共用 Memories 表，
/// 通过 Kind 过滤。向量写入 Vector 列并以 BLOB 存取。
/// </summary>
public sealed class SqliteMemoryStore
{
    /// <summary>单条 SQL 里 IN 参数的安全上限（SQLite 默认 999 个变量）。</summary>
    private const int MaxParametersPerBatch = 400;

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
        cmd.Parameters.AddWithValue("$vector", EncodeVector(item));
        cmd.Parameters.AddWithValue("$consolidatedTo", item.ConsolidatedTo.HasValue
            ? (int)item.ConsolidatedTo.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        return item.Id;
    }

    /// <summary>
    /// 读取记忆。过滤条件下推到 SQL，避免每次检索都把整张表拉进内存。
    /// </summary>
    public async Task<IReadOnlyList<MemoryItem>> ListAsync(
        MemoryKind? kind = null, double minImportance = 0, bool excludeConsolidated = false,
        CancellationToken ct = default)
    {
        var where = new List<string>();
        await using var cmd = _db.Connection.CreateCommand();

        if (kind.HasValue)
        {
            where.Add("Kind = $kind");
            cmd.Parameters.AddWithValue("$kind", (int)kind.Value);
        }
        if (minImportance > 0)
        {
            where.Add("Importance >= $minImportance");
            cmd.Parameters.AddWithValue("$minImportance", minImportance);
        }
        if (excludeConsolidated)
            where.Add("ConsolidatedTo IS NULL");

        cmd.CommandText = where.Count == 0
            ? "SELECT * FROM Memories;"
            : "SELECT * FROM Memories WHERE " + string.Join(" AND ", where) + ";";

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

    /// <summary>按内容查重（语义记忆用）：命中则返回已有 Id。</summary>
    public async Task<Guid?> FindByContentAsync(MemoryKind kind, string content, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT Id FROM Memories WHERE Kind = $kind AND Content = $content LIMIT 1;";
        cmd.Parameters.AddWithValue("$kind", (int)kind);
        cmd.Parameters.AddWithValue("$content", content);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is string id && Guid.TryParse(id, out var guid) ? guid : null;
    }

    /// <summary>批量刷新命中记忆的访问次数；一条 UPDATE 完成，避免逐条写库。</summary>
    public async Task<int> TouchManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var updated = 0;
        var now = DateTimeOffset.Now.ToString("O");
        foreach (var chunk in ids.Distinct().Chunk(MaxParametersPerBatch))
        {
            await using var cmd = _db.Connection.CreateCommand();
            var names = new List<string>();
            for (var i = 0; i < chunk.Length; i++)
            {
                var name = "$id" + i;
                names.Add(name);
                cmd.Parameters.AddWithValue(name, chunk[i].ToString());
            }
            cmd.CommandText =
                $"UPDATE Memories SET AccessCount = AccessCount + 1, LastAccessedAt = $now " +
                $"WHERE Id IN ({string.Join(", ", names)});";
            cmd.Parameters.AddWithValue("$now", now);
            updated += await cmd.ExecuteNonQueryAsync(ct);
        }
        return updated;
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
        var items = await ListAsync(null, ct: ct);
        var ids = items.Where(predicate).Select(i => i.Id).ToList();
        var removed = 0;
        foreach (var chunk in ids.Chunk(MaxParametersPerBatch))
        {
            await using var cmd = _db.Connection.CreateCommand();
            var names = new List<string>();
            for (var i = 0; i < chunk.Length; i++)
            {
                var name = "$id" + i;
                names.Add(name);
                cmd.Parameters.AddWithValue(name, chunk[i].ToString());
            }
            cmd.CommandText = $"DELETE FROM Memories WHERE Id IN ({string.Join(", ", names)});";
            removed += await cmd.ExecuteNonQueryAsync(ct);
        }
        return removed;
    }

    /// <summary>按 Id 删除单条记忆（设置页手工清理用）。</summary>
    public async Task<bool> DeleteByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Memories WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>列出还没有向量的记忆（向量化曾失败或历史遗留），用于回填向量。</summary>
    public async Task<IReadOnlyList<(Guid Id, string Content)>> ListMissingVectorAsync(
        int limit, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText =
            "SELECT Id, Content FROM Memories WHERE Vector IS NULL AND length(Content) > 0 LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<(Guid, string)>();
        while (await reader.ReadAsync(ct))
            result.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1)));
        return result;
    }

    /// <summary>写入单条记忆的向量（回填用）。</summary>
    public async Task<bool> UpdateVectorAsync(Guid id, float[] vector, CancellationToken ct = default)
    {
        if (vector.Length == 0) return false;
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "UPDATE Memories SET Vector = $vec WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$vec", SqliteVectorStore.Serialize(vector));
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>按类型整表清空，返回删除条数。</summary>
    public async Task<int> DeleteByKindsAsync(IReadOnlyCollection<MemoryKind> kinds, CancellationToken ct = default)
    {
        if (kinds.Count == 0) return 0;
        await using var cmd = _db.Connection.CreateCommand();
        var names = new List<string>();
        foreach (var kind in kinds)
        {
            var name = "$k" + names.Count;
            names.Add(name);
            cmd.Parameters.AddWithValue(name, (int)kind);
        }
        cmd.CommandText = $"DELETE FROM Memories WHERE Kind IN ({string.Join(", ", names)});";
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>各类型记忆条数（SQL 侧聚合，不用把整表拉出来数）。</summary>
    public async Task<IReadOnlyDictionary<MemoryKind, int>> CountByKindAsync(CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT Kind, COUNT(*) FROM Memories GROUP BY Kind;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<MemoryKind, int>();
        while (await reader.ReadAsync(ct))
            result[(MemoryKind)reader.GetInt32(0)] = reader.GetInt32(1);
        return result;
    }

    /// <summary>向量序列化：优先用 MemoryItem.Vector，兼容早期写在 Metadata["vector"] 的 Base64。</summary>
    private static object EncodeVector(MemoryItem item)
    {
        if (item.Vector is { Length: > 0 } vector)
            return SqliteVectorStore.Serialize(vector);
        if (item.Metadata.TryGetValue("vector", out var legacy) && !string.IsNullOrEmpty(legacy))
        {
            try { return Convert.FromBase64String(legacy); }
            catch (FormatException) { /* 脏数据按无向量处理 */ }
        }
        return DBNull.Value;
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
            // 之前只写不读：向量列存进去了却没人取，导致"向量召回"实际永远为 0
            Vector = reader.IsDBNull(reader.GetOrdinal("Vector"))
                ? null : SqliteVectorStore.Deserialize((byte[])reader.GetValue(reader.GetOrdinal("Vector"))),
            Metadata = metadata
        };
    }
}