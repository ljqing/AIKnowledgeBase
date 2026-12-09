namespace AIKnowledgeBase.App.Services;

using Microsoft.Extensions.Configuration;

/// <summary>从 appsettings.json 读取的强类型配置。</summary>
public sealed class AppConfig
{
    public string Theme { get; init; } = "Light";
    public string OllamaBaseUrl { get; init; } = "http://localhost:11434";
    public string LocalChatModel { get; init; } = "qwen2.5:7b-instruct-q4_K_M";
    public string LocalEmbeddingModel { get; init; } = "bge-m3:latest";
    public string DefaultEngine { get; init; } = "Local";
    public string DatabasePath { get; init; } = "";
    public string ModelsDirectory { get; init; } = "";
    public int ChunkTokens { get; init; } = 512;
    public int OverlapTokens { get; init; } = 50;
    public int TopK { get; init; } = 5;

    /// <summary>是否启用 OCR（扫描 PDF / 图片）。关闭后扫描件只记录无文本层提示。</summary>
    public bool OcrEnabled { get; init; } = true;
    /// <summary>OCR 语言包代码，如 chi_sim / eng / chi_sim+eng。</summary>
    public string OcrLanguage { get; init; } = "chi_sim";
    /// <summary>含 .traineddata 的目录；为空则用应用目录下 tessdata。</summary>
    public string TessdataDirectory { get; init; } = "";

    // ---- 记忆系统 ----
    /// <summary>是否启用分层记忆（工作/情景/语义/感知）。运行时可在设置页切换。</summary>
    public bool MemoryEnabled { get; set; } = true;
    /// <summary>是否把对话自动写入记忆。</summary>
    public bool MemoryAutoRecord { get; set; } = true;
    public int WorkingMemoryCapacity { get; init; } = 50;
    public int WorkingMemoryTtlMinutes { get; init; } = 60;

    // ---- 检索增强 ----
    /// <summary>启用 MQE 多查询扩展（会增加 LLM 调用）。</summary>
    public bool RetrievalMqeEnabled { get; set; }
    /// <summary>启用 HyDE 假设文档嵌入。</summary>
    public bool RetrievalHydeEnabled { get; set; }

    // ---- Agent 工具 ----
    /// <summary>是否向 Agent 开放 time 工具。</summary>
    public bool ToolTimeEnabled { get; set; } = true;
    /// <summary>是否向 Agent 开放 web_search 无头浏览器联网搜索工具。</summary>
    public bool ToolWebSearchEnabled { get; set; } = true;
    /// <summary>无头浏览器通道：chrome / msedge / chromium。</summary>
    public string ToolBrowserChannel { get; init; } = "chrome";
    /// <summary>联网搜索返回结果条数。</summary>
    public int ToolSearchMaxResults { get; init; } = 5;
    /// <summary>是否向 Agent 开放 ip 归属地查询工具。</summary>
    public bool ToolIpLookupEnabled { get; set; } = true;
    /// <summary>是否向 Agent 开放天气查询工具。</summary>
    public bool ToolWeatherEnabled { get; set; } = true;

    // ---- 本地向量数据库（sqlite-vec） ----
    /// <summary>向量维度；0 表示从第一条向量自动推断。</summary>
    public int VectorDimensions { get; init; }
    /// <summary>sqlite-vec 扩展路径；为空则按当前 RID 自动定位。</summary>
    public string VectorExtensionPath { get; init; } = "";

    public static AppConfig Load(string basePath)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        var dataDir = config["storage:dataDirectory"];
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIKnowledgeBase");

        var modelsDir = config["storage:modelsDirectory"];
        if (string.IsNullOrWhiteSpace(modelsDir))
            modelsDir = Path.Combine(dataDir, "models");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(modelsDir);

        return new AppConfig
        {
            Theme = config["theme"] ?? "Light",
            OllamaBaseUrl = config["inference:ollamaBaseUrl"] ?? "http://localhost:11434",
            LocalChatModel = config["inference:localModel"] ?? "qwen2.5:7b-instruct-q4_K_M",
            LocalEmbeddingModel = config["inference:localEmbeddingModel"] ?? "bge-m3:latest",
            DefaultEngine = config["inference:defaultEngine"] ?? "Local",
            DatabasePath = Path.Combine(dataDir, "knowledge.db"),
            ModelsDirectory = modelsDir,
            ChunkTokens = int.TryParse(config["indexing:chunkTokens"], out var c) ? c : 512,
            OverlapTokens = int.TryParse(config["indexing:overlapTokens"], out var o) ? o : 50,
            TopK = int.TryParse(config["indexing:topK"], out var k) ? k : 5,
            OcrEnabled = !string.Equals(config["ocr:enabled"], "false", StringComparison.OrdinalIgnoreCase),
            OcrLanguage = config["ocr:language"] ?? "chi_sim",
            TessdataDirectory = ResolveTessdataDirectory(config["ocr:tessdataDirectory"]),
            MemoryEnabled = !string.Equals(config["memory:enabled"], "false", StringComparison.OrdinalIgnoreCase),
            MemoryAutoRecord = !string.Equals(config["memory:autoRecord"], "false", StringComparison.OrdinalIgnoreCase),
            WorkingMemoryCapacity = int.TryParse(config["memory:workingCapacity"], out var wc) ? wc : 50,
            WorkingMemoryTtlMinutes = int.TryParse(config["memory:workingTtlMinutes"], out var wt) ? wt : 60,
            RetrievalMqeEnabled = string.Equals(config["retrieval:enableMqe"], "true", StringComparison.OrdinalIgnoreCase),
            RetrievalHydeEnabled = string.Equals(config["retrieval:enableHyde"], "true", StringComparison.OrdinalIgnoreCase),
            ToolTimeEnabled = !string.Equals(config["tools:time"], "false", StringComparison.OrdinalIgnoreCase),
            ToolWebSearchEnabled = !string.Equals(config["tools:webSearch"], "false", StringComparison.OrdinalIgnoreCase),
            ToolBrowserChannel = config["tools:browserChannel"] ?? "chrome",
            ToolSearchMaxResults = int.TryParse(config["tools:maxResults"], out var mr) ? mr : 5,
            ToolIpLookupEnabled = !string.Equals(config["tools:ipLookup"], "false", StringComparison.OrdinalIgnoreCase),
            ToolWeatherEnabled = !string.Equals(config["tools:weather"], "false", StringComparison.OrdinalIgnoreCase),
            VectorDimensions = int.TryParse(config["vectorStore:dimensions"], out var vd) ? vd : 0,
            VectorExtensionPath = config["vectorStore:extensionPath"] ?? ""
        };
    }

    private static string ResolveTessdataDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured, AppContext.BaseDirectory);
        return Path.Combine(AppContext.BaseDirectory, "tessdata");
    }
}
