namespace AIKnowledgeBase.App.Services;

using AIKnowledgeBase.Core.Abstractions;
using Microsoft.Extensions.Configuration;

/// <summary>从 appsettings.json 读取的强类型配置。</summary>
public sealed class AppConfig
{
    public string Theme { get; init; } = "Light";
    public string OllamaBaseUrl { get; init; } = "http://localhost:11434";
    public string LocalChatModel { get; init; } = "qwen2.5:7b-instruct-q4_K_M";
    public string LocalEmbeddingModel { get; init; } = "bge-m3:latest";
    /// <summary>Embedding 来源：Auto（多级降级，默认）/ Onnx / Local / Online。</summary>
    public string EmbeddingSource { get; init; } = "Auto";
    /// <summary>Auto 模式下的尝试顺序，逗号分隔；默认优先本地 Ollama，其次内置模型，最后在线接口。</summary>
    public string EmbeddingFallbackOrder { get; init; } = "Local,Onnx,Online";
    /// <summary>内置 ONNX 模型目录；为空则取 models/bge-small-zh。</summary>
    public string EmbeddingOnnxDirectory { get; init; } = "";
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
    /// <summary>常规检索零命中时启用多级召回降级。</summary>
    public bool RetrievalFallbackEnabled { get; init; } = true;
    /// <summary>降级阶梯放宽后的最低分数。</summary>
    public double RetrievalRelaxedMinScore { get; init; } = 0.15;
    /// <summary>降级阶梯是否借用查询扩展器（有 LLM 调用成本，默认关闭）。</summary>
    public bool RetrievalAutoExpansion { get; init; }

    // ---- 引擎健康检查 ----
    /// <summary>单次连通性探测超时（毫秒）。</summary>
    public int EngineCheckTimeoutMs { get; init; } = 4000;
    /// <summary>当前引擎不可用时是否自动切换到另一侧可用引擎。</summary>
    public bool EngineAutoSwitch { get; init; } = true;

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
    /// <summary>是否向 Agent 开放 weather 工具。</summary>
    public bool ToolWeatherEnabled { get; set; } = true;
    /// <summary>是否向 Agent 开放 generate_ppt 工具（生成 .pptx 文件）。</summary>
    public bool ToolPptEnabled { get; set; } = true;
    /// <summary>是否启用模型原生 Function Calling（关闭后回退到提示词文本协议）。</summary>
    public bool ToolFunctionCallingEnabled { get; init; } = true;

    // ---- PPT 生成 ----
    /// <summary>生成的 .pptx 输出目录；为空则保存到应用数据目录下的 presentations。</summary>
    public string PptOutputDirectory { get; init; } = "";

    // ---- 向量数据库（Milvus） ----
    /// <summary>Milvus gRPC 端点，如 http://localhost:19530。</summary>
    public string VectorStoreEndpoint { get; init; } = "http://localhost:19530";
    /// <summary>Milvus 访问令牌；自建鉴权时为 user:password，Zilliz Cloud 为 API Key。</summary>
    public string VectorStoreToken { get; init; } = "";
    /// <summary>Milvus 数据库名。</summary>
    public string VectorStoreDatabase { get; init; } = "default";
    /// <summary>分块向量集合名。</summary>
    public string VectorStoreCollection { get; init; } = "aikb_chunk_vectors";
    /// <summary>Milvus 单次请求超时秒数。</summary>
    public int VectorStoreTimeoutSeconds { get; init; } = 5;
    /// <summary>向量维度；0 表示从第一条向量自动推断。</summary>
    public int VectorDimensions { get; init; }

    // ---- 日志系统 ----
    /// <summary>最低记录级别，设置页可运行时调整。</summary>
    public AppLogLevel LogMinimumLevel { get; init; } = AppLogLevel.Info;
    /// <summary>日志目录；为空则取应用数据目录下的 logs。</summary>
    public string LogDirectory { get; init; } = "";
    /// <summary>日志保留天数。</summary>
    public int LogRetentionDays { get; init; } = 14;
    /// <summary>单文件大小上限（MB）。</summary>
    public int LogMaxFileMb { get; init; } = 5;
    /// <summary>是否同时输出到调试器。</summary>
    public bool LogDebugOutput { get; init; } = true;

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

        var envMilvusEndpoint = Environment.GetEnvironmentVariable("AIKB_MILVUS_ENDPOINT");
        var envMilvusToken = Environment.GetEnvironmentVariable("AIKB_MILVUS_TOKEN");

        return new AppConfig
        {
            Theme = config["theme"] ?? "Light",
            OllamaBaseUrl = config["inference:ollamaBaseUrl"] ?? "http://localhost:11434",
            LocalChatModel = config["inference:localModel"] ?? "qwen2.5:7b-instruct-q4_K_M",
            LocalEmbeddingModel = config["embedding:model"] ?? config["inference:localEmbeddingModel"] ?? "bge-m3:latest",
            EmbeddingSource = config["embedding:source"] ?? "Auto",
            EmbeddingFallbackOrder = config["embedding:fallbackOrder"] ?? "Local,Onnx,Online",
            EmbeddingOnnxDirectory = string.IsNullOrWhiteSpace(config["embedding:onnxDirectory"])
                ? Path.Combine(modelsDir, "bge-small-zh")
                : Path.GetFullPath(config["embedding:onnxDirectory"]!, AppContext.BaseDirectory),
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
            RetrievalFallbackEnabled = !string.Equals(config["retrieval:enableFallback"], "false", StringComparison.OrdinalIgnoreCase),
            RetrievalRelaxedMinScore = double.TryParse(config["retrieval:relaxedMinScore"], out var rms) && rms > 0 ? rms : 0.15,
            RetrievalAutoExpansion = string.Equals(config["retrieval:autoExpansion"], "true", StringComparison.OrdinalIgnoreCase),
            EngineCheckTimeoutMs = int.TryParse(config["inference:healthCheckTimeoutMs"], out var ht) && ht > 0 ? ht : 4000,
            EngineAutoSwitch = !string.Equals(config["inference:autoSwitch"], "false", StringComparison.OrdinalIgnoreCase),
            ToolTimeEnabled = !string.Equals(config["tools:time"], "false", StringComparison.OrdinalIgnoreCase),
            ToolWebSearchEnabled = !string.Equals(config["tools:webSearch"], "false", StringComparison.OrdinalIgnoreCase),
            ToolBrowserChannel = config["tools:browserChannel"] ?? "chrome",
            ToolSearchMaxResults = int.TryParse(config["tools:maxResults"], out var mr) ? mr : 5,
            ToolIpLookupEnabled = !string.Equals(config["tools:ipLookup"], "false", StringComparison.OrdinalIgnoreCase),
            ToolWeatherEnabled = !string.Equals(config["tools:weather"], "false", StringComparison.OrdinalIgnoreCase),
            ToolPptEnabled = !string.Equals(config["tools:ppt"], "false", StringComparison.OrdinalIgnoreCase),
            ToolFunctionCallingEnabled = !string.Equals(config["tools:functionCalling"], "false", StringComparison.OrdinalIgnoreCase),
            PptOutputDirectory = config["storage:presentationsDirectory"] ?? "",
            VectorStoreEndpoint = !string.IsNullOrWhiteSpace(envMilvusEndpoint)
                ? envMilvusEndpoint
                : config["vectorStore:endpoint"] ?? "http://localhost:19530",
            VectorStoreToken = !string.IsNullOrWhiteSpace(envMilvusToken)
                ? envMilvusToken
                : config["vectorStore:token"] ?? "",
            VectorStoreDatabase = config["vectorStore:database"] ?? "default",
            VectorStoreCollection = config["vectorStore:collection"] ?? "aikb_chunk_vectors",
            VectorStoreTimeoutSeconds = int.TryParse(config["vectorStore:timeoutSeconds"], out var vst) && vst > 0 ? vst : 5,
            VectorDimensions = int.TryParse(config["vectorStore:dimensions"], out var vd) ? vd : 0,
            LogMinimumLevel = Enum.TryParse<AppLogLevel>(config["logging:minimumLevel"], true, out var lv)
                ? lv : AppLogLevel.Info,
            LogDirectory = config["logging:directory"] ?? "",
            LogRetentionDays = int.TryParse(config["logging:retentionDays"], out var rd) && rd > 0 ? rd : 14,
            LogMaxFileMb = int.TryParse(config["logging:maxFileMb"], out var mb) && mb > 0 ? mb : 5,
            LogDebugOutput = !string.Equals(config["logging:debugOutput"], "false", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string ResolveTessdataDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured, AppContext.BaseDirectory);
        return Path.Combine(AppContext.BaseDirectory, "tessdata");
    }
}
