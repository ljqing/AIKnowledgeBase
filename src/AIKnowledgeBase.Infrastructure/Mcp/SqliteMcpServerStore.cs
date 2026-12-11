namespace AIKnowledgeBase.Infrastructure.Mcp;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Persistence;

/// <summary>MCP 服务器配置的 SQLite 实现，只存配置，不存连接状态。</summary>
public sealed class SqliteMcpServerStore : IMcpServerStore
{
    private readonly AppDbContext _db;

    public SqliteMcpServerStore(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<McpServerDefinition>> ListAsync(CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, Command, Arguments, Enabled, UpdatedAt
            FROM McpServers
            ORDER BY UpdatedAt DESC;
            """;
        var list = new List<McpServerDefinition>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new McpServerDefinition
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                Command = reader.GetString(2),
                Arguments = reader.GetString(3),
                Enabled = reader.GetInt64(4) != 0,
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(5))
            });
        }
        return list;
    }

    public async Task SaveAsync(McpServerDefinition server, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO McpServers (Id, Name, Command, Arguments, Enabled, UpdatedAt)
            VALUES ($id, $name, $command, $arguments, $enabled, $updated)
            ON CONFLICT(Id) DO UPDATE SET
              Name = excluded.Name,
              Command = excluded.Command,
              Arguments = excluded.Arguments,
              Enabled = excluded.Enabled,
              UpdatedAt = excluded.UpdatedAt;
            """;
        cmd.Parameters.AddWithValue("$id", server.Id.ToString());
        cmd.Parameters.AddWithValue("$name", server.Name);
        cmd.Parameters.AddWithValue("$command", server.Command);
        cmd.Parameters.AddWithValue("$arguments", server.Arguments);
        cmd.Parameters.AddWithValue("$enabled", server.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$updated", server.UpdatedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM McpServers WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}