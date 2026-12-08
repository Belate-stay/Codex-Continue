<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/logo-dark.svg">
    <img src="docs/logo-light.svg" alt="Codex-Continue Logo" width="108">
  </picture>
</p>

<h1 align="center">Codex-Continue</h1>

<p align="center">
  面向 Windows 平台的 Codex 多对话自动化续跑与提示词队列托管工具
</p>

<p align="center">
  <a href="https://github.com/Belate-stay/Codex-Continue/releases"><img src="https://img.shields.io/badge/Version-1.5.0-2563EB?style=flat-square" alt="Version 1.5.0"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0F172A?style=flat-square" alt="Windows x64">
  <img src="https://img.shields.io/badge/.NET-9.0%20WPF-512BD4?style=flat-square" alt=".NET 9.0 WPF">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-16A34A?style=flat-square" alt="MIT License"></a>
</p>

---

## 概述

**Codex-Continue** 专为长时间无人值守运行 OpenAI Codex 桌面客户端而设计。工具通过直接对接本地 Codex 运行通道与会话生命周期事件，实时监测 5 小时窗口与一周长周期账号额度，在额度恢复或前置任务完成时，准确向指定对话定向投递续跑指令或排队提示词，全程无需人工介入与焦点抢占。

---

## 核心特性

### 1. 多对话队列与双策略自动调度
- **多槽位并行托管**：支持同时配置并管理最多 **3 个 Codex 对话**，各槽位拥有独立的目标对话、策略开关、待发队列与运行状态。
- **双策略灵活组合**：
  - **额度中断续跑**：开启后，当任务因额度上限中断并待额度恢复时，自动下发固定续跑指令继续执行，支持多轮耗尽与恢复循环。
  - **多提示词待发**：支持为单个对话编排最多 **3 条排队提示词**（每条支持独立附件路径随文提交与顺序微调），前一条任务正常完成后自动接力发送下一条。
  - **组合工作流**：同时开启两项策略时，撞限先续跑当前任务、完成后自动推进下一条；仅开启多提示词且未开启续跑时，撞限自动暂停队列以防误操作。
- **本地生命周期防抖监测**：每 `2.5` 秒解析本地 `~/.codex/sessions/**/rollout-*.jsonl` 尾部的原生事件流（运行中、已完成、额度用尽、人为中止与错误），配合 `turn_id` 握手验证与 `3` 秒完成防抖，精准识别真实执行节点。
- **定向队列注入**：严格通过 `codex queue --thread` 将指令写入对应会话发送队列，不依赖前台窗口焦点切换或全局键盘模拟，避免干扰日常工作。

### 2. 实时连接、多维度额度感知与断连重连
- **双窗口额度与账号监测**：直连 `codex app-server` JSON-RPC 通道（`account/read`、`account/rateLimits/read`、`thread/list`），并辅以 rollout 文件与 UI Automation 回退机制，精准读取账号信息、5 小时窗口与一周长周期额度及真实重置时刻。
- **三态连接模型**：严格区分 **在线（已连且可信获取额度）**、**无网已连（进程在线但无法读取网络额度）** 与 **离线** 三种状态，杜绝离线或本地缓存残留制造“虚假额度”。
- **断连自动重连**：当监测到 Codex 窗口或服务离线时，于窗口右下角弹出可手动关闭的悬浮断连提示卡，并按用户设定的 **连接频率**（`1` / `3` / `5` / `10` / `30` 分钟）自动尝试重连与状态恢复。
- **空闲启动保护与防误发**：为空闲对话启动多提示词任务时触发二次确认弹窗；任务遇人为中止或非额度错误时自动停机保护，不盲目继续推进。

### 3. 结构化运行日志与常驻待发看板
- **七类标准行为标签**：完整记录 **`连接`**、**`断连`**、**`检测`**、**`运行`**、**`发送`**、**`关停`**、**`任务`** 事件，时间线统一采用绿色（正常）/ 红色（异常或耗尽）语义标识。
- **常驻待发任务栏**：调度运行期间，日志页顶部置顶展示各未完成对话的下一条待发指令摘要、目标对话名称、预计发送时间与续跑状态（正常蓝色 / 断连或无额度红色）。
- **多维筛选与双存储模式**：支持按「连接检测 / 运行发送 / 断连关停 / 全部」滑动切换筛选，支持清空二次确认，并提供 **「单次即清」** 与 **「本地长存」**（`%LOCALAPPDATA%\CodexContinue\logs.json`）两种日志留存策略。

### 4. Windows 原生桌面体验与内建更新
- **现代 Fluent 视觉架构**：无边框自适应布局，配备非线性物理减速滚动、ClearType 排版优化与精细微动效；开启 **「透明效果」** 时联动 Windows 桌面亚克力背景与半透磨砂卡片材质。
- **主题、语言与反差图标**：支持 **浅色 / 深色 / 跟随系统** 主题与多款主题色（含跟随系统强调色），支持 **简体中文 / English / 跟随系统** 即时切换；内置黑白双色任务栏及托盘图标，随系统任务栏深浅外观自动反差切换。
- **后台版本更新**：启动时静默检查 GitHub Releases，发现新版本后在右下角弹出通知卡；支持应用内渲染 Markdown 更新日志，下载自包含包并自动校验文件体积与 SHA-256 摘要。

---

## 环境要求与安装

### 运行环境
- **操作系统**：Windows 10 / Windows 11（x64）
- **前置软件**：已安装并登录运行 **Codex 桌面端**（Microsoft Store `OpenAI.Codex` / `codex.exe`）

### 获取安装
1. 前往本仓库 [Releases](https://github.com/Belate-stay/Codex-Continue/releases) 页面下载最新的 **`Codex-Continue.exe`**。
2. 发行包为 **Windows x64 自包含单文件可执行程序**，无需额外安装 `.NET` 运行时，下载后双击即可运行。
3. 若初次启动触发 Windows Defender SmartScreen 提示，选择 **「更多信息」→「仍要运行」** 即可。

---

## 使用指南

1. **启动与连接**：确保 Codex 客户端已运行（目标对话需在 Codex 桌面端处于打开状态，以建立本地队列写入锁）；启动 **Codex-Continue** 后点击「启动」，程序将自动完成连接探测、账号额度读取及对话列表预载并进入主界面。
2. **配置任务槽位**：
   - 在 **控制面板 → 任务调度** 中选择目标对话（右上角 `+` 号最多可添加 3 个独立对话）。
   - 根据场景开关 **「额度中断续跑」** 与 **「多提示词待发」**；开启多提示词时可录入 1–3 条指令并按步骤附加本地文件路径。
3. **启动守护**：点击右下角 **「运行」** 开始托管。若需中途修改后续指令，点击「停止」即可编辑并保留已完成步骤进度；窗口支持最小化至系统托盘在后台持续守护。
4. **查看日志与个性化**：切换至顶部 **「运行日志」** 查阅带分类徽章的完整执行时间线及待发任务看板；在 **「设置」** 中自定义主题外观、透明磨砂效果、语言、重连/检测频率及日志持久化模式。

---

## 从源码构建与测试

### 构造环境
- Windows 10 / 11（x64）
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

### 发布单文件程序
```powershell
cd src
dotnet clean
dotnet publish CodexContinue.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ../publish
```
构建完成后，单文件产物将自动重命名输出至 `publish/Codex-Continue.exe`。

> **构建提示**：修改 XAML 资源或界面文件后，建议先清理 `src/obj` 与 `src/bin` 再执行发布，以避免 WPF 增量编译缓存导致资源未更新。

### 运行回归测试
```powershell
dotnet build tests/DetectionFrequency.Tests/DetectionFrequency.Tests.csproj -c Release
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --release-only
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --multitask-only
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --beta13-only
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --beta14-only
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --beta145-only
.\tests\DetectionFrequency.Tests\bin\Release\net9.0-windows\DetectionFrequency.Tests.exe --appearance-only
```

---

## 项目结构

| 路径 | 说明 |
|---|---|
| `src/` | WPF 桌面端主程序源码（.NET 9，零外部 NuGet 依赖） |
| `src/Themes/` | 浅色 / 深色主题配色与半透明磨砂材质画刷资源字典 |
| `src/Fonts/`、`src/Assets/` | 内嵌排版字体、品牌矢量图形与程序图标资源 |
| `tests/DetectionFrequency.Tests/` | 自动化功能、调度状态机、日志语义及 UI 视觉回归校验套件 |
| `docs/` | 架构设计说明（如 `docs/multi-task-design.md`）与 README 展示素材 |

---

## 开源鸣谢与第三方组件说明

**Codex-Continue** 坚持极简工程原则，主工程保持 **零外部 NuGet 包依赖**。项目在构建与界面呈现过程中受益于以下优秀开源项目、字体资源及系统组件，谨此致谢并遵循其各自许可条款：

| 组件 / 资源 | 来源与著作权方 | 开源协议 / 权属说明 | 在本项目中的用途 |
|---|---|---|---|
| **.NET 9 & Windows Presentation Foundation (WPF)** | [dotnet/wpf](https://github.com/dotnet/wpf)（Microsoft Corporation） | [MIT License](https://github.com/dotnet/wpf/blob/main/LICENSE.TXT) | 应用程序运行时、底层调度与原生 Windows 桌面 UI 渲染引擎 |
| **GitHub Octicons (`mark-github-16`)** | [primer/octicons](https://github.com/primer/octicons)（GitHub, Inc.） | [MIT License](src/Notices/Octicons-LICENSE.txt) | 标题栏 GitHub 项目仓库入口矢量图标 |
| **Lucide (`v1.64.0`)** | [lucide-icons/lucide](https://github.com/lucide-icons/lucide)（Lucide Contributors） | [ISC License](https://github.com/lucide-icons/lucide/blob/main/LICENSE) | `settings`、`settings-2`、`scroll-text`、`file-text` 等导航状态矢量轮廓路径 |
| **morphicons (`v2.0.2`)** | morphicons 图标形变动画规范 | [ISC License](https://opensource.org/licenses/ISC) | `src/MorphEngine.cs` 移植其弹性物理弹簧与极坐标路径匹配算法，驱动导航图标形变过渡 |
| **思源黑体（Source Han Sans CN）** | [adobe-fonts/source-han-sans](https://github.com/adobe-fonts/source-han-sans)（Adobe Systems Incorporated） | [SIL Open Font License 1.1](https://scripts.sil.org/OFL) | 主界面标题与控件正文基础中文字体（`SourceHanSansCN-Medium.ttf`） |
| **Noto Sans CJK（DemiLight）** | [notofonts/noto-cjk](https://github.com/notofonts/noto-cjk)（Google / Adobe） | [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0) | `src/Fonts/NotoSansCJK-DemiLight-4.otf` 内置长文本字体资源 |
| **OpenAI Blossom 矢量标识** | [openai/openai-agents-python](https://github.com/openai/openai-agents-python)（OpenAI） | 品牌商标资产归属 [OpenAI](https://openai.com/brand/) | 仅用于界面标题识别与品牌呼应，保留未修改矢量路径 |
| **Windows 系统界面与内置字库** | Microsoft Windows DWM API / Segoe Fluent Icons | 归属 Microsoft Corporation | 亚克力磨砂模糊、原生窗口过渡动画与系统图标字符；另随项目附带的数字/展示字体（`HFSandBeach`、`HYSongYunLangHeiW`、`YEFONTColorFonts0831`）各自保留其原作者版权与授权声明 |

---

## 开源许可证

本项目基于 **[MIT License](LICENSE)** 开源发布。第三方组件图标（如 [Octicons](src/Notices/Octicons-LICENSE.txt)）及其它内置资源分别受其原始许可证条款约束。
