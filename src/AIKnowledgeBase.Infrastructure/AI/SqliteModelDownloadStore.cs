namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

/// <summary>基于 AppDbContext 的 DownloadedModels 持久化实现。</summary>
public sealed class SqliteModelDownloadStore : IModelDownloadStore
{
    private readonly AppDbContext _db;

    public SqliteModelDownloadStore(AppDbContext db) => _db = db;

    public async Task UpsertAsync(DownloadedModel model, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DownloadedModels
                (Id, ModelTag, DisplayName, Kind, SourceUrl, SizeBytes, LocalPath, Status, Digest, DownloadedAt)
            VALUES
                ($id, $tag, $name, $kind, $source, $size, $path, $status, $digest, $at)
            ON CONFLICT(ModelTag) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                Kind = excluded.Kind,
                SourceUrl = excluded.SourceUrl,
                SizeBytes = excluded.SizeBytes,
                LocalPath = excluded.LocalPath,
                Status = excluded.Status,
                Digest = excluded.Digest,
                DownloadedAt = excluded.DownloadedAt;
            """;
        cmd.Parameters.AddWithValue("$id", model.Id.ToString());
        cmd.Parameters.AddWithValue("$tag", model.ModelTag);
        cmd.Parameters.AddWithValue("$name", model.DisplayName);
        cmd.Parameters.AddWithValue("$kind", (int)model.Kind);
        cmd.Parameters.AddWithValue("$source", (object?)model.SourceUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$size", model.SizeBytes);
        cmd.Parameters.AddWithValue("$path", (object?)model.LocalPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (int)model.Status);
        cmd.Parameters.AddWithValue("$digest", (object?)model.Digest ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", model.DownloadedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DownloadedModel?> GetAsync(string modelTag, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM DownloadedModels WHERE ModelTag = $tag;";
        cmd.Parameters.AddWithValue("$tag", modelTag);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<DownloadedModel>> ListAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM DownloadedModels ORDER BY DownloadedAt DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<DownloadedModel>();
        while (await reader.ReadAsync(ct))
            result.Add(Map(reader));
        return result;
    }

    public async Task DeleteAsync(string modelTag, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM DownloadedModels WHERE ModelTag = $tag;";
        cmd.Parameters.AddWithValue("$tag", modelTag);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static DownloadedModel Map(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
        ModelTag = reader.GetString(reader.GetOrdinal("ModelTag")),
        DisplayName = reader.GetString(reader.GetOrdinal("DisplayName")),
        Kind = (ModelKind)reader.GetInt32(reader.GetOrdinal("Kind")),
        SourceUrl = reader.IsDBNull(reader.GetOrdinal("SourceUrl")) ? null : reader.GetString(reader.GetOrdinal("SourceUrl")),
        SizeBytes = reader.GetInt64(reader.GetOrdinal("SizeBytes")),
        LocalPath = reader.IsDBNull(reader.GetOrdinal("LocalPath")) ? null : reader.GetString(reader.GetOrdinal("LocalPath")),
        Status = (DownloadStatus)reader.GetInt32(reader.GetOrdinal("Status")),
        Digest = reader.IsDBNull(reader.GetOrdinal("Digest")) ? null : reader.GetString(reader.GetOrdinal("Digest")),
        DownloadedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("DownloadedAt")))
    };
}
