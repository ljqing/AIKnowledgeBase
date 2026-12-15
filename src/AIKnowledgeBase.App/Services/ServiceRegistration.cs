namespace AIKnowledgeBase.App.Services;

using AIKnowledgeBase.App.ViewModels;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.AI.Onnx;
using AIKnowledgeBase.Infrastructure.Mcp;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.OCR;
using AIKnowledgeBase.Infrastructure.Parsing;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Ppt;
using AIKnowledgeBase.Infrastructure.Security;
using AIKnowledgeBase.Infrastructure.Skills;
using AIKnowledgeBase.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

/// <summary>应用服务组装：把 Core 接口绑定到 Infrastructure 实现。</summary>
public static class ServiceRegistration
{
    public static IServiceProvider Build(AppConfig config, IAppLogger? logger = null)
    {
        var log = logger ?? NullAppLogger.Instance;
        var services = new ServiceCollection();

        services.AddSingleton(log);
        services.AddSingleton(config);
        services.AddSingleton<AppDbContext>(_ => new AppDbContext(config.DatabasePath, log));
        services.AddSingleton<IChatStore, SqliteChatStore>();

        // 下载器链路：共享一个 OllamaClient（含 BaseAddress），其余按职责拆分
        services.AddSingleton(_ =>
        {
            var http = new HttpClient { BaseAddress = new Uri(NormalizeBaseUrl(config.OllamaBaseUrl)) };
            return new OllamaClient(http);
        });
        services.AddSingleton<RangeDownloadClient>(sp =>
        {
            var http = new HttpClient { BaseAddress = new Uri(NormalizeBaseUrl(config.OllamaBaseUrl)) };
            return new RangeDownloadClient(http);
        });
        services.AddSingleton<IModelDownloadStore, SqliteModelDownloadStore>();
        services.AddSingleton<OllamaModelDownloader>();
        services.AddSingleton<ResumableModelDownloader>(sp => new ResumableModelDownloader(
            sp.GetRequiredService<RangeDownloadClient>(),
            sp.GetRequiredService<OllamaClient>(),
            sp.GetRequiredService<OllamaModelDownloader>(),
            sp.GetRequiredService<IModelDownloadStore>(),
            config.ModelsDirectory));
        services.AddSingleton<IModelDownloader>(sp => sp.GetRequiredService<ResumableModelDownloader>());

        // 在线 API 配置链路
        var dataDir = Path.GetDirectoryName(config.DatabasePath) ?? AppContext.BaseDirectory;
        services.AddSingleton<ICredentialStore>(_ => new CredentialStore(dataDir));
        services.AddSingleton<IProviderConfigStore, SqliteProviderConfigStore>();
        services.AddSingleton<OnlineApiService>();

        // OCR：默认 Tesseract（原生库开箱即用），可配置禁用或替换实现
        if (config.OcrEnabled)
            services.AddSingleton<IOcrService>(_ => new TesseractOcrService(config.TessdataDirectory, config.OcrLanguage));
        else
            services.AddSingleton<IOcrService, NoOpOcrService>();

        // 文档解析 / 索引 / 检索链路
        services.AddSingleton<IDocumentParser>(sp => new CompositeDocumentParser(
            sp.GetService<IOcrService>(), log));
        services.AddSingleton<ITextChunker, TextChunker>();
        services.AddSingleton<IDocumentStore, SqliteDocumentStore>();
        // 向量数据库：Milvus（C# SDK / gRPC），SQLite 仅保留原始向量备份用于迁移与回填
        services.AddSingleton<IVectorStore>(sp => new MilvusVectorStore(
            sp.GetRequiredService<AppDbContext>(),
            new MilvusOptions
            {
                Endpoint = config.VectorStoreEndpoint,
                Token = config.VectorStoreToken,
                Database = config.VectorStoreDatabase,
                Collection = config.VectorStoreCollection,
                Dimensions = config.VectorDimensions,
                TimeoutSeconds = config.VectorStoreTimeoutSeconds
            },
            log));
        // Embedding：默认 Auto —— 按 fallbackOrder 依次探测（本地 Ollama → 内置 ONNX → 在线接口），
        // 第一个真正出向量的作为来源；运行期失效自动切下一级。
        // 显式写 Onnx / Local / Online 时只保留该来源，不做降级（便于排障时锁定单一来源）。
        services.AddSingleton<IEmbeddingProvider>(sp =>
        {
            var chain = BuildEmbeddingChain(config, sp, log);
            return chain.Count == 1 ? chain[0].Factory() : new FallbackEmbeddingProvider(chain, log);
        });
        // 查询扩展器（MQE/HyDE）：注入在线推理引擎，失败时自动降级原查询
        services.AddSingleton<QueryExpander>(sp => new QueryExpander(
            sp.GetService<IInferenceEngine>()));
        services.AddSingleton<IRetrievalService>(sp => new RetrievalService(
            sp.GetRequiredService<IVectorStore>(),
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            config.TopK,
            sp.GetService<QueryExpander>(),
            log,
            config.RetrievalFallbackEnabled,
            config.RetrievalRelaxedMinScore,
            config.RetrievalAutoExpansion));
        services.AddSingleton<IndexingService>(sp => new IndexingService(
            sp.GetRequiredService<IDocumentParser>(),
            sp.GetRequiredService<ITextChunker>(),
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<IVectorStore>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            new ChunkOptions { MaxTokens = config.ChunkTokens, OverlapTokens = config.OverlapTokens },
            log));
        // 历史数据向量回填（曾经向量化失败的分块 / 记忆），启动后后台跑一次
        services.AddSingleton(sp => new VectorBackfillService(
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<IVectorStore>(),
            sp.GetRequiredService<IEmbeddingProvider>(),
            sp.GetRequiredService<SqliteMemoryStore>(),
            log));

        // 推理引擎：本地 Ollama + 在线 API，对话页按选择调用
        services.AddSingleton<OllamaInferenceEngine>(sp => new OllamaInferenceEngine(
            sp.GetRequiredService<OllamaClient>(), config.LocalChatModel, log));
        services.AddSingleton<OnlineInferenceEngine>();
        services.AddSingleton<IInferenceEngine>(sp => sp.GetRequiredService<OnlineInferenceEngine>());

        // 引擎连通性探测：对话页据此显示状态、自动切换并禁用不可用的对话
        services.AddSingleton<IEngineHealthService>(sp => new EngineHealthService(
            sp.GetRequiredService<OllamaClient>(),
            sp.GetRequiredService<OnlineApiService>(),
            config.EngineCheckTimeoutMs,
            log));

        // 分层记忆系统（工作/情景/语义/感知），全部落在同一个 SQLite
        services.AddSingleton<SqliteMemoryStore>();
        services.AddSingleton<IMemoryManager>(sp => new MemoryManager(
            sp.GetRequiredService<SqliteMemoryStore>(),
            new MemoryConfig
            {
                WorkingMemoryCapacity = config.WorkingMemoryCapacity,
                WorkingMemoryTtlMinutes = config.WorkingMemoryTtlMinutes,
                AutoRecord = config.MemoryAutoRecord
            },
            // 记忆向量召回：与知识库共用同一个 Embedding；不可用时记忆自动降级纯词法
            sp.GetRequiredService<IEmbeddingProvider>()));
        services.AddSingleton<MemoryTool>();

        // Agent 工具：时间 + 无头浏览器联网搜索 + IP 归属地 + 天气查询 + PPT 生成
        services.AddSingleton(new TimeTool());
        services.AddSingleton(new WebSearchTool(
            config.ToolBrowserChannel, config.ToolSearchMaxResults));
        services.AddSingleton(new IpLookupTool());
        services.AddSingleton(new WeatherTool());
        services.AddSingleton(new PptTool(config.PptOutputDirectory));

        // 工具统一管理器：无参构造，工具由装配层逐个注册。
        // 新增工具只需实现 IAgentTool 并在此加一行 Register，管理器与编排器都不用改。
        services.AddSingleton<IToolManager>(sp =>
        {
            var tools = new ToolManager { Logger = log };
            tools.Register(new KnowledgeSearchTool(sp.GetRequiredService<IRetrievalService>()));
            tools.Register(new MemoryTool(sp.GetRequiredService<IMemoryManager>()));
            tools.Register(sp.GetRequiredService<TimeTool>());
            tools.Register(sp.GetRequiredService<WebSearchTool>());
            tools.Register(sp.GetRequiredService<IpLookupTool>());
            tools.Register(sp.GetRequiredService<WeatherTool>());
            tools.Register(sp.GetRequiredService<PptTool>());
            return tools;
        });

        // Agent 多轮编排（Direct / ReAct / Plan-and-Solve），工具全部经 IToolManager 调度
        services.AddSingleton<IAgentOrchestrator>(sp => new AgentOrchestrator(
            sp.GetRequiredService<IToolManager>()));

        // 技能（提示词方法论）与 MCP 服务器（外部工具）：都落在同一个 SQLite
        services.AddSingleton<ISkillCatalog, SqliteSkillCatalog>();
        services.AddSingleton<IMcpServerStore, SqliteMcpServerStore>();
        // MCP 运行时：连接成功后把服务器工具注册进同一个 IToolManager，与内置工具并列
        services.AddSingleton(sp => new McpRuntime(
            sp.GetRequiredService<IToolManager>(), log));

        // PPT 生成：知识库检索（可选）→ 模型大纲 → OpenXML 排版
        services.AddSingleton(sp => new PptGenerationService(
            sp.GetRequiredService<IRetrievalService>(),
            PptOutput.ResolveDirectory(config.PptOutputDirectory),
            log));

        // ViewModel
        services.AddSingleton<KnowledgeBaseViewModel>();
        services.AddSingleton<DocumentLibraryViewModel>();
        services.AddSingleton<ModelLibraryViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<SkillLibraryViewModel>();
        services.AddSingleton<McpServerViewModel>();
        services.AddSingleton<ChatViewModel>();
        services.AddSingleton<PptGeneratorViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services.BuildServiceProvider();
    }

    private static string NormalizeBaseUrl(string url)
        => url.EndsWith('/') ? url : url + "/";

    /// <summary>
    /// 按配置生成嵌入候选链。Auto 读 fallbackOrder（逗号分隔），其余取值只留一个来源。
    /// 探测超时的含义不同：本地 ONNX 首次要下载 23MB 模型，给足 10 分钟；
    /// Ollama 只是本机连接，8 秒连不上就是真的没有；在线接口留 20 秒。
    /// </summary>
    private static List<EmbeddingCandidate> BuildEmbeddingChain(
        AppConfig config, IServiceProvider sp, IAppLogger log)
    {
        var source = (config.EmbeddingSource ?? "").Trim().ToLowerInvariant();
        var keys = source is "" or "auto" or "fallback"
            ? config.EmbeddingFallbackOrder
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => k.ToLowerInvariant())
            : new[] { source };

        var chain = new List<EmbeddingCandidate>();
        foreach (var key in keys.Distinct())
        {
            switch (key)
            {
                case "local":
                    chain.Add(new EmbeddingCandidate(
                        Texts.Format("embedding.label.local", config.LocalEmbeddingModel),
                        EmbeddingKind.Local,
                        () => new OllamaEmbeddingProvider(
                            sp.GetRequiredService<OllamaClient>(), config.LocalEmbeddingModel),
                        TimeSpan.FromSeconds(8)));
                    break;
                case "online":
                    chain.Add(new EmbeddingCandidate(
                        Texts.Get("embedding.label.online"),
                        EmbeddingKind.Online,
                        () => new OnlineEmbeddingProvider(sp.GetRequiredService<OnlineApiService>()),
                        TimeSpan.FromSeconds(20)));
                    break;
                case "onnx":
                    chain.Add(new EmbeddingCandidate(
                        Texts.Get("embedding.label.onnx"),
                        EmbeddingKind.Onnx,
                        () => new OnnxEmbeddingProvider(config.EmbeddingOnnxDirectory, log),
                        TimeSpan.FromMinutes(10)));
                    break;
            }
        }

        // 配置写错了也别让记忆和检索整条废掉：兜底到内置模型
        if (chain.Count == 0)
            chain.Add(new EmbeddingCandidate(
                Texts.Get("embedding.label.onnx"),
                EmbeddingKind.Onnx,
                () => new OnnxEmbeddingProvider(config.EmbeddingOnnxDirectory, log),
                TimeSpan.FromMinutes(10)));

        return chain;
    }
}
