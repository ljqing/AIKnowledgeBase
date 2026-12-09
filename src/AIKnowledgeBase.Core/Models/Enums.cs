namespace AIKnowledgeBase.Core.Models;

public enum EngineKind
{
    Local,
    Online
}

public enum EmbeddingKind
{
    Local,
    Online
}

public enum DocumentStatus
{
    Pending,
    Parsing,
    Chunking,
    Embedding,
    Indexed,
    Failed
}

public enum ModelKind
{
    Generate,
    Embedding
}

public enum DownloadStatus
{
    Downloading,
    Ready,
    Failed,
    Paused
}

public enum MessageRole
{
    User,
    Assistant
}
