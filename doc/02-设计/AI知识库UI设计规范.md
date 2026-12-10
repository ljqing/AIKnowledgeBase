# AI 知识库桌面软件 — UI 设计规范（浅色 / 深色双主题）

> 配套原型：`AI知识库UI原型.html`（可在浏览器中一键切换主题、切换页面、试发消息）
> 编写日期：2026-11-21
> 建议落地方式：Avalonia 11 + ResourceDictionary，主题由 `appsettings.json` 控制，资源文件放 `Assets/Themes`。

---

## 1. 设计概念

**方向：文献馆式工具界面（Editorial Tool）** —— 避开常见的"紫色渐变 AI 风"，用纸张、墨色与铜色书签的意象表达"本地知识库"。

| 概念 | 体现 |
| --- | --- |
| 纸本感 | 浅色主题用暖米白底（#F7F5F0），卡片近纯白，细边框而非重阴影 |
| 墨色 | 主色为墨绿（#2E5D4E），标题用衬线字体，带文献气质 |
| 铜色书签 | 强调色为赭石铜（浅色 #B4642A / 深色 #D99158），用于角标、进度、激活指示条 |
| 档案编号 | 知识库编号、引擎状态、统计数字统一用等宽字体，强化"可信赖的工具"感受 |

深色主题不是简单反色：底色带极轻的墨绿倾向（#141B19），文字用暖白（#E8EDE9），主色提亮为灰绿（#7FB79C），对比度与层次重新调过。

---

## 2. 双主题色板

| 令牌 | 用途 | 浅色 | 深色 |
| --- | --- | --- | --- |
| `BackgroundBaseBrush` | 应用底色 / 内容区 | `#F7F5F0` | `#141B19` |
| `BackgroundSurfaceBrush` | 卡片、表格、对话区 | `#FFFDF9` | `#1C2522` |
| `BackgroundElevatedBrush` | 弹层、输入框、次级块 | `#FFFFFF` | `#24302B` |
| `BackgroundSidebarBrush` | 左侧导航 | `#EFECE4` | `#101715` |
| `TextPrimaryBrush` | 标题、正文 | `#1F2A26` | `#E8EDE9` |
| `TextSecondaryBrush` | 说明文字 | `#5A6660` | `#A8B5AE` |
| `TextMutedBrush` | 编号、占位符、元信息 | `#8B958F` | `#71807A` |
| `BorderBrush` | 常规描边 | `#E2DED3` | `#2E3B35` |
| `BorderStrongBrush` | 输入框、虚线框 | `#CFC9B9` | `#3E4E47` |
| `BrandBrush` | 主色：按钮、激活态 | `#2E5D4E` | `#7FB79C` |
| `BrandSoftBrush` | 主色浅底：导航激活、引用角标 | `#E3EDE7` | `#23372E` |
| `BrandForegroundBrush` | 主色按钮上的文字 | `#FFFFFF` | `#12221B` |
| `AccentBrush` | 强调：数字、进度、指示条 | `#B4642A` | `#D99158` |
| `AccentSoftBrush` | 强调浅底：用户气泡、下载按钮 | `#F4E3D5` | `#3A2E24` |
| `SuccessBrush` | 已索引 / 引擎就绪 | `#3E7A5E` | `#6FB894` |
| `WarningBrush` | 处理中 | `#B8862D` | `#D4A64A` |
| `DangerBrush` | 失败 | `#B44A3E` | `#D97B6E` |

主题切换过渡：背景与文字色建议 300ms 缓动（原型用 `cubic-bezier(.22,.61,.36,1)`），避免生硬闪烁。

---

## 3. 字体与排版

```text
显示字体  "Noto Serif SC", "Source Han Serif SC", "Songti SC", "STSong", "SimSun", Georgia, serif
正文字体  "PingFang SC", "Hiragino Sans GB", "Microsoft YaHei", "Segoe UI", sans-serif
等宽字体  "JetBrains Mono", "SFMono-Regular", Consolas, monospace
```

| 层级 | 字号 / 字重 | 用途 |
| --- | --- | --- |
| 页面标题 | 27px / 700 衬线 | 知识库、文档、模型库等页面主标题 |
| 区块标题 | 15px / 700 衬线 | "我的知识库""已安装"等分区 |
| 卡片标题 | 16px / 700 衬线 | 知识库卡片、模型名称 |
| 正文 | 12.5px / 400 | 对话气泡、描述文本 |
| 辅助文字 | 11px / 400 | 说明、表头 |
| 等宽元信息 | 9~10px | 编号、状态、时间、统计数字 |

中文衬线字体在 Windows 上优先使用已安装的思源宋体 / 宋体；若要跨机器一致，可随包携带字体子集。

---

## 4. 尺寸与组件

- 侧边栏宽 224px（窄态 64px，仅图标）；顶栏高 60px；内容区左右内边距 34px。
- 圆角：小 6px（按钮、标签）、中 10px（卡片、表格容器）、大 14px（对话输入框）。
- 统计卡四列网格；知识库卡片三列；模型卡片两列；对话区为"会话列表 238px + 对话主区"。
- **状态徽章**：浅底 + 同色文字 + 5px 圆点，三态对应 Success / Warning / Danger。
- **引擎状态**：侧栏底部卡片，绿点 + "本地引擎就绪" + 等宽模型标识。
- **主题切换**：顶栏分段控件（太阳 / 月亮图标），与设置页主题选项双向同步。
- **语言切换**：顶栏小按钮（38×24，等宽字体），显示点一下会切到的语言代号——中文界面显示「EN」，英文界面显示「中」，悬停提示写明目标语言；与设置页「界面语言」下拉双向同步，选择持久化到 `ui-settings.json`。

---

## 5. 页面清单

| 页面 | 核心内容 | 对应需求 |
| --- | --- | --- |
| 知识库 | 4 个统计卡、知识库卡片网格、拖拽导入区 | F1 / FR-KB-01~02 |
| 文档 | 搜索 + 状态筛选 chip、文档表格（格式图标 / 状态徽章 / 片段数） | F1 / FR-KB-04 |
| 对话问答 | 会话列表、带引用角标的消息流、引擎标识、范围与 Top-K 选择 | F4 / FR-CHAT-01~04 |
| 模型库 | 存储占用条、已安装 / 下载中 / 候选模型卡片、进度与暂停 | F5 / FR-LOC-02~03 |
| 设置 | 推理引擎、Embedding、索引参数、存储目录、主题 | F7 |

---

## 6. Avalonia 资源映射示例

沿用你现有的主题方案：`appsettings.json` 配置主题名 → 启动时加载 `Assets/Themes/Light.xaml` 或 `Dark.xaml` → 控件统一用 `DynamicResource`。

```xml
<!-- Assets/Themes/Light.xaml -->
<ResourceDictionary xmlns="https://github.com/avaloniaui">
  <SolidColorBrush x:Key="BackgroundBaseBrush" Color="#F7F5F0"/>
  <SolidColorBrush x:Key="BackgroundSurfaceBrush" Color="#FFFDF9"/>
  <SolidColorBrush x:Key="TextPrimaryBrush" Color="#1F2A26"/>
  <SolidColorBrush x:Key="BrandBrush" Color="#2E5D4E"/>
  <SolidColorBrush x:Key="AccentBrush" Color="#B4642A"/>
  <x:String x:Key="FontDisplay">Noto Serif SC, Songti SC, SimSun</x:String>
</ResourceDictionary>
```

```xml
<!-- Assets/Themes/Dark.xaml：键名完全一致，仅值不同 -->
<ResourceDictionary xmlns="https://github.com/avaloniaui">
  <SolidColorBrush x:Key="BackgroundBaseBrush" Color="#141B19"/>
  <SolidColorBrush x:Key="BackgroundSurfaceBrush" Color="#1C2522"/>
  <SolidColorBrush x:Key="TextPrimaryBrush" Color="#E8EDE9"/>
  <SolidColorBrush x:Key="BrandBrush" Color="#7FB79C"/>
  <SolidColorBrush x:Key="AccentBrush" Color="#D99158"/>
</ResourceDictionary>
```

控件引用示例：

```xml
<Border Background="{DynamicResource BackgroundSurfaceBrush}"
        BorderBrush="{DynamicResource BorderBrush}" BorderThickness="1" CornerRadius="10">
  <TextBlock Text="知识库" FontFamily="{DynamicResource FontDisplay}"
             FontSize="27" FontWeight="Bold"
             Foreground="{DynamicResource TextPrimaryBrush}"/>
</Border>
```

**注意**：主题切换时不要触发整个 Visual Tree 重建，使用 `DynamicResource` 即可实时换色；原型中主题切换会重放下载进度动画，XAML 侧可用 `ProgressBrush` 绑定同一令牌。

---

## 7. 原型使用说明

- 顶部太阳 / 月亮按钮切换主题；设置页底部也可切换，两处同步。
- 左侧导航或 `Ctrl/⌘ + 1~5` 切换页面。
- 对话页输入框按 Enter 可发送，会插入一条模拟回答（不接真实引擎）。
- 模型库下载进度为演示动画；切换主题时会重放，便于对照两套配色。

主题选择已写入 `localStorage`，刷新后保持。
