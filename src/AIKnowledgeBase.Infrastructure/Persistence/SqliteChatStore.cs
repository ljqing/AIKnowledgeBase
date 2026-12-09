namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core.Models;
using Microsoft.Data.Sqlite;

/// <summary>基于 AppDbContext 的 Conversations / Messages 持久化实现。</summary>
public sealed class SqliteChatStore : IChatStore
{
    private readonly AppDbContext _db;

    public SqliteChatStore(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<Conversation>> ListConversationsAsync(CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Conversations ORDER BY UpdatedAt DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Conversation>();
        while (await reader.ReadAsync(ct))
            result.Add(MapConversation(reader));
        return result;
    }

    public async Task<Conversation?> GetConversationAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM Conversations WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapConversation(reader) : null;
    }

    public async Task CreateConversationAsync(Conversation conversation, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Conversations (Id, Title, EngineKind, CreatedAt, UpdatedAt)
            VALUES ($id, $title, $engine, $created, $updated);
            """;
        BindConversation(cmd, conversation);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateConversationAsync(Conversation conversation, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Conversations SET Title = $title, EngineKind = $engine, UpdatedAt = $updated
            WHERE Id = $id;
            """;
        BindConversation(cmd, conversation);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteConversationAsync(Guid id, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();

        await using (var delMessages = _db.Connection.CreateCommand())
        {
            delMessages.Transaction = tx;
            delMessages.CommandText = "DELETE FROM Messages WHERE ConversationId = $id;";
            delMessages.Parameters.AddWithValue("$id", id.ToString());
            await delMessages.ExecuteNonQueryAsync(ct);
        }

        await using (var delConversation = _db.Connection.CreateCommand())
        {
            delConversation.Transaction = tx;
            delConversation.CommandText = "DELETE FROM Conversations WHERE Id = $id;";
            delConversation.Parameters.AddWithValue("$id", id.ToString());
            await delConversation.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Message>> GetMessagesAsync(Guid conversationId, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        // rowid 保证同一时间戳下的插入顺序稳定
        cmd.CommandText = "SELECT * FROM Messages WHERE ConversationId = $id ORDER BY rowid ASC;";
        cmd.Parameters.AddWithValue("$id", conversationId.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Message>();
        while (await reader.ReadAsync(ct))
            result.Add(MapMessage(reader));
        return result;
    }

    public async Task AppendMessageAsync(Message message, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)_db.Connection.BeginTransaction();

        await using (var insert = _db.Connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO Messages (Id, ConversationId, Role, Content, CitationsJson, AgentMode, StepsJson, CreatedAt)
                VALUES ($id, $conv, $role, $content, $citations, $mode, $steps, $created);
                """;
            insert.Parameters.AddWithValue("$id", message.Id.ToString());
            insert.Parameters.AddWithValue("$conv", message.ConversationId.ToString());
            insert.Parameters.AddWithValue("$role", (int)message.Role);
            insert.Parameters.AddWithValue("$content", message.Content);
            insert.Parameters.AddWithValue("$citations", (object?)message.CitationsJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("$mode", message.AgentMode is { } m ? (object)(int)m : DBNull.Value);
            insert.Parameters.AddWithValue("$steps", (object?)message.StepsJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("$created", message.CreatedAt.ToString("O"));
            await insert.ExecuteNonQueryAsync(ct);
        }

        await using (var touch = _db.Connection.CreateCommand())
        {
            touch.Transaction = tx;
            touch.CommandText = "UPDATE Conversations SET UpdatedAt = $updated WHERE Id = $id;";
            touch.Parameters.AddWithValue("$updated", DateTimeOffset.Now.ToString("O"));
            touch.Parameters.AddWithValue("$id", message.ConversationId.ToString());
            await touch.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task ClearMessagesAsync(Guid conversationId, CancellationToken ct)
    {
        await using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Messages WHERE ConversationId = $id;";
        cmd.Parameters.AddWithValue("$id", conversationId.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void BindConversation(SqliteCommand cmd, Conversation conversation)
    {
        cmd.Parameters.AddWithValue("$id", conversation.Id.ToString());
        cmd.Parameters.AddWithValue("$title", conversation.Title);
        cmd.Parameters.AddWithValue("$engine", (int)conversation.EngineKind);
        cmd.Parameters.AddWithValue("$created", conversation.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", conversation.UpdatedAt.ToString("O"));
    }

    private static Conversation MapConversation(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
        Title = reader.GetString(reader.GetOrdinal("Title")),
        EngineKind = (EngineKind)reader.GetInt32(reader.GetOrdinal("EngineKind")),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAt"))),
        UpdatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("UpdatedAt")))
    };

    private static Message MapMessage(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
        ConversationId = Guid.Parse(reader.GetString(reader.GetOrdinal("ConversationId"))),
        Role = (MessageRole)reader.GetInt32(reader.GetOrdinal("Role")),
        Content = reader.GetString(reader.GetOrdinal("Content")),
        CitationsJson = reader.IsDBNull(reader.GetOrdinal("CitationsJson"))
            ? null : reader.GetString(reader.GetOrdinal("CitationsJson")),
        AgentMode = reader.IsDBNull(reader.GetOrdinal("AgentMode"))
            ? null : (AgentMode)reader.GetInt32(reader.GetOrdinal("AgentMode")),
        StepsJson = reader.IsDBNull(reader.GetOrdinal("StepsJson"))
            ? null : reader.GetString(reader.GetOrdinal("StepsJson")),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAt")))
    };
}
