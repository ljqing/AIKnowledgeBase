namespace AIKnowledgeBase.Core.Models;

/// <summary>
/// 一条技能：一段可复用的做事方法（提示词），启用后随每轮对话注入 system prompt。
/// 与工具的区别：技能不产生工具调用，只改变模型的回答方式与输出规范。
/// </summary>
public sealed record SkillDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    /// <summary>具体做法：输出结构、语气、检查项等，注入时原样拼进提示词。</summary>
    public string Instruction { get; init; } = "";
    public bool Enabled { get; init; }
    /// <summary>应用自带技能：可停用、可删除，首次启动时播种。</summary>
    public bool BuiltIn { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// 一个 MCP 服务器：本地 stdio 子进程，通过 JSON-RPC 暴露工具。
/// 连接成功后其工具会注册进 Agent 工具管理器，对话里可像内置工具一样调用。
/// </summary>
public sealed record McpServerDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    /// <summary>可执行文件，例如 python / npx / node。</summary>
    public required string Command { get; init; }
    /// <summary>命令行参数，单行，按空格切分（支持双引号包裹的路径）。</summary>
    public string Arguments { get; init; } = "";
    /// <summary>关闭后不参与连接与工具注册。</summary>
    public bool Enabled { get; init; } = true;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>MCP 服务器 tools/list 返回的单个工具描述。</summary>
public sealed record McpToolInfo
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    /// <summary>入参 JSON Schema 原文，用于生成调用说明与参数映射。</summary>
    public string InputSchemaJson { get; init; } = "{}";
}