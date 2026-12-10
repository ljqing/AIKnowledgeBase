# 知库 · AI 知识库桌面软件

> **本地优先的跨平台 RAG 桌面应用**：把你的文档变成可对话的知识库，数据留在设备，推理引擎自由切换。

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)
![Avalonia](https://img.shields.io/badge/Avalonia-12.1.6-8B5CF6)
![sqlite-vec](https://img.shields.io/badge/vector%20db-sqlite--vec%200.1.9-2E5D4E)
![Tests](https://img.shields.io/badge/tests-183%20passed-brightgreen)

---

## 核心特性

- **本地优先，隐私可控** — 文档、向量、对话与记忆全部落在本地 SQLite；只有显式配置在线 API 并发起提问时，检索片段与上下文才会离开设备。
- **双引擎推理** — 本地 Ollama（`/api/chat` NDJSON 流式）与在线 OpenAI 兼容 API（SSE 流式）随时切换，在线失败可降级本地。
- **应用内模型下载** — 模型获取、进度查看、暂停/恢复、断点续传（HTTP Range + `.part` + SHA-256）全部在界面完成，无需命令行。
- **知识库与文档管理** — 知识库独立建库；支持 PDF / DOCX / TXT / Markdown / HTML 导入，自动解析、切分、向量化并建立索引。
- **本地向量数据库** — 基于 [sqlite-vec](https://github.com/asg017/sqlite-vec) `vec0` 虚拟表的原生 KNN 检索，按知识库隔离，维度自适应，覆盖 Windows / macOS / Linux 五大架构；扩展缺失时自动降级为纯托管扫描。
- **OCR 识别** — Tesseract 5 + `chi_sim` 语言包，处理图片与扫描版 PDF；识别失败不阻断文档索引。
- **RAG 问答与引用溯源** — 检索 TopK 片段注入上下文，回答标注来源文档与页码/段落；带相关性门槛，无关问题不会误显示来源。
- **混合检索增强**（可选） — RRF 融合、MQE 多查询扩展、HyDE 假设文档嵌入；关闭时行为与基础检索完全一致。
- **四层记忆系统** — 工作 / 情景 / 语义 / 感知记忆，支持 TTL、容量淘汰、整合与遗忘；对话前召回相关记忆（词法 + 向量混合评分、相关性门槛），回答后自动沉淀，长期记忆跨会话可见。
- **Agent 回答范式** — 直接回答 / ReAct / Plan-and-Solve 三种模式可切换，真正多轮循环调用 `search` 与 `memory` 工具，并实时展示步骤轨迹。
- **对话体验** — Markdown 渲染（标题、代码、列表、引用、链接）、Enter 发送 / Shift+Enter 换行、会话与消息持久化。
- **界面** — SukiUI + 定制「知库墨绿 / 米黄」配色，浅色 / 深色双主题，窄窗口适配。
- **中英文界面** — 顶栏一键切换（按钮显示目标语言代号），设置页亦可下拉选择；文案全部走资源文件，切换后立即生效并记住选择。

## 界面预览

| 对话问答（RAG 引用溯源） | 知识库管理 |
| :---: | :---: |
| <img src="docs/screenshots/chat.png" width="460" alt="对话问答页"> | <img src="docs/screenshots/knowledge-base.png" width="460" alt="知识库页"> |

## 技术架构

```
┌──────────────────────────────────────────────────────────┐
│  App        Avalonia 12 + SukiUI + CommunityToolkit.Mvvm  │
│             对话 / 知识库 / 文档 / 模型库 / 设置 页         │
├──────────────────────────────────────────────────────────┤
│  Core       领域模型与抽象接口（无外部依赖）               │
│             IRetrievalService / IVectorStore / IAgent...  │
├──────────────────────────────────────────────────────────┤
│  Infrastructure                                          │
│  SQLite · sqlite-vec · PdfPig · Tesseract · Ollama · RAG  │
│  Agent 编排 · 分层记忆 · 断点续传下载 · 凭据加密           │
└──────────────────────────────────────────────────────────┘
```

| 项目 | 职责 |
| --- | --- |
| `AIKnowledgeBase.Core` | 实体、DTO、枚举与抽象接口，不依赖任何基础设施 |
| `AIKnowledgeBase.Infrastructure` | 持久化、文档解析、OCR、Embedding、推理引擎、检索、记忆、Agent、下载器 |
| `AIKnowledgeBase.App` | Avalonia 桌面 UI、MVVM、主题、依赖注入组装 |
| `AIKnowledgeBase.Tests` | xUnit 单元测试与集成测试（183 个） |

主要依赖：Avalonia 12.1.6、SukiUI 7.0.1、CommunityToolkit.Mvvm 8.4.2、Microsoft.Data.Sqlite 8.0、sqlite-vec 0.1.9、PdfPig 0.1.16、Tesseract 5.2.0、Markdig 0.37、xUnit 2.9.2。

## 快速开始

### 环境要求

- **.NET 8 SDK 或更高版本**（项目 `TargetFramework=net8.0`，并设置 `RollForward=Major`，可用更高版本 SDK 构建运行）
- **本地模式**：需另行安装并启动 [Ollama](https://ollama.com/) 服务。应用内下载器负责获取模型文件，但不负责安装 Ollama 运行时
- **在线模式**：任意 OpenAI 兼容 API（如 DeepSeek、OpenAI），在设置页填写 Base URL / Key / 模型即可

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
2. **准备模型**（仅本地模式）：在「模型库」下载对话模型与 Embedding 模型（默认 `bge-m3:latest`）。未安装 Embedding 模型时索引会自动降级为关键词检索，不阻断导入。
3. **建立知识库**：在「知识库」新建库，进入「文档」页导入文件并等待索引完成。
4. **开始问答**：在「对话问答」页选择知识库、回答范式，输入问题后按 Enter 发送。

## 配置说明

配置位于 `src/AIKnowledgeBase.App/appsettings.json`：

| 配置节点 | 说明 | 默认 |
| --- | --- | --- |
| `inference:defaultEngine` | 默认推理引擎（`Local` / `Online`） | `Local` |
| `inference:ollamaBaseUrl` | Ollama 服务地址 | `http://localhost:11434` |
| `inference:localModel` | 本地对话模型 | `qwen2.5:7b-instruct-q4_K_M` |
| `embedding:model` | 本地 Embedding 模型 | `bge-m3:latest` |
| `indexing:chunkTokens` / `overlapTokens` | 切分长度与重叠 | `512` / `50` |
| `indexing:topK` | 默认检索条数 | `5` |
| `ocr:enabled` / `language` | OCR 开关与语言包 | `true` / `chi_sim` |
| `memory:enabled` / `autoRecord` | 分层记忆与自动沉淀 | `true` / `true` |
| `retrieval:enableMqe` / `enableHyde` | 查询扩展开关（会增加 LLM 调用） | `false` / `false` |
| `vectorStore:dimensions` | 向量维度，`0` 表示自动推断 | `0` |
| `vectorStore:extensionPath` | sqlite-vec 扩展路径，留空按 RID 自动定位 | 空 |
| `storage:dataDirectory` | 数据目录，留空使用系统应用数据目录 | 空 |

- 默认数据目录：`%APPDATA%\AIKnowledgeBase`（macOS / Linux 为对应应用数据目录），数据库为 `knowledge.db`。
- API Key 使用 AES-256 + PBKDF2 加密后存于本地 `credentials.dat`，不写入数据库；界面密钥框留空表示不修改。
- 也可通过环境变量 `AIKB_SQLITE_VEC_PATH` 指定 sqlite-vec 扩展文件位置。

## 项目结构

```
AIKnowledgeBase/
├── AIKnowledgeBase.slnx
├── Directory.Build.props
├── src/
│   ├── AIKnowledgeBase.Core/          # 领域模型与抽象
│   ├── AIKnowledgeBase.Infrastructure/
│   │   ├── AI/                        # 检索、推理、Agent、下载、向量库
│   │   ├── Memory/                    # 四层记忆
│   │   ├── Parsing/ OCR/              # 文档解析与 OCR
│   │   ├── Persistence/ Security/     # SQLite、凭据加密
│   │   └── runtimes/                  # sqlite-vec 各平台原生库
│   └── AIKnowledgeBase.App/           # Avalonia UI 与配置
├── tests/AIKnowledgeBase.Tests/
├── tools/DeepSeekProbe/               # 在线 API 探测工具
├── docs/screenshots/                  # README 界面预览图
└── doc/                               # 需求、设计、UI 规范与原型
```

## 测试

```bash
dotnet test AIKnowledgeBase.slnx --nologo
```

当前全量 **183/183 通过**，覆盖文档解析与索引、OCR、下载与断点续传、在线/本地推理、RAG 门槛与混合检索、sqlite-vec KNN 与迁移、记忆系统、Agent 编排与会话持久化。

## 已知限制

- 语义记忆由规则抽取产生（自我介绍、身份职业、居住地、偏好、"记住…"、长期规则几类表述），不是 LLM 抽取，宁可少记也不误记。
- 记忆向量召回依赖本地 Embedding 模型；未安装或服务离线时记忆检索自动退回纯词法，不影响对话。
- 感知记忆目前保存「OCR 文本 + 原图路径」，尚未实现真正的跨模态向量检索。
- 语义记忆中的「知识图谱」降级为 `knowledgeType` 结构化过滤，未做实体关系抽取。
- MQE / HyDE 默认关闭，因为会增加 LLM 调用成本。
- DeepSeek 不提供 embeddings API，在线 Embedding 走 OpenAI 兼容 `/embeddings`，不可用时自动降级关键词检索。
- sqlite-vec 原生扩展必须随发布包分发；缺失时应用仍可运行，但向量检索退化为全表扫描。

---

**状态**：`1.0.0-beta` — 功能已实现并通过全量测试，欢迎反馈与贡献。
