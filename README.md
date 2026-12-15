# 知库 · AI 知识库桌面软件

> **本地优先的跨平台 RAG 桌面应用**：把你的文档变成可对话的知识库，数据留在设备，推理引擎自由切换。

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)
![Avalonia](https://img.shields.io/badge/Avalonia-12.1.6-8B5CF6)
![Milvus](https://img.shields.io/badge/vector%20db-Milvus-00A1EA)
![Tests](https://img.shields.io/badge/tests-318%20passed-brightgreen)

---

## 核心特性

- **本地优先，隐私可控** — 文档、元数据、对话与记忆落在本地 SQLite，分块向量由自托管的 Milvus 管理；只有显式配置在线 API 并发起提问时，检索片段与上下文才会离开设备。
- **双引擎推理** — 本地 Ollama（`/api/chat` NDJSON 流式）与在线 OpenAI 兼容 API（SSE 流式）随时切换，在线失败可降级本地。
- **应用内模型下载** — 模型获取、进度查看、暂停/恢复、断点续传（HTTP Range + `.part` + SHA-256）全部在界面完成，无需命令行。
- **知识库与文档管理** — 知识库独立建库；支持 PDF / DOCX / TXT / Markdown / HTML 导入，自动解析、切分、向量化并建立索引。
- **Milvus 向量数据库** — 分块向量通过 [Milvus](https://milvus.io/) 官方 C# SDK（`Milvus.Client`，gRPC）写入与检索，COSINE 相似度、按知识库过滤、维度自适应自动重建集合；首次启动从 SQLite 历史向量自动迁移导入，SQLite 保留原始向量备份用于缺失回填；Milvus 不可用时检索自动降级关键词检索，索引仍保留文本。
- **OCR 识别** — Tesseract 5 + `chi_sim` 语言包，处理图片与扫描版 PDF；文本层不可用的页逐页回退 OCR（单文档上限 50 页），OCR 不可用或无可用文本时明确报错或跳过该页，不写入占位内容。
- **解析清洗流水线** — PDF 两遍扫描：按基线聚类重建文本行（保留英文词间空格），识别并剔除跨页页眉页脚、装饰页码与行尾孤立页码；封面/版权页与目录页自动跳过，重复页只保留一份；过滤页脚残留碎片（保留英文、数字与短标题块）；统一去控制符、私用区乱码、汉字间伪空格；文本层按「有效字符比例」判可用性，伪文本改走 OCR，仍不可用的页直接跳过、不入索引。
- **按 token 精确切分** — 中文 1 字 = 1 token，窗口与重叠都按 token 计算，句末回退后从实际块尾反推重叠，不跳字；过短碎片（默认 <8 token）仅在同来源位置内合并，且按合并后实际 token 数校验上限。
- **FTS5 关键词索引** — 分块入库时同事务写入 `ChunksFts`（中文单字 + bigram、英文/数字整词，`unicode61`），检索先按 bm25 取候选再按统一口径重排；长问句的词元均匀抽样保留首尾，索引不可用时自动退回全表扫描。
- **RAG 问答与引用溯源** — 检索 TopK 片段注入上下文，回答标注来源文档与页码/段落；检索前先做意图判定，闲聊/身份/时间日期类问题不查知识库；回答后按文本证据（中文 4 字连续片段 / 英文 3 词连续片段）逐片段校验引用，未真正使用资料的回答不挂来源；降级召回的弱命中不展示为引用。
- **混合检索增强**（可选） — RRF 融合、MQE 多查询扩展、HyDE 假设文档嵌入；关闭时行为与基础检索完全一致。
- **四层记忆系统** — 工作 / 情景 / 语义 / 感知记忆，支持 TTL、容量淘汰、整合与遗忘；对话前召回相关记忆（词法 + 向量混合评分、相关性门槛），回答后自动沉淀，长期记忆跨会话可见。
- **内置离线向量化** — 自带 bge-small-zh-v1.5（int8 量化、512 维）ONNX 模型，首次运行自动下载，无需安装 Ollama 或任何外部嵌入服务；`Auto` 模式下按「本地 Ollama → 内置 ONNX → 在线 API」逐级降级，运行期某级失效会自动切换，缺失时退回关键词检索。
- **Agent 回答范式与原生 Function Calling** — 直接回答 / ReAct / Plan-and-Solve 三种模式可切换；在线 OpenAI 兼容 API 与本地 Ollama 均支持原生 Function Calling（工具 JSON Schema 下发、流式增量解析、单轮多工具调用、`tool` 结果消息回灌），可多轮循环调用 `search`、`memory`、`time`、`web_search`、`ip`、`weather`、`generate_ppt` 等工具（外部工具可在配置中开关），并实时展示步骤轨迹。配置关闭或模型仅返回文本时自动沿用旧版文本工具协议。
- **技能与 MCP 扩展** — 应用内维护技能库与 MCP 服务器列表，MCP 工具经适配后与内置工具一并注册给 Agent，可按需开关；服务器声明的 `inputSchema` 会随原生 Function Calling 工具定义一并转发给模型。
- **演示文稿生成（PPT）** — 独立「生成 PPT」页填写主题与补充要求，可选正文页数（5–15）、视觉主题（商务蓝 / 极简灰 / 暖阳橙）、演示语言、生成引擎与知识库素材；模型流式生成结构化大纲后由 OpenXML 直接排版为 16:9 标准 `.pptx`（封面、目录、正文、参考资料、结束页），支持中途停止、最近生成列表与一键打开文件 / 所在文件夹；Agent 在对话中也可调用 `generate_ppt` 工具。
- **对话体验** — Markdown 渲染（标题、代码、列表、引用、链接）、思考过程可折叠、Enter 发送 / Shift+Enter 换行、会话与消息持久化。
- **界面** — SukiUI + 定制蓝白主色（#2E7BE6 / 青 #00A3C4），浅色 / 深色两套资源字典（由 `appsettings.json` 的 `theme` 指定），窄窗口适配；自带应用图标（16–256 多尺寸，已嵌入 exe、窗口与侧栏）。
- **中英文界面** — 顶栏一键切换（按钮显示目标语言代号），设置页亦可下拉选择；文案全部走资源文件，切换后立即生效并记住选择。

## 界面预览

| 对话问答（RAG 引用溯源） | 知识库管理 |
| :---: | :---: |
| <img src="docs/screenshots/chat.png" width="460" alt="对话问答页"> | <img src="docs/screenshots/knowledge-base.png" width="460" alt="知识库页"> |

## 技术架构

```
┌──────────────────────────────────────────────────────────┐
│  App        Avalonia 12 + SukiUI + CommunityToolkit.Mvvm  │
│          对话 / 知识库 / 文档 / PPT / 模型库 / 技能 / MCP / 设置 │
├──────────────────────────────────────────────────────────┤
│  Core       领域模型与抽象接口（无外部依赖）               │
│             IRetrievalService / IVectorStore / IAgent...  │
├──────────────────────────────────────────────────────────┤
│  Infrastructure                                          │
│  SQLite · Milvus · PdfPig · Tesseract · Ollama · RAG  │
│ ONNX 嵌入 · Agent 编排 · 分层记忆 · OpenXML PPT · MCP/Skill · 凭据加密 │
└──────────────────────────────────────────────────────────┘
```

| 项目 | 职责 |
| --- | --- |
| `AIKnowledgeBase.Core` | 实体、DTO、枚举与抽象接口，不依赖任何基础设施 |
| `AIKnowledgeBase.Infrastructure` | 持久化、文档解析、OCR、Embedding、推理引擎、检索、记忆、Agent、下载器 |
| `AIKnowledgeBase.App` | Avalonia 桌面 UI、MVVM、主题、依赖注入组装 |
| `AIKnowledgeBase.Tests` | xUnit 单元测试与集成测试（318 个） |

主要依赖：Avalonia 12.1.6、SukiUI 7.0.1、CommunityToolkit.Mvvm 8.4.2、Microsoft.Data.Sqlite 8.0、Milvus 2.4+（官方 C# SDK `Milvus.Client` 3.0.3，gRPC 协议）、PdfPig 0.1.16、Tesseract 5.2.0、Microsoft.ML.OnnxRuntime 1.20.1、DocumentFormat.OpenXml 3.0.1、Markdig 0.37、xUnit 2.9.2。

## 快速开始

### 环境要求

- **.NET 8 SDK 或更高版本**（项目 `TargetFramework=net8.0`，并设置 `RollForward=Major`，可用更高版本 SDK 构建运行）
- **本地模式**：需另行安装并启动 [Ollama](https://ollama.com/) 服务。应用内下载器负责获取模型文件，但不负责安装 Ollama 运行时
- **向量数据库**：需启动 Milvus 2.4+（默认连接 gRPC 端点 `http://localhost:19530`，集合自动创建）；可选官方 Standalone、Zilliz Cloud、远程 Milvus 服务或 Milvus Lite 本地 gRPC 服务
- **在线模式**：任意 OpenAI 兼容 API（如 DeepSeek、OpenAI），在设置页填写 Base URL / Key / 模型即可

### 本地 Milvus（无需 Docker）

未安装 Docker 时，可用 Milvus Lite 以本地 gRPC 服务方式运行（需 Python 3.10–3.13，并确保 `faiss-cpu`、`pyarrow` 有对应平台预编译包）：

```bash
python -m venv .venv-milvus
# Windows
.venv-milvus\Scripts\python -m pip install "milvus-lite==3.2.2" pymilvus
.venv-milvus\Scripts\milvus-lite server --data-dir ./milvus-data --host 127.0.0.1 --port 19530
```

应用默认端点 `http://localhost:19530` 可直接连接，无需令牌；数据保存在 `milvus-data` 目录。

### 构建与运行

```bash
git clone <repository-url>
cd AIKnowledgeBase

dotnet restore AIKnowledgeBase.slnx
dotnet build  AIKnowledgeBase.slnx
dotnet test   AIKnowledgeBase.slnx

dotnet run --project src/AIKnowledgeBase.App
```

> `AIKnowledgeBase.slnx` 为 .NET SDK 的新式解决方案格式，需 .NET 9+ SDK 识别；各 `.csproj` 本身仍是标准 MSBuild 项目，可单独构建。

### 首次使用

1. **配置引擎**：进入「设置」选择本地 Ollama 或在线 API；在线模式填入 Base URL、Key 与模型名后可点击测试连接。
2. **准备模型**（仅本地模式）：在「模型库」下载对话模型与 Embedding 模型（默认 `bge-m3:latest`）。未安装本地 Embedding 模型时会自动使用内置 ONNX 模型，全部来源不可用时降级为关键词检索，不阻断导入。
3. **建立知识库**：在「知识库」新建库，进入「文档」页导入文件并等待索引完成。
4. **开始问答**：在「对话问答」页选择知识库、回答范式，输入问题后按 Enter 发送。
5. **生成 PPT**：在「生成 PPT」页填写主题与补充要求，选择页数、主题、语言与知识库素材后点击生成；生成记录保存在「最近生成」列表中，也可在对话中让 Agent 调用 `generate_ppt` 工具。

## 配置说明

配置位于 `src/AIKnowledgeBase.App/appsettings.json`：

| 配置节点 | 说明 | 默认 |
| --- | --- | --- |
| `theme` | 界面主题（`Light` / `Dark`） | `Light` |
| `inference:defaultEngine` | 默认推理引擎（`Local` / `Online`） | `Local` |
| `inference:ollamaBaseUrl` | Ollama 服务地址 | `http://localhost:11434` |
| `inference:localModel` | 本地对话模型 | `qwen2.5:7b-instruct-q4_K_M` |
| `inference:healthCheckTimeoutMs` / `autoSwitch` | 引擎连通性探测超时（毫秒）/ 引擎不可用时自动切换 | `4000` / `true` |
| `embedding:model` | 本地 Embedding 模型 | `bge-m3:latest` |
| `embedding:source` | 嵌入来源：`Auto`（走降级链）/ `Local` / `Onnx` / `Online` | `Auto` |
| `embedding:fallbackOrder` | `Auto` 模式的降级顺序 | `Local,Onnx,Online` |
| `embedding:onnxDirectory` | 内置 ONNX 模型目录，留空使用 `<数据目录>/models/bge-small-zh` | 空 |
| `indexing:chunkTokens` / `overlapTokens` | 切分长度与重叠 | `512` / `50` |
| `indexing:topK` | 默认检索条数 | `5` |
| `ocr:enabled` / `language` | OCR 开关与语言包（如 `chi_sim` / `eng` / `chi_sim+eng`） | `true` / `chi_sim` |
| `ocr:tessdataDirectory` | 含 `.traineddata` 的语言包目录，留空使用应用目录下 `tessdata` | 空 |
| `memory:enabled` / `autoRecord` | 分层记忆与自动沉淀 | `true` / `true` |
| `memory:workingCapacity` / `workingTtlMinutes` | 工作记忆容量与 TTL（分钟） | `50` / `60` |
| `retrieval:enableMqe` / `enableHyde` | 查询扩展开关（会增加 LLM 调用） | `false` / `false` |
| `retrieval:enableFallback` / `relaxedMinScore` / `autoExpansion` | 零命中降级召回开关、放宽后的最低分、降级是否借用查询扩展 | `true` / `0.15` / `false` |
| `tools:time` / `webSearch` / `ipLookup` / `weather` / `ppt` | Agent 外部工具开关（`ppt` 控制 `generate_ppt`） | `true` |
| `tools:functionCalling` | Agent 原生 Function Calling 开关；关闭后回退旧版文本工具协议 | `true` |
| `tools:browserChannel` / `maxResults` | 联网搜索的无头浏览器通道（`chrome` / `msedge` / `chromium`）与返回条数 | `chrome` / `5` |
| `vectorStore:dimensions` | 向量维度，`0` 表示自动推断 | `0` |
| `vectorStore:endpoint` / `timeoutSeconds` | Milvus gRPC 端点与单次操作超时秒数 | `http://localhost:19530` / `5` |
| `vectorStore:token` | Milvus 访问令牌；自建开启鉴权时为 `user:password`，Zilliz Cloud 为 API Key | 空 |
| `vectorStore:database` / `collection` | Milvus 数据库名与分块向量集合名 | `default` / `aikb_chunk_vectors` |
| `storage:dataDirectory` | 数据目录，留空使用系统应用数据目录 | 空 |
| `storage:modelsDirectory` | 模型目录，留空使用 `<数据目录>/models` | 空 |
| `storage:presentationsDirectory` | PPT 输出目录，留空使用 `<数据目录>/presentations` | 空 |
| `logging:minimumLevel` / `retentionDays` / `maxFileMb` / `debugOutput` | 最低日志级别、保留天数、单文件上限（MB）、是否输出到调试器 | `Info` / `14` / `5` / `true` |
| `logging:directory` | 日志目录，留空使用 `<数据目录>/logs` | 空 |

- 默认数据目录：`%APPDATA%\AIKnowledgeBase`（macOS / Linux 为对应应用数据目录），数据库为 `knowledge.db`，日志位于其下 `logs`。
- API Key 使用 AES-256 + PBKDF2 加密后存于本地 `credentials.dat`，不写入数据库；界面密钥框留空表示不修改。
- 也可通过环境变量 `AIKB_MILVUS_ENDPOINT` / `AIKB_MILVUS_TOKEN` 指定 Milvus 端点与令牌（优先级高于 `appsettings.json`）；本机回环地址（`localhost` / `127.0.0.1`）的 gRPC 连接自动绕过系统代理。

## 项目结构

```
AIKnowledgeBase/
├── AIKnowledgeBase.slnx
├── Directory.Build.props
├── src/
│   ├── AIKnowledgeBase.Core/          # 领域模型与抽象
│   ├── AIKnowledgeBase.Infrastructure/
│   │   ├── AI/                        # 检索、意图判定、引用校验、推理、Agent、下载、向量库、ONNX 嵌入
│   │   ├── Memory/                    # 四层记忆
│   │   ├── Parsing/                   # 文档解析与文本清洗（PDF 版面重建、页眉页脚识别等）
│   │   ├── OCR/                       # Tesseract OCR
│   │   ├── Tools/ Mcp/ Skills/ Ppt/   # 内置工具、MCP 客户端、技能库与 PPT 生成
│   │   ├── Persistence/ Security/     # SQLite、FTS5、凭据加密
│   │   └── Logging/ Platform/         # 文件日志、平台适配
│   └── AIKnowledgeBase.App/           # Avalonia UI、主题、Assets（含 app-icon*.png / .ico）
├── strings/                           # zh-CN / en-US 界面与日志文案
├── tests/AIKnowledgeBase.Tests/
├── tools/                             # 图标生成脚本 make_icon.py、在线 API 探测工具
├── docs/screenshots/                  # README 界面预览图
└── doc/                               # 需求、设计、UI 规范与原型
```

## 测试

```bash
dotnet test AIKnowledgeBase.slnx --nologo
```

当前全量 **318/318 通过**，覆盖文档解析与清洗（PDF 行重建、页码与碎片过滤）、按 token 切分、FTS5 关键词索引、OCR、下载与断点续传、在线/本地推理、查询意图判定、RAG 门槛与引用依据校验、混合检索、Milvus C# SDK 网关（gRPC）与集合迁移/维度重建、记忆系统、Agent 编排与原生 Function Calling（工具定义与参数归一化、流式工具调用解析、工具结果历史回灌、引擎降级事件流）、PPT 大纲解析 / OpenXML 排版校验 / 生成服务编排与 `generate_ppt` 工具、会话持久化、ONNX 分词与向量维度一致性、嵌入降级链、界面文案本地化。

## 已知限制

- 语义记忆由规则抽取产生（自我介绍、身份职业、居住地、偏好、"记住…"、长期规则几类表述），不是 LLM 抽取，宁可少记也不误记。
- 记忆向量召回默认走内置 ONNX 模型，无需外部服务；模型文件缺失且离线时自动退回纯词法，不影响对话。
- 感知记忆目前保存「OCR 文本 + 原图路径」，尚未实现真正的跨模态向量检索。
- 语义记忆中的「知识图谱」降级为 `knowledgeType` 结构化过滤，未做实体关系抽取。
- MQE / HyDE 默认关闭，因为会增加 LLM 调用成本。
- DeepSeek 不提供 embeddings API，在线 Embedding 走 OpenAI 兼容 `/embeddings`；在线不可用时由内置 ONNX 接续，不会中断检索。
- Milvus 服务未启动时应用仍可运行：向量写入失败由后台回填任务在服务恢复后补齐，检索自动降级为 FTS5 关键词检索；首次连接新集合会自动导入 SQLite 中已有的历史向量。Milvus Lite 适合本地开发与中小规模验证，大规模数据建议使用 Milvus Standalone / Zilliz Cloud。
- 扫描版 PDF 的 OCR 回退单文档最多处理 50 页，超出部分跳过，避免超大扫描件卡死索引。
- 查询意图判定基于中英文规则词表；引用依据校验基于原文片段重合（中文 4 字 / 英文 3 词，短回答不做校验），若模型把中文资料完全译成英文且无原文词重合，可能不显示来源。
- PDF 页码识别针对常见教材版式（装饰页码、页眉页脚重复行、行尾孤立页码）；版式差异较大的 PDF 仍可能残留页眉页脚文本或误删末行数字，导入后可在文档分块中抽查。

---

**状态**：`1.0.0-beta` — 功能已实现并通过全量测试，欢迎反馈与贡献。
