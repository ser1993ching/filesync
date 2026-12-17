# 待开发：UI 完整画面（首次预览 / 冲突 / 恢复 / 回收区 / 独立设置页）

> 状态：**暂缓（待开发）**。2026-12-17 按用户要求把 UI 精简为「任务配置 + 配置的日志/完成项」后，
> 下列画面与交互已从 `FileSync.Ui` 移除；对应的 Host 服务、IPC 契约与 CLI 能力**仍然保留**。
> 本文把被移出的 UI 方案整理成独立待开发清单，供以后按需恢复，不丢设计约束与验收口径。
>
> 相关文档：
> - 当前精简方案：`docs/experiments/19-UI精简重构方案.md`
> - 历史完整 UI 方案：`docs/UI方案-自绘低内存.md`
> - 移除前实现：提交 `d0fae88^`（`git show d0fae88^:src/FileSync.Ui/UiRunView.cs` 等）
> - 当前状态：`WORKLOG.md` §74（精简重构）、§75（本文档建立）

## 1. 当前基线与恢复时必须守住的边界

当前 UI 只有三个画面：`TaskList` / `ConfigDetail` / `LogView`，IPC `SchemaVersion = 4`。
以下能力仍在 Host / Abstractions / CLI 中，只是 UI 不再调用：

| 能力 | IPC 契约（仍在） | Host 服务（仍在） | CLI（仍在） |
|---|---|---|---|
| 首次预览 / 决策 / 进度 | `StartPreview` / `GetRunProgress` / `GetPreviewPage` / `StartSync` | `SyncRunManager` | `sync --run` 等 |
| 冲突中心 | `ListConflicts` | `SyncRunManager`（预览结果） | 预览 / 同步命令输出 |
| 恢复中心 | `GetRecovery` / `RunRecovery` | `TaskCenterService` + `StartupRecovery` | `recover` |
| 回收区界面 | `ListRecycle` / `GetRecycleEntry` / `RestoreRecycleEntry` | `RecycleCenterService` | 回收区相关命令 |
| 独立设置页 | `GetTaskSettings` / `AddExcludeRule` / `RemoveExcludeRule` | `TaskSettingsService` | `task` 命令 |

任何恢复开发都必须继续满足（与 `docs/UI方案-自绘低内存.md`、`docs/产品定义与开发基线-v2.md` 一致）：

1. **UI 只经 Host/IPC**：`FileSync.Ui` 引用集精确等于 `FileSync.Abstractions`（`ArchitectureTests` 卡着），
   不直接读写 tasks.json / journal / 基线 / 同步文件。
2. **不持有全量清单**：列表永远只留当前页；统计数字来自 Host；翻页就丢上一页。
3. **写操作必须显式 + 二次确认**：恢复、回收区还原是写；确认层独占键盘（Y 确认，N / Esc 取消）。
4. **零 UI 框架**：Win32 + GDI 自绘，无 WinForms / WPF / 第三方 UI 库；字体建一次、
   `WM_ERASEBKGND` 返回 1、不做全窗双缓冲、只画可见行。
5. **全键盘可达**：每个画面都能只用键盘操作，快捷键在帮助浮层可查。
6. **UI 内存预算**：T1 档位 UI 额外内存 4–7 MB（T4.6 仍需重测）。

## 2. 待开发总览

| # | 功能 | 旧 UI 实现（`d0fae88^`） | 旧测试（`d0fae88^`） | 当前缺口 / 依赖 | 建议优先级 |
|---|---|---|---|---|---|
| 1 | 首次预览、决策面、执行进度 | `UiRunView.cs` + `Win32Window` 的 `Preview` / `Progress` | `UiRunViewTests.cs` | UI 画面被移除；`PreferA` / `PreferB` / `NewOnly` 引擎尚未实现（Host 明确拒绝） | P1（只读预览 + KeepBoth/Skip 可先恢复） |
| 2 | 冲突中心 | `UiCenterView.cs`（冲突部分） | `UiCenterViewTests.cs` | UI 画面被移除；只读，数据来自预览运行 | P1 |
| 3 | 恢复中心 | `UiCenterView.cs`（恢复部分） | `UiCenterViewTests.cs` | UI 画面被移除；「立即恢复」是写操作，需二次确认 | P1 |
| 4 | 回收区界面（查看 / 定位 / 还原） | `UiRecycleView.cs` | `UiRecycleViewTests.cs` | UI 画面被移除；已知限制 D9：回收区只存 basename，还原目标是推定值 | P2 |
| 5 | 独立设置页（排除规则增删） | `UiSettingsView.cs` | `UiSettingsViewTests.cs` | UI 画面被移除；**当前 `ConfigDetail` 已覆盖全部配置字段 + 排除规则逐条编辑**，是否恢复独立页需产品先拍板 | P3（可能不需要） |

> 说明：日志文件尾部与最近完成项仍保留在当前 `LogView` 中，**不属于**待开发项。
> 旧「日志中心」的日志文件列表 / 尾部读取能力与当前 `LogView` 是同一套 Host 契约。

## 3. 首次预览、决策面、执行进度

### 3.1 目标

首次指定两个文件夹（或用户主动发起）时，先用**只读预览**把「哪些文件不一样」展示给用户，
用户选择策略并二次确认后才执行；执行期间展示阶段与进度。

### 3.2 已有 IPC 能力（无需改契约即可用）

- `StartPreviewRequest { TaskId }` → `StartPreviewResponse { RunId, Accepted }`
- `GetRunProgressRequest { RunId }` → `RunProgress`：
  `RunId / TaskId / Kind(Preview|Execute) / Phase / Finished / Completed / Total /
  StartedAtUtc / FinishedAtUtc / Error / Preview / SucceededCount / FailedCount / SkippedCount`
- `GetPreviewPageRequest { RunId, Offset, Limit }` → 当前页 `PreviewEntry`（分页，UI 只留一页）
- `StartSyncRequest { RunId, Decision, ExpectedObservationFingerprint }`

枚举：

- `IpcRunPhase`：`Queued / Starting / Scanning / Planning / Executing / Completed / Failed / Cancelled`
- `IpcDecision`：`KeepBoth / PreferA / PreferB / NewOnly / Skip`
- `PreviewCategory`：`Same / OnlyOnA / OnlyOnB / Different / Conflict / Delete / Attention / Excluded`

`PreviewSummary` 字段：`Fingerprint`、`ScannedOnA`、`ScannedOnB`、`TotalPaths`、
`SameCount`、`OnlyOnACount`、`OnlyOnBCount`、`DifferentCount`、`ConflictCount`、
`DeleteCount`、`AttentionCount`、`DirectoryCount`、`ExcludedCount`。

`PreviewEntry` 字段：`Path`、`Category`、`IsDirectory`、`LengthA/B`、
`ModifiedA/B`、`HashA/B`。

### 3.3 Host 侧行为（`SyncRunManager`，保留）

- 预览是**只读**的：不写同步文件、不改基线；后台跑，管道只负责启动与查询。
- `MaxRetainedRuns = 64`（保留最近运行快照，有界）。
- 提交决策必须带 `ExpectedObservationFingerprint`；Host 在执行前比对当前观察指纹，
  不一致就拒绝（预览已过期），避免按旧清单执行破坏性操作。
- **引擎只实现了 `KeepBoth` 与 `Skip`**；`PreferA` / `PreferB` / `NewOnly` 由 Host 明确拒绝并给出可读原因
  （计划器当前不读 `ConflictPolicy`，见 `docs/任务计划.md` D8）。UI 必须如实显示拒绝原因，
  不得假装按下有效，也不得静默退化成 `KeepBoth`。
- 执行进度由 `GetRunProgress` 轮询；`RunProgress.Preview` 在预览完成后给出摘要。

### 3.4 UI 规格（待恢复）

- 画面：`Preview`（预览 + 决策面）与 `Progress`（执行进度），或合并为一个带阶段的状态画面。
- 布局（沿用三区 + 底栏）：
  - 左侧统计：相同 / 仅 A / 仅 B / 两侧不同 / 冲突 / 删除 / 待人工 / 已排除；
  - 右侧差异明细：虚拟列表，当前页；选中项详情显示两侧 mtime / size / hash 前缀；
  - 底栏：`[1] 全保留 [2] 以 A 为准 [3] 以 B 为准 [4] 只同步新增 [5] 不同步`，
    已选策略 + `Enter` 提交（再按 `Y` 二次确认）。
- 按键：`1–5` 选策略，`Enter` 提交（经 `UiConfirm`），`Esc` 返回 / 取消，`F5` 刷新，
  `↑↓ PgUp/PgDn Home/End` 滚动差异页，`F1` 帮助。
- 进度画面：阶段中文名、已用时间、`Completed / Total`、成功 / 失败 / 跳过计数；
  轮询间隔不超过 2 次/秒（旧实现 400 ms），结束时显示结论或错误。
- 状态机（旧 `UiRunView` 语义）：预览未完成不能提交决策；未选策略按 Enter 只提示；
  `Skip` 是正常结果（写「本轮不同步」），不是错误；Host 拒绝/通信失败写错误行。
- 数据纪律：差异列表只保留当前页；统计数字全部来自 Host，UI 不自己算。

### 3.5 验收清单

- [ ] 任务列表进入预览后先跑只读预览，零写入；
- [ ] 差异分页只拿当前页，滚动/翻页不累积全量；
- [ ] 统计数字与 Host `PreviewSummary` 一致，`Excluded` 单独列出；
- [ ] 选 `1`（KeepBoth）或 `5`（Skip）提交，二次确认后正确进入执行/取消；
- [ ] 选 `2/3/4` 时 Host 明确拒绝，界面显示原因（不静默退化）；
- [ ] 指纹不一致时 Host 拒绝，界面提示重新预览；
- [ ] 进度阶段/计数/错误与 `RunProgress` 一致，轮询 ≤ 2 次/秒。

### 3.6 依赖 / 待决

- `PreferA` / `PreferB` / `NewOnly` 需要先扩展判定表语义（规范只读，需产品拍板）。
- 旧 UI 的 `Preview` / `Progress` 画面、`UiRunView` 与 `UiRunViewTests` 可从 `d0fae88^` 取回参考。

## 4. 冲突中心

### 4.1 目标

展示当前预览/运行里「两端都改了且内容不同」的冲突，并明确告诉用户**当前策略下实际会怎么做**
（例如 KeepBoth 下旧版本会被改名成哪个冲突副本），而不是摆一排按不动的按钮。

### 4.2 已有 IPC 能力

- `ListConflictsRequest { RunId, Offset, Limit }`
- `ListConflictsResponse { Page: PagedResult<ConflictEntry>, Policy: ConflictPolicyInfo? }`
- `ConflictEntry`：`Path`、`LengthA/B`、`HashA/B`、`ModifiedA/B`、`TargetSide`、
  `ConflictCopyName`（具体副本名）、`ActualAction`（当前策略下实际会怎么做的人话）
- `ConflictPolicyInfo`：`Name`、`Available`、`Note`（不可用时写清原因）

### 4.3 Host 侧行为（保留）

- 冲突来自某次预览运行（`RunId`），只读查询，不修改任何数据。
- 当前只实现 `KeepBoth`；`Policy.Available` 与 `Note` 如实说明。
- 分页返回，UI 只拿当前页。

### 4.4 UI 规格（待恢复）

- 入口：预览完成后进入冲突中心，或任务列表 / 预览页按 `C`（需有可用 `RunId`；没有时提示先跑预览）。
- 布局：左侧策略说明（`Policy.Name` / `Available` / `Note`）与冲突计数；
  右侧冲突列表（当前页）；右下选中项详情（两侧大小/时间/哈希前缀、`ConflictCopyName`、`ActualAction`）。
- 按键：`↑↓ PgUp/PgDn Home/End` 选择/翻页，`F5` 刷新，`Esc` 返回，`F1` 帮助。
- 只读：本画面没有任何写命令；不提供「应用策略」按钮。
- 空状态：明确说「当前策略下没有需要人工处理的冲突」。

### 4.5 验收清单

- [ ] 无预览运行按 `C` 时提示先跑预览，不显示假数据；
- [ ] 冲突条目与 Host 分页一致，只保留当前页；
- [ ] 每条显示具体 `ConflictCopyName` 与 `ActualAction`；
- [ ] 策略说明如实显示 `KeepBoth` 可用、其余策略不可用原因；
- [ ] 翻页/滚动/返回不产生任何写操作。

### 4.6 依赖 / 待决

- 无额外引擎依赖；若未来实现更多冲突策略，`ConflictPolicyInfo` 与 `ActualAction` 由 Host 扩展。

## 5. 恢复中心

### 5.1 目标

只读展示 journal 里还没做完的操作（崩溃留下的半截操作）、隔离区条目计数与摘要；
用户可显式触发「立即恢复」（写操作，需二次确认），复用与 CLI `recover` 相同的恢复器。

### 5.2 已有 IPC 能力

- `GetRecoveryRequest { TaskId, Offset, Limit }` →
  `GetRecoveryResponse { Page: PagedResult<RecoveryEntry>, Summary: RecoverySummary? }`
- `RecoveryEntry`：`OperationId`、`Path`、`Side`、`Action`、`LastRecord`、
  `TempPath`、`RecyclePath`、`AlternateTargetPath`、`Note`
- `RecoverySummary`：`PendingCount`、`UnreadableRecordCount`、`QuarantineCount`、`Note`
- `RunRecoveryRequest { TaskId }` → `RunRecoveryResponse { Report: RecoveryRunReport? }`
- `RecoveryRunReport`：`JournalHealthy`、`PendingCount`、`ResolvedCount`、`RetryableCount`、
  `ManualCount`、`BaseAdvanced`、`Message`

### 5.3 Host 侧行为（保留）

- 查看恢复中心是**只读**的：只读 journal / 隔离区，不跑恢复器、不改基线。
- 「立即恢复」复用 `StartupRecovery`（与 CLI `recover` 同一段恢复代码），由引擎负责全部不变量。
- 一次报告最多逐项返回 `MaxReportedOutcomes = 50` 条（有界）。
- 恢复结果有需人工处理项（`ManualCount > 0`）时，UI 必须显著提示（不能只放状态行）。

### 5.4 UI 规格（待恢复）

- 入口：任务列表按 `R`（或从预览/进度页进入）。
- 布局：左侧摘要（待处理数 / 不可读记录数 / 隔离区数 / `Note`）；
  右侧未完成操作列表（当前页）；右下选中项详情（`OperationId`、动作、最后记录、临时文件/回收位置/冲突副本）；
  最近一次「立即恢复」报告摘要（成功/重试/需人工/基线是否推进）。
- 按键：`↑↓ PgUp/PgDn Home/End` 选择/翻页，`R` 或显式按钮触发「立即恢复」→
  `UiConfirm` 二次确认（`Y` 确认 / `N` 取消），`F5` 刷新，`Esc` 返回，`F1` 帮助。
- 只读边界：除「立即恢复」外没有任何写操作；查看/滚动/翻页不发写请求。
- 报告展示：`ManualCount > 0` 时错误行显示需人工原因；`JournalHealthy=false` 时如实提示。

### 5.5 验收清单

- [ ] 打开恢复中心只发 `GetRecovery`，零写操作；
- [ ] 待处理列表分页，只保留当前页；
- [ ] 按「立即恢复」先弹确认层，取消不发请求；
- [ ] 确认后调用 `RunRecovery`，报告数字与 `RecoveryRunReport` 一致；
- [ ] 有需人工项时错误行可见，不只藏在状态行；
- [ ] 恢复完成后刷新列表与摘要。

### 5.6 依赖 / 待决

- 隔离区条目目前只在摘要计数里体现，逐条查看/处理仍属后续（见 `docs/任务计划.md` 已知债务）。

## 6. 回收区界面（查看 / 定位 / 还原）

### 6.1 目标

查看 A/B 两侧回收区条目、定位回收区路径与还原目标；对选中条目执行「还原」——
这是本画面**唯一的写操作**，必须二次确认且绝不覆盖。

### 6.2 已有 IPC 能力

- `ListRecycleRequest { TaskId, Side?, Offset, Limit }` →
  `ListRecycleResponse { Page: PagedResult<RecycleEntryInfo>, Summary: RecycleSummary? }`
- `GetRecycleEntryRequest { TaskId, Side, RecyclePath }` →
  `GetRecycleEntryResponse { Entry?, ActualKind(File|Directory|Missing), Restorable, Note }`
- `RestoreRecycleEntryRequest { TaskId, Side, RecyclePath, TargetPath }` →
  `RestoreRecycleEntryResponse { Succeeded, RefusalKind(TargetExists|TargetInvalid|NotInRecycle|Failed), Message }`
- `RecycleEntryInfo`：`Side`、`RecyclePath`、`OriginalName`、`OperationId`、`CreatedAtUtc`、
  `Length`、`Kind`、`SuggestedTarget`
- `RecycleSummary`：`AvailableSides`、`TotalCount`、`TotalBytes`、`Note`

### 6.3 Host 侧行为（保留）

- 列表与单条探查只读：不移动、不删除、不推进基线。
- 还原走 `RecycleArea.MoveOutAsync`（与引擎恢复器同一段端点原语）；目标已存在一律拒绝，
  绝不覆盖；目标必须是合法相对路径（挡 `..`、绝对路径、盘符、通配符，且不得是状态目录或同步 root 本身）。
- **已知限制 D9**：回收区布局为 `<state>/recycle/<yyyyMMdd>/<OperationId>/<原名>`，
  只记录 basename，原相对路径已丢失。默认还原目标 `SuggestedTarget` 只是**推定值**。

### 6.4 UI 规格（待恢复，旧 `UiRecycleView` 语义）

- 入口：任务列表按 `T`（Trash）。
- 布局：左侧摘要（`AvailableSides`、总条目数/总字节、`Note`）；右侧条目列表（当前页）；
  右下选中条目详情（实地探查 `ActualKind`、`Restorable`、`Note`、可编辑的还原目标）；
  底部显示最近一次还原结果。
- 侧筛选：`S` 在 `null（A+B）→ a → b → null` 循环（或等价按键，需与当前键位表统一）。
- 翻页：`PgUp/PgDn` 换页（换页清空选中项与目标，避免指向别的东西）；`↑↓ Home/End` 选择；
  `F5` 刷新；`Esc` 返回；`F1` 帮助。
- 还原流程：
  1. 选中条目后发 `GetRecycleEntry` 实地探查（只读）；条目已丢失（`Missing` / `Entry=null`）时禁用还原并提示；
  2. 还原目标初值为 `SuggestedTarget`（推定值），用户可编辑（`Enter` 打开输入框）；
  3. 按 `R`（或显式还原键）打开 `UiConfirm`，正文**必须**包含：
     「回收区未记录原始相对路径，以下为推定目标（请核对，可修改）」、
     将还原到哪个侧/文件名/目标路径、目标已存在会拒绝且不会覆盖；
  4. 按 `Y` 才发 `RestoreRecycleEntryRequest`；成功/拒绝/失败都刷新列表并显示 `Message`；
     拒绝时明确说明源文件仍在回收区。
- 数据纪律：只保留当前页；`TargetIsInferred` 恒为真，不得显示成「精确还原到原位置」。

### 6.5 验收清单

- [ ] 列表/详情/翻页/切侧只读，零写操作；
- [ ] 换页清空选中项与目标；
- [ ] 推定目标提示在详情与确认框都出现，措辞一致；
- [ ] 目标可编辑；空目标/丢失条目不弹确认；
- [ ] 取消确认不发写请求；确认后成功/拒绝结果如实显示；
- [ ] 目标已存在被拒绝且源文件仍在回收区。

### 6.6 依赖 / 待决

- 若要精确还原原相对路径，需要改回收区存储格式（`RecyclePath` 加字段或 sidecar），
  会触及 `tests/FileSync.Tests/Fixtures/net8-state/` 的向后兼容门禁（见 `docs/已知限制.md` D9），
  不在纯 UI 恢复范围内。

## 7. 独立设置页（排除规则增删）

### 7.1 现状与是否还需要恢复

**当前 `ConfigDetail` 已经覆盖**：任务全部字段（含排除规则逐条编辑）+ Host 校验 + 回读确认。
因此「独立设置页」在功能上是冗余的，恢复前必须先回答：

- 是恢复成「只编辑排除规则」的快捷页（旧 `UiSettingsView` 语义），还是把当前配置页拆成只读总览 + 设置页？
- 若保留 `ConfigDetail` 的完整编辑，独立设置页不得引入第二条写路径或不同的校验口径。

建议：除非产品明确要求单独入口，否则**不恢复**，把排除规则维护留在 `ConfigDetail`。

### 7.2 已有 IPC 能力（旧契约仍在）

- `GetTaskSettingsRequest { TaskId }` → `TaskSettings`（`TaskId / Name / RootA / RootB /
  Direction / ConflictPolicy / DeleteModeA / DeleteModeB / ExcludeRules`）
- `AddExcludeRuleRequest { TaskId, Pattern }` → 写入后的完整 `TaskSettings`
- `RemoveExcludeRuleRequest { TaskId, Pattern }` → 写入后的完整 `TaskSettings`
- Host `TaskSettingsService`：写前校验、写完回读、规则写法校验在 Host；UI 不自己判规则。

### 7.3 UI 规格（若恢复，旧 `UiSettingsView` 语义）

- 入口：任务列表按 `S`（若与保存键冲突需重新排键位）。
- 布局：左侧任务概要；右侧排除规则列表；底栏 `A` 新增、`Delete` 删除选中、`F5` 刷新、`Esc` 返回。
- 新增：`UiTextInput` 单行输入 → 提交发 `AddExcludeRuleRequest`；Host 拒绝时显示原因（含规则写法提示）。
- 删除：选中规则 → 发 `RemoveExcludeRuleRequest`；删除失败保留原列表并显示原因。
- 显示的一律是 Host 返回的完整 `TaskSettings`，不做「本地先显示、Host 再说不行」。
- 提示规则写法：`node_modules` 只匹配根下同名项，排目录应写 `node_modules/`；`*.log` 只匹配根下，
  递归匹配写 `**/*.log`（Host `ExcludeRule.DescribeScope()` 已提供危险写法提示）。

### 7.4 验收清单

- [ ] 查看/翻页/返回只读；
- [ ] 新增合法规则后列表显示 Host 返回的新规则；非法规则显示 Host 拒绝原因且不落盘；
- [ ] 删除后列表与 Host 返回一致；
- [ ] 输入态 `Esc` 只取消，绝不提交；
- [ ] 若与 `ConfigDetail` 并存，两条路径写出的 `tasks.json` 字段与校验口径一致。

## 8. 恢复开发时的接入点（当前代码）

| 位置 | 需要做什么 |
|---|---|
| `src/FileSync.Ui/UiScreen.cs` | 加回 `Preview` / `Progress` / `ConflictCenter` / `RecoveryCenter` / `RecycleCenter` / `Settings`（按需） |
| `src/FileSync.Ui/UiLayout.cs` | `UiAction` / `UiKeyMap` 加回对应键（`1–5`、`C` / `R` / `S` / `T` 等）；注意与现有 `S` 保存、`N` 新建的键位冲突，统一排键 |
| `src/FileSync.Ui/UiConfirm.cs` | `UiConfirmKind` 加回 `Decision` / `RunRecovery` / `RestoreRecycle` |
| `src/FileSync.Ui/UiConfigView.cs` / `UiLogView.cs` | 保持现有精简画面；新画面用独立纯状态类，不把复杂逻辑塞回窗口 |
| `src/FileSync.Ui/Win32Window.cs` | 加回 `Handle*Key` 与 `Draw*`；复用现有三区布局、字体复用、绘制辅助与 P/Invoke 声明 |
| `src/FileSync.Ui/HostBridge.cs` | 无需改动：`HostBridge.Send<TResponse>(request, pipeName)` 已可发所有旧契约请求 |
| `src/FileSync.Host/Ipc/SessionHost.cs` | 旧命令分发与处理**仍在**（`StartPreview` / `GetRunProgress` / `GetPreviewPage` / `StartSync` / `ListConflicts` / `GetRecovery` / `RunRecovery` / `ListRecycle` / `GetRecycleEntry` / `RestoreRecycleEntry` / `GetTaskSettings` / `AddExcludeRule` / `RemoveExcludeRule`）；`IpcCommand` 也仍装配对应服务 |
| 测试 | 旧纯状态测试可从 `d0fae88^` 取回：`UiRunViewTests.cs` / `UiCenterViewTests.cs` / `UiRecycleViewTests.cs` / `UiSettingsViewTests.cs`；窗口启动与 P/Invoke 布局门禁继续保留 |

注意：`IpcProtocol.SchemaVersion` 目前是 4；恢复 UI **不需要改契约**（旧命令都在），
除非同时扩展新字段，否则不要无故升版本。

## 9. 风险与待决清单

1. **引擎未实现策略**：`PreferA` / `PreferB` / `NewOnly` 需要先定判定表语义并经产品拍板（`docs/任务计划.md` D8）。
2. **回收区原路径丢失**：D9；精确还原需要改存储格式并过跨版本夹具门禁。
3. **恢复中心写路径**：「立即恢复」必须始终走 `StartupRecovery` 与二次确认，UI 不得绕过引擎。
4. **键位冲突**：精简 UI 已占用 `S`（保存）、`N`（新建）、`D`（删除）、`L`（日志）、`C`（完成项切换）；
   恢复多画面时必须重新设计全局键位表并在帮助浮层与测试里钉住。
5. **内存验收**：T4.6 的 UI 内存与隔离验收在精简 UI 后尚未重测；恢复复杂画面后需重新按 4–7 MB 口径验证
   （不得改测量口径宣称达标）。
6. **规范文档口径**：`docs/PRD.md` FR-11 与 `docs/UI方案-自绘低内存.md` 仍描述完整画面集（规范只读）；
   实际实现以当前精简方案 + 本文档（待开发）为准，恢复开发时需同步更新产品文档由监督者处理。
