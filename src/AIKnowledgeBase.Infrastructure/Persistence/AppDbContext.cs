namespace AIKnowledgeBase.Infrastructure.Persistence;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Infrastructure.AI;
using Microsoft.Data.Sqlite;

/// <summary>
/// SQLite 数据访问骨架。表结构与《概要设计》第 6.2 节一致。
/// 后续可替换为 EF Core 或保留轻量 ADO.NET 封装。
/// </summary>
public sealed class AppDbContext : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IAppLogger _log;

    public AppDbContext(string databasePath, string? vectorExtensionPath = null, IAppLogger? logger = null)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _log = logger ?? NullAppLogger.Instance;
        _connection = new SqliteConnection($"Data Source={databasePath}");
        _connection.Open();

        // 本地向量数据库：sqlite-vec 扩展在连接级加载，失败不阻断应用，
        // 由 SqliteVecVectorStore 自动降级到纯托管扫描。
        VectorExtensionAvailable = SqliteVecLoader.TryLoad(_connection, vectorExtensionPath, out var error);
        VectorExtensionError = error;
        if (!VectorExtensionAvailable)
            _log.Warn("Database", Texts.Format("log.db.vecFallback", error ?? ""));

        InitializeSchema();
    }

    public SqliteConnection Connection => _connection;

    /// <summary>sqlite-vec 扩展是否加载成功。</summary>
    public bool VectorExtensionAvailable { get; }

    /// <summary>扩展加载失败原因；成功时为 null。</summary>
    public string? VectorExtensionError { get; }

    private void InitializeSchema()
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS KnowledgeBases (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Description TEXT,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Documents (
                Id TEXT PRIMARY KEY,
                KnowledgeBaseId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                FilePath TEXT NOT NULL,
                FileHash TEXT,
                Status INTEGER NOT NULL,
                ErrorMessage TEXT,
                ChunkCount INTEGER NOT NULL DEFAULT 0,
                IndexedAt TEXT
            );

            CREATE TABLE IF NOT EXISTS Chunks (
                Id TEXT PRIMARY KEY,
                DocumentId TEXT NOT NULL,
                KnowledgeBaseId TEXT NOT NULL,
                Content TEXT NOT NULL,
                TokenCount INTEGER NOT NULL,
                SourceLocation TEXT,
                DocumentName TEXT,
                Vector BLOB
            );
            CREATE INDEX IF NOT EXISTS IX_Chunks_KB ON Chunks(KnowledgeBaseId);
            CREATE INDEX IF NOT EXISTS IX_Chunks_Doc ON Chunks(DocumentId);

            CREATE TABLE IF NOT EXISTS Conversations (
                Id TEXT PRIMARY KEY,
                Title TEXT NOT NULL,
                EngineKind INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Messages (
                Id TEXT PRIMARY KEY,
                ConversationId TEXT NOT NULL,
                Role INTEGER NOT NULL,
                Content TEXT NOT NULL,
                CitationsJson TEXT,
                AgentMode INTEGER,
                StepsJson TEXT,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DownloadedModels (
                Id TEXT PRIMARY KEY,
                ModelTag TEXT NOT NULL UNIQUE,
                DisplayName TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                SourceUrl TEXT,
                SizeBytes INTEGER NOT NULL DEFAULT 0,
                LocalPath TEXT,
                Status INTEGER NOT NULL,
                Digest TEXT,
                DownloadedAt TEXT
            );

            CREATE TABLE IF NOT EXISTS ProviderConfigs (
                Id TEXT PRIMARY KEY,
                ProviderType TEXT NOT NULL,
                DisplayName TEXT NOT NULL,
                BaseUrl TEXT,
                ApiKeyEncrypted TEXT,
                DefaultModel TEXT,
                IsDefault INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Memories (
                Id TEXT PRIMARY KEY,
                Kind INTEGER NOT NULL,
                Content TEXT NOT NULL,
                Importance REAL NOT NULL DEFAULT 0.5,
                CreatedAt TEXT NOT NULL,
                LastAccessedAt TEXT NOT NULL,
                AccessCount INTEGER NOT NULL DEFAULT 0,
                SessionId TEXT,
                Modality TEXT,
                RawDataPath TEXT,
                KnowledgeType TEXT,
                MetadataJson TEXT,
                Vector BLOB,
                ConsolidatedTo INTEGER
            );
            CREATE INDEX IF NOT EXISTS IX_Memories_Kind ON Memories(Kind);
            CREATE INDEX IF NOT EXISTS IX_Memories_Session ON Memories(SessionId);

            CREATE TABLE IF NOT EXISTS Skills (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Description TEXT NOT NULL DEFAULT '',
                Instruction TEXT NOT NULL DEFAULT '',
                Enabled INTEGER NOT NULL DEFAULT 0,
                BuiltIn INTEGER NOT NULL DEFAULT 0,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS McpServers (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Command TEXT NOT NULL,
                Arguments TEXT NOT NULL DEFAULT '',
                Enabled INTEGER NOT NULL DEFAULT 1,
                UpdatedAt TEXT NOT NULL
            );
            """;

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();

        MigrateLegacySchema();
        InitializeKeywordIndex();
    }

    /// <summary>全文检索索引（ChunksFts）是否可用。</summary>
    public bool KeywordIndexAvailable { get; private set; }

    /// <summary>
    /// 关键词检索索引：FTS5 虚拟表，词元由 TextTokenizer 预切好写入 Tokens 列，
    /// 用 bm25 排序取候选集，替代"拉全表 + 现场分词"的 O(N) 扫描。
    /// FTS5 不可用时只降级检索路径，不影响主流程。
    /// </summary>
    private void InitializeKeywordIndex()
    {
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS ChunksFts USING fts5(
                    ChunkId UNINDEXED,
                    Tokens,
                    tokenize = 'unicode61'
                );
                """;
            cmd.ExecuteNonQuery();
            KeywordIndexAvailable = true;
        }
        catch (SqliteException ex)
        {
            KeywordIndexAvailable = false;
            _log.Warn("Database", Texts.Format("log.db.ftsUnavailable", ex.Message));
        }
    }

    /// <summary>
    /// 兼容早期版本数据库：Chunks 补 Vector 列（纯托管向量索引）；
    /// Messages 补 AgentMode / StepsJson 列（Agent 范式轨迹）。
    /// </summary>
    private void MigrateLegacySchema()
    {
        EnsureColumn("Chunks", "Vector", "BLOB");
        EnsureColumn("Messages", "AgentMode", "INTEGER");
        EnsureColumn("Messages", "StepsJson", "TEXT");
    }

    private void EnsureColumn(string table, string column, string declType)
    {
        using var check = _connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        using var alter = _connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declType};";
        alter.ExecuteNonQuery();
    }

    public void Dispose() => _connection.Dispose();
}
