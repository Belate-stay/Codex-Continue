# Beta 1.2 多对话双策略自动调度架构设计（已实现）

> 版本定位：基于 **Version 1.0**（`d:\.Download\Codex-Continue.exe`）与 **Beta 1.1** 演进的 **Beta 1.2**（`FileVersion 1.2.0.0`），移除旧版「手动定时」与「循环发送」，统一为「自动调度（`Auto Run`）」视图，支持最多 3 个 Codex 对话各自独立开关双策略、每对话最多 3 条带独立附件的排队提示词，以及基于本地 rollout 生命周期与账号额度双频探测的智能接力调度。

---

## 1. 数据模型与持久化（向后兼容 Beta 1.1）

- **对话槽位与提示词队列模型**（[`ContinueTask.cs`](../src/ContinueTask.cs)）：
  - 全局约束：`MaxTasks = 3`（最多 3 个不重复的对话槽位），每个槽位最多 `MaxPromptItems = 3` 条排队提示词。
  - 槽位持久配置字段：
    - `ThreadId`（`string?`）/ `ThreadName`（`string`）：绑定对话 UUID 与冗余标题。
    - `QuotaContinueEnabled`（`bool`，默认 `true`）：「额度中断续跑」开关。
    - `MultiPromptEnabled`（`bool`，默认 `false`）：「多提示词待发」开关。
    - `PromptQueue`（`List<QueuedPromptItem>`，1–3 项）：每项包含独立 `Text` 与独立 `Attachments`（`List<string>`）。
    - `ActivePromptIndex`（`int`）：当前选中编辑/预览的步骤索引。
  - 运行期状态（`[JsonIgnore]`）：`LiveStatus`（`TaskLiveStatus`）、`Completed`、`SawActivitySinceArm`、`WaitingForContinueAfterLimit`、`WaitingForNextPromptAfterLimit`、`PendingConfirmTurnId` / `PendingConfirmSince`、`DispatchedWaitingForNewTurn`、`DispatchedKind`、`DispatchedQueueIndex`、`SendAttempts`、`BlockedAttempts`、`RetryAfter`、`Sending`。
  - **Pause-Edit-Resume 与向后迁移**：
    - `Normalize()` 自动迁移 Beta 1.1 旧字段（`LegacyPrompt` / `LegacyAttachments`）：非默认 `"/Continue"` 的自定义提示词自动转入 `PromptQueue[0]` 并开启 `MultiPromptEnabled = true`，默认 `"/Continue"` 则保留纯粹「额度中断续跑」模式。
    - `ResetRuntime(preserveCompletedSteps: true)` 在停止/重跑时保留各条 `QueuedPromptItem` 的 `Completed` 进度，避免中断修改后续待发步骤后重复发送已完成任务；编辑已完成步骤的文本或附件会仅将该条重置为 `Pending`，也可点击 `↻`（`ResetAllProgress()`）一键重置队列进度。
- **配置读写与测试隔离**（[`AppSettings.cs`](../src/AppSettings.cs)）：
  - 启动与保存自动执行 `Normalize()`；支持内部 `FilePathOverride` 隔离读写，测试不污染 `%LOCALAPPDATA%\CodexContinue\settings.json`。

---

## 2. 三大核心运行场景与双策略状态机

核心调度实现在 [`MainWindow.Scheduler.cs`](../src/MainWindow.Scheduler.cs) 与 [`MainWindow.xaml.cs`](../src/MainWindow.xaml.cs)，每对话至少开启一项策略方允许运行：

1. **场景一：仅开启「额度中断续跑」（默认，超长单任务）**
   - 隐藏待发输入框，展示简洁的「内置固定指令」说明卡，内置固定指令由 `CodexService.BuiltInContinuePrompt()` 提供：**「继续完成当前未完成的任务」**（英文版：**`"Continue and finish the current unfinished task."`**），用户无需也不得编辑。
   - 不论对话当前处于运行中还是空闲，均可直接点击运行而不弹空闲确认窗；每当因额度上限暂停，待额度恢复后自动续跑（支持多轮用尽→恢复周期），直到该对话真正完成当前任务（`task_complete` 且无错误并经防抖确认）后自动结束该槽位。
2. **场景二：同时开启「额度中断续跑 + 多提示词待发」（连续长队列）**
   - 优先监测当前任务是否真正完成：每次纯净 `task_complete`（经 `3s` 防抖确认）后自动下发下一条待发提示词。
   - 若某条任务中途撞到 `usage_limit_exceeded`：暂停队列向下推进，待额度恢复后先发送内置固定续跑指令继续未完成部分；待恢复后的回合真正完成后，再继续下发下一条排队提示词。
   - **边界合并处理**：若回合恰好在账号额度已耗尽时纯净完成（`completedAtLimit`），跳过无意义的固定续跑指令，待额度恢复后直接下发下一条待发提示词。最后一条提示词发出后仍持续守护直至最终完成。
3. **场景三：仅开启「多提示词待发」（轻任务平滑接力）**
   - 按步骤 1 → 2 → 3 顺序携带各自独立附件自动接力；因为主动关闭了「额度中断续跑」，若中途撞到额度上限仅暂停队列并记录告警日志，不代发续跑指令；最后一条提示词提交成功后即标记该槽位完成。
- **空闲起始二次确认**（`StartWithIdleCheck()`）：
  - 点击「运行」时，若当前额度可用且任意开启了「多提示词待发」的对话暂无运行中任务（`Completed` / `None` / `Aborted`），弹出应用内 `HintDialog` 明确列出对应对话名称确认后，立即把各对话第 1 条待发提示词发出并进入接力监控；取消则不启动。
- **异常安全保护与定向投递**：
  - `turn_aborted`（人工打断）或非限额类 `error`（如模型异常）仅更新状态并写入告警/异常日志，**绝不误推进队列**。
  - 所有投递严格走 `CodexService.QueueSend`（`codex queue --thread <id>`），彻底禁用桌面全局键盘盲发，且所有跨线程调度更新均通过 `OnUiAsync` 回到 `Dispatcher`。

---

## 3. 解耦双频探测机制

- **高频本地生命周期探测（每 2.5 秒，`DispatcherTimer _taskMonitorTimer`）**（[`CodexService.cs`](../src/CodexService.cs)）：
  - `ReadThreadTurnSnapshot(threadId)` 仅扫描本地 `~/.codex/sessions/**/rollout-*.jsonl` 尾部事件，零网络开销。
  - 区分 `Running`（`task_started`）、`UsageLimitExceeded`（`task_complete` + `error.codex_error_info == "usage_limit_exceeded"`）、`Completed`（纯净 `task_complete`）、`Aborted`（`turn_aborted`）与 `Error`（其他错误）。
  - 投递成功后进入 `turn_id` 握手等待（`DispatchedWaitingForNewTurn`），防止旧结束事件误触发下一条，并对正常 `Completed` 施加 3 秒防抖窗口。
- **账号额度检测（遵循设置页频率）**：
  - 五小时窗口与周额度 RPC / UIA 检测继续遵循用户设置的「运行时 / 待机时」扫描频率（`UpdateScanInterval()`）。

---

## 4. iOS / Windows Fluent UI 与结构化运行日志

- **极简无边框 Fluent 界面**（[`MainWindow.xaml`](../src/MainWindow.xaml)、[`App.xaml`](../src/App.xaml)、[`MainWindow.Tasks.cs`](../src/MainWindow.Tasks.cs)、[`MainWindow.Layout.cs`](../src/MainWindow.Layout.cs)）：
  - 保留原有启动入场、连接光环、跨区滑块导航、数字滚动与滞后损耗条动画；零实线边框（符合 `BorderlessChecks`），所有动态色调经 `SetResourceReference` 响应深浅双主题与 6 种强调色及中英双语（[`Loc.cs`](../src/Loc.cs)）。
  - **桌面视口铺满、等高锁定与局部滚动**：移除宽屏 `MaxWidth` 限制并在桌面并排模式下禁用整页纵向滚动（`RunScroll`），窗口与全屏状态下卡片随窗口与 DPI 自适应铺满、左右双卡等高；无论切换至「仅固定续跑」或「多提示词待发（含长提示词）」，对话间整体高度与底部按钮位严格统一——长提示词仅在 `BoxPrompt` 内部以纤细滚动条滚动，超矮桌面窗口仅在 `CommandCard` 中间区域 `CommandBodyScroll` 局部滚动，仅窄屏（`< 960px`）上下堆叠时启用整页滚动。
  - 调度卡片纵向层次清晰：**目标对话切换条（`TaskTabsHost` 滑块）→ 局部滚动内容区（对话选择 + 双开关 + 固定续跑卡 / 1–3 步待发队列与附件）→ 固定底部操作区**，窄窗下自动优雅堆叠。
- **结构化时间轴运行日志**（[`MainWindow.Log.cs`](../src/MainWindow.Log.cs)）：
  - `WriteLog(LogCategory, ...)` 记录完整动态状态变更：等宽时间 `[HH:mm:ss]`、语义着色的轻量胶囊徽章（`系统 / 额度 / 任务 / 续跑 / 完成 / 提醒 / 异常`）、高亮对话名称/时间、可选提示词摘要及 1px 发丝分割线。
  - 支持非破坏性顶部胶囊筛选（`全部 / 发送 / 状态 / 告警`）与实时条数徽章，对外保留单一 `AddLogEntry(string, IReadOnlyList<string>)` 兼容入口。
