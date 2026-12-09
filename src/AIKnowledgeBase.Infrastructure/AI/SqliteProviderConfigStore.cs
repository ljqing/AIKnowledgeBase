namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

/// <summary>ProviderConfigs 表的 SQLite 实现。</summary>
public sealed class SqliteProviderConfigStore : IProviderConfigStore
{
    private readonly AppDbContext _db;

    public SqliteProviderConfigStore(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<ProviderConfig>> ListAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM ProviderConfigs ORDER BY IsDefault DESC, DisplayName;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<ProviderConfig>();
        while (await reader.ReadAsync(ct))
            result.Add(Map(reader));
        return result;
    }

    public async Task<ProviderConfig?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM ProviderConfigs WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<ProviderConfig?> GetDefaultAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM ProviderConfigs WHERE IsDefault = 1 LIMIT 1;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task UpsertAsync(ProviderConfig config, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ProviderConfigs
                (Id, ProviderType, DisplayName, BaseUrl, ApiKeyEncrypted, DefaultModel, IsDefault)
            VALUES
                ($id, $type, $name, $url, $keyRef, $model, $isDefault)
            ON CONFLICT(Id) DO UPDATE SET
                ProviderType = excluded.ProviderType,
                DisplayName = excluded.DisplayName,
                BaseUrl = excluded.BaseUrl,
                ApiKeyEncrypted = excluded.ApiKeyEncrypted,
                DefaultModel = excluded.DefaultModel,
                IsDefault = excluded.IsDefault;
            """;
        cmd.Parameters.AddWithValue("$id", config.Id.ToString());
        cmd.Parameters.AddWithValue("$type", config.ProviderType);
        cmd.Parameters.AddWithValue("$name", config.DisplayName);
        cmd.Parameters.AddWithValue("$url", (object?)config.BaseUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$keyRef", (object?)config.ApiKeyEncrypted ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)config.DefaultModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$isDefault", config.IsDefault ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);

        // 设为默认时，清除其他记录的默认标记
        if (config.IsDefault)
        {
            await using var clear = _db.Connection.CreateCommand();
            clear.CommandText = "UPDATE ProviderConfigs SET IsDefault = 0 WHERE Id <> $id;";
            clear.Parameters.AddWithValue("$id", config.Id.ToString());
            await clear.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM ProviderConfigs WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static ProviderConfig Map(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
        ProviderType = reader.GetString(reader.GetOrdinal("ProviderType")),
        DisplayName = reader.GetString(reader.GetOrdinal("DisplayName")),
        BaseUrl = reader.IsDBNull(reader.GetOrdinal("BaseUrl")) ? null : reader.GetString(reader.GetOrdinal("BaseUrl")),
        ApiKeyEncrypted = reader.IsDBNull(reader.GetOrdinal("ApiKeyEncrypted"))
            ? null : reader.GetString(reader.GetOrdinal("ApiKeyEncrypted")),
        DefaultModel = reader.IsDBNull(reader.GetOrdinal("DefaultModel"))
            ? null : reader.GetString(reader.GetOrdinal("DefaultModel")),
        IsDefault = reader.GetInt32(reader.GetOrdinal("IsDefault")) == 1
    };
}
