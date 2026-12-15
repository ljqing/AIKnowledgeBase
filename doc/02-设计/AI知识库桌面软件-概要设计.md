# AI 知识库桌面软件 — 概要设计

> 对应文档：《AI知识库桌面软件-需求说明文档》V1.0
> 编写日期：2026-11-21
> 说明：本文档描述"怎么做"的总体方案，具体到类与方法的细节留待详细设计。

---

## 1. 设计概述

### 1.1 设计目标

1. **本地优先**：文档、向量、对话记录默认全部存储在用户设备，不依赖云端。
2. **引擎可插拔**：本地 AI 与在线 API 通过统一接口抽象，切换不影响上层业务。
3. **一套代码跨平台**：Windows / macOS / Linux 共用 UI 与核心逻辑，仅平台差异部分做条件适配。
4. **增量索引**：文档变化只处理变更部分，避免全量重建。
5. **隐私可控**：任何向外发送数据的行为都由用户显式配置触发，并有明确提示。
6. **模型自管理**：模型由应用内下载器获取，用户无需接触命令行；下载、校验、注册、删除形成闭环。

### 1.2 设计原则

- 分层解耦：UI 层不直接访问存储与推理，全部经应用服务层。
- 依赖倒置：解析、向量化、检索、推理均面向接口编程，便于替换实现。
- 失败隔离：单文档解析 / 单条请求失败不影响整体流程。
- 避免过度设计：V1 不引入服务端、消息队列、多用户权限等复杂设施。

---

## 2. 总体架构

### 2.1 架构图

```mermaid
graph TB
    subgraph UI["表现层 (Avalonia 11 / .NET 8)"]
        A1[知识库视图]
        A2[文档导入视图]
        A3[对话视图]
        A4[设置视图]
        A5[模型库视图]
    end

    subgraph APP["应用服务层"]
        B1[KnowledgeBaseService]
        B2[IngestionService]
        B3[IndexingService]
        B4[RetrievalService]
        B5[ChatService]
        B6[SettingsService]
        B7[ModelDownloadService]
    end

    subgraph CORE["领域核心层 (接口抽象)"]
        C1[IDocumentParser]
        C2[ITextChunker]
        C3[IEmbeddingProvider]
        C4[IVectorStore]
        C5[IInferenceEngine]
        C6[IModelDownloader]
    end

    subgraph INFRA["基础设施层"]
        D1[(SQLite<br/>本地元数据库)]
        D8[(Milvus<br/>向量数据库)]
        D2[PDF/DOCX/MD 解析器]
        D3[Ollama 本地服务]
        D4[在线 Provider API<br/>OpenAI 兼容协议]
        D5[系统凭据存储<br/>DPAPI/Keychain/libsecret]
        D6[文件系统 / 日志]
        D7[模型仓库<br/>Ollama Registry / 自定义源]
    end

    A1 --> B1
    A2 --> B2
    A3 --> B5
    A4 --> B6
    A5 --> B7
    B2 --> C1 & C2
    B2 --> B3
    B3 --> C3 & C4
    B5 --> B4 --> C3 & C4
    B5 --> C5
    B7 --> C6
    C1 --> D2
    C3 --> D3
    C4 --> D8
    C5 --> D3
    C5 --> D4
    C6 --> D3
    C6 --> D7
    B6 --> D5
    C6 --> D1
    B1 & B5 --> D1
```

### 2.2 分层职责

| 层 | 职责 | 关键约束 |
| --- | --- | --- |
| 表现层 | 页面、交互、流式渲染、状态展示 | 只依赖应用服务层，禁止直接访问数据库 / HTTP |
| 应用服务层 | 编排业务流程、事务边界、状态机 | 不感知具体 UI 与具体 Provider 实现 |
| 领域核心层 | 定义能力接口与领域模型 | 纯接口 / POCO，无外部依赖 |
| 基础设施层 | 存储、解析、推理引擎、系统能力 | 实现核心层接口，可被替换 |

---

## 3. 技术选型

| 领域 | 选型 | 理由 |
| --- | --- | --- |
| UI 框架 | Avalonia 11 + .NET 8 | 一套 XAML 跨 Win / macOS / Linux，团队已有积累 |
| MVVM | CommunityToolkit.Mvvm 8.x | 源生成器减少样板代码，团队熟悉 |
| 元数据存储 | SQLite + Microsoft.Data.Sqlite | 零服务、单文件、跨平台，适合单机应用 |
| 向量检索 | Milvus（官方 C# SDK / gRPC） | 独立向量数据库，COSINE 检索与标量过滤；通过 `Milvus.Client` 3.x gRPC 接入，经内部 `IMilvusGateway` 隔离便于测试，SQLite 保留原始向量备份用于迁移与回填 |
| PDF 解析 | PdfPig | 纯 .NET，无原生依赖，跨平台友好 |
| DOCX 解析 | DocumentFormat.OpenXml | 官方库，稳定 |
| Markdown | Markdig | 轻量，保留标题层级 |
| AI 调用 | 自研轻量适配器（HttpClient） | 统一 OpenAI 兼容协议，避免过度依赖重型 SDK；必要时可引入 Semantic Kernel |
| 本地引擎 | Ollama HTTP API | 安装简单，生态成熟，同时提供生成与 Embedding |
| 模型下载 | 应用内下载器：调用 Ollama `POST /api/pull` 并解析流式进度 | 用户免 CLI；进度 / 取消 / 校验 / 目录由应用统一管理；`IModelDownloader` 预留直连 GGUF 仓库的实现替换 |
| 配置 | `appsettings.json` + 用户数据目录 | 与现有项目习惯一致，单一真源 |
| 日志 | Serilog（文件 sink，日志脱敏） | 结构化、按天滚动 |
| 凭据加密 | DPAPI / Keychain / libsecret（按平台） | API Key 不明文落盘 |
| 打包 | Win: Inno Setup / MSIX；macOS: .app + dmg；Linux: deb / AppImage | 覆盖主流安装方式 |

---

## 4. 模块划分

| 模块 | 职责 | 主要组成 |
| --- | --- | --- |
| KnowledgeBaseModule | 知识库 CRUD、文档元数据管理 | KnowledgeBaseService、DocumentRepository |
| IngestionModule | 文件读取、解析、切分、状态上报 | PdfParser、DocxParser、MarkdownParser、TextChunker |
| IndexingModule | 向量化、写入向量库、增量索引 | IndexingService、EmbeddingProvider（本地 / 在线） |
| RetrievalModule | 向量检索、关键字检索、混合排序 | RetrievalService、HybridRanker |
| InferenceModule | Prompt 构造、流式生成、引擎切换 | LocalOllamaEngine、OnlineApiEngine、PromptBuilder |
| ModelDownloadModule | 模型库浏览、下载进度、断点续传、完整性校验、模型文件清理 | ModelDownloadService、OllamaModelDownloader、DownloadedModelRepository |
| ChatModule | 会话管理、上下文维护、引用溯源渲染 | ChatService、ConversationRepository |
| SettingsModule | 引擎 / Embedding / 目录 / 主题配置 | SettingsService、ConfigStore |
| BackupModule | 备份导出与恢复 | BackupService |
| Infrastructure | 数据库、凭据、日志、平台适配 | AppDbContext、CredentialStore、PlatformPathProvider |

---

## 5. 关键流程设计

### 5.1 文档导入与索引流程

```mermaid
sequenceDiagram
    participant U as 用户
    participant UI as 文档视图
    participant IS as IngestionService
    participant IX as IndexingService
    participant EP as IEmbeddingProvider
    participant VS as IVectorStore

    U->>UI: 拖拽导入文档
    UI->>IS: ImportAsync(files, kbId)
    IS->>IS: 计算文件哈希，去重判断
    IS->>IS: 按扩展名选择 Parser 解析文本
    IS->>IS: TextChunker 切分（保留页码/标题元数据）
    IS->>IX: IndexAsync(chunks)
    IX->>EP: EmbedAsync(chunkTexts)
    EP-->>IX: vectors
    IX->>VS: UpsertAsync(chunks + vectors)
    VS-->>IX: 完成
    IX-->>UI: 状态更新为"已索引"
```

**要点**：以文件哈希作为去重与增量判断依据；向量写入与文档状态更新放在同一逻辑事务中，失败时标记为"索引失败"并记录原因。

### 5.2 RAG 问答流程

```mermaid
sequenceDiagram
    participant U as 用户
    participant CV as 对话视图
    participant CS as ChatService
    participant RS as RetrievalService
    participant EP as IEmbeddingProvider
    participant VS as IVectorStore
    participant IE as IInferenceEngine

    U->>CV: 输入问题
    CV->>CS: AskAsync(question, conversationId)
    CS->>RS: RetrieveAsync(question, scope)
    RS->>EP: EmbedAsync(question)
    EP-->>RS: queryVector
    RS->>VS: SearchAsync(queryVector, topK)
    VS-->>RS: 候选片段
    RS-->>CS: 排序后的片段 + 来源信息
    CS->>CS: PromptBuilder 组装上下文 + 历史
    CS->>IE: GenerateAsync(prompt, stream)
    IE-->>CS: 流式 token
    CS-->>CV: 流式渲染 + 引用角标
```

**要点**：检索与生成解耦；引用角标依赖 Chunk 中保存的 `DocumentId + SourceLocation`；上下文超限时按时间裁剪早期消息。

### 5.3 应用内模型下载流程

```mermaid
sequenceDiagram
    participant U as 用户
    participant MV as 模型库视图
    participant MS as ModelDownloadService
    participant MD as IModelDownloader
    participant OR as Ollama / 模型仓库
    participant DB as 本地元数据

    U->>MV: 选择模型并点击下载
    MV->>MS: DownloadAsync(modelTag)
    MS->>DB: 检查可用空间与已有记录
    MS->>MD: PullAsync(modelTag, progressStream)
    MD->>OR: POST /api/pull（流式）
    loop 下载中
        OR-->>MD: 进度块（百分比 / 字节 / 状态）
        MD-->>MS: DownloadProgress
        MS-->>MV: 刷新进度、速度、剩余时间
    end
    OR-->>MD: 完成 + Digest
    MD-->>MS: 校验结果
    MS->>DB: 写入 DownloadedModels 记录
    MS-->>MV: 提示完成并刷新模型列表
```

**要点**：取消操作通过 `CancellationToken` 传播到 pull 流；断点续传依赖 Ollama pull 的续传能力，应用层负责状态持久化与重试入口；Digest 校验失败时清理残片并标记失败。

### 5.4 推理引擎切换与降级

- `IInferenceEngine.Kind` 标识 Local / Online，UI 据此展示当前引擎。
- ChatService 持有当前引擎实例（由工厂按设置创建）；切换时仅替换实例，不重建会话。
- 在线请求失败（超时 / 401 / 429 / 5xx）时：抛出可识别异常 → ChatService 捕获 → 若本地引擎可用，提示用户并自动重试用本地引擎生成。

---

## 6. 数据设计

### 6.1 核心实体

- **KnowledgeBase**：知识库，聚合一组文档与独立索引。
- **Document**：导入的文档，含哈希、状态、错误信息。
- **Chunk**：文本片段，含内容、Token 数、来源位置、向量。
- **Conversation / Message**：会话与消息，Message 保存引用 JSON。
- **DownloadedModel**：应用内下载的模型记录，含来源、体积、用途、状态与 Digest。
- **ProviderConfig**：在线服务商配置，含加密后的 API Key。
- **AppSetting**：键值形式的系统设置。

### 6.2 数据表结构

| 表 | 关键字段 | 说明 |
| --- | --- | --- |
| `KnowledgeBases` | Id, Name, Description, CreatedAt, UpdatedAt | 知识库主表 |
| `Documents` | Id, KnowledgeBaseId, FileName, FilePath, FileHash, Status, ErrorMessage, IndexedAt | 文档与索引状态；FileHash 用于增量判断 |
| `Chunks` | Id, DocumentId, KnowledgeBaseId, Content, TokenCount, SourceLocation, Vector BLOB | 片段与向量（Vector 为本地原始向量备份；分块向量索引由 Milvus 集合承载） |
| `Conversations` | Id, Title, EngineKind, CreatedAt, UpdatedAt | 会话 |
| `Messages` | Id, ConversationId, Role, Content, CitationsJson, CreatedAt | 消息与引用溯源数据 |
| `DownloadedModels` | Id, ModelTag, DisplayName, Kind(Generate/Embedding), SourceUrl, SizeBytes, LocalPath, Status(Downloading/Ready/Failed), Digest, DownloadedAt | 模型下载记录；Digest 用于完整性校验，LocalPath 指向模型目录 |
| `ProviderConfigs` | Id, ProviderType, DisplayName, BaseUrl, ApiKeyEncrypted, DefaultModel, IsDefault | 在线 Provider 配置 |
| `AppSettings` | Key, Value | 系统设置（单一真源为 appsettings.json + 用户覆盖） |

---

## 7. 接口设计

### 7.1 领域服务接口（C# 示意）

```csharp
// 文档解析：按扩展名选择实现
public interface IDocumentParser
{
    bool CanParse(string extension);
    Task<ParsedDocument> ParseAsync(string filePath, CancellationToken ct);
}

// 文本切分
public interface ITextChunker
{
    IReadOnlyList<TextChunk> Chunk(ParsedDocument doc, ChunkOptions options);
}

// 向量化（本地 / 在线两种实现）
public interface IEmbeddingProvider
{
    EmbeddingKind Kind { get; }
    Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct);
}

// 向量存储（Milvus 实现）
public interface IVectorStore
{
    Task UpsertAsync(IReadOnlyList<TextChunk> chunks, IReadOnlyList<float[]> vectors, CancellationToken ct);
    Task<IReadOnlyList<SearchResult>> SearchAsync(float[] query, int topK, Guid? kbId, CancellationToken ct);
    Task DeleteByDocumentAsync(Guid documentId, CancellationToken ct);
}

// 检索
public interface IRetrievalService
{
    Task<IReadOnlyList<SearchResult>> RetrieveAsync(string question, RetrievalScope scope, CancellationToken ct);
}

// 推理引擎（本地 Ollama / 在线 API）
public interface IInferenceEngine
{
    EngineKind Kind { get; }
    IAsyncEnumerable<string> GenerateAsync(ChatRequest request, CancellationToken ct);
}

// 应用内模型下载器（当前实现委托 Ollama pull API）
public interface IModelDownloader
{
    IAsyncEnumerable<DownloadProgress> DownloadAsync(ModelDownloadRequest request, CancellationToken ct);
    Task CancelAsync(string modelTag, CancellationToken ct);
    Task DeleteAsync(string modelTag, CancellationToken ct);
    Task<IReadOnlyList<InstalledModel>> ListInstalledAsync(CancellationToken ct);
}

public record DownloadProgress(
    string ModelTag, double Percent, long BytesDownloaded,
    long TotalBytes, string Stage);
```

### 7.2 Prompt 构造约定

- 系统提示词固定包含："仅依据提供的上下文回答；若上下文不足，明确说明不知道；在回答末尾标注引用编号。"
- 上下文按 Chunk 拼接，每段前缀 `[来源: 文档名, 页码/标题]`。
- 历史消息最多保留 N 轮（默认 5 轮），超出部分裁剪。

### 7.3 本地 Ollama 接口

- `GET /api/tags`：获取已安装模型列表。
- `POST /api/chat`：流式生成（`stream: true`），用于问答。
- `POST /api/embed`：批量 Embedding，用于索引与检索。
- `POST /api/pull`：流式返回下载进度，应用内下载器据此渲染进度条；模型文件由 Ollama 拉取。
- `DELETE /api/delete`：删除已下载模型。

---

## 8. 跨平台与部署设计

| 平台 | 发布方式 | 注意事项 |
| --- | --- | --- |
| Windows | 自包含单文件 + Inno Setup 安装包 | 复用现有 `build-windows.bat` 版本号参数约定 |
| macOS | `.app` Bundle + dmg | 需签名 / 公证才能免 Gatekeeper 提示；Keychain 存取 Key |
| Linux | deb / AppImage（含 arm64 / loongarch64） | libsecret 凭据后端；通过 gRPC 连接外部 Milvus 服务，无原生扩展依赖 |

**平台抽象**：通过 `PlatformPathProvider` 统一数据目录（Win: `%APPDATA%`，macOS: `~/Library/Application Support`，Linux: `$XDG_DATA_HOME`）；通过 `ICredentialStore` 按平台选择加密后端。

**模型分发策略**：模型不随安装包分发（保持安装包约 200 MB），首次使用由应用内下载器按需获取。macOS 需注意 Sandbox 下模型目录的读写权限；Linux loongarch64 需验证所选量化模型与 CPU 指令集的兼容性。

---

## 9. 安全与隐私设计

1. API Key 使用系统凭据存储加密，不明文写入配置文件；日志中脱敏。
2. "完全离线"标识只有在**推理引擎与 Embedding 均为本地**时才显示，避免误导用户。
3. 在线请求前，在界面明确显示"将向 {Provider} 发送检索片段"的提示（可在设置中关闭重复提醒）。
4. 数据目录权限设为当前用户独占；备份包可选加密。
5. 模型下载仅从用户确认的仓库地址获取，界面展示模型来源与许可信息；Digest 校验失败的模型不得投入使用。

---

## 10. 性能与扩展性考虑

- 向量检索由 Milvus 集合承载（AUTOINDEX + COSINE，按知识库标量过滤），Chunk 表按 `KnowledgeBaseId` 建立索引；Milvus 不可用时降级 FTS5 关键词检索。
- Embedding 批量调用（一次请求多个 Chunk），减少 HTTP 往返。
- 索引构建采用后台任务 + 进度上报，不阻塞 UI；支持取消。
- 下载进度以流式事件驱动 UI 刷新，避免轮询；下载任务与索引任务共用并发上限控制，防止争抢带宽 / CPU。
- 通过 `IVectorStore` / `IEmbeddingProvider` / `IInferenceEngine` / `IModelDownloader` 四个接口，后续可替换为 LanceDB、其他 Embedding、模型服务或直连 GGUF 下载源，无需改动上层。

---

## 11. 待定问题（Open Issues）

**已确认决策（2026-11-21）**：模型由应用内下载器下载与管理，不引导用户使用 Ollama CLI。

1. **默认 Embedding 模型**：本地默认用 `bge-m3` 还是 `nomic-embed-text`？需结合中文效果与模型体积评测后确定。
2. **OCR 支持范围**：V1 是否包含扫描 PDF 的 OCR？若包含，跨平台 OCR 引擎选型（Tesseract / PaddleOCR）需单独评估。
3. **Milvus 部署方式（已明确）**：桌面端默认连接本地/远程 Milvus gRPC 服务（`http://localhost:19530`），集合自动创建；无 Docker 环境可使用 Milvus Lite 本地 gRPC 服务，应用不绑定具体部署形态。
4. **混合检索权重默认值**：需通过小样本评测确定初始值。
