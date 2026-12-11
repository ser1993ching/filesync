# FileSync 工作日志

> 供新会话无缝续接使用。每次 commit 前更新。
> 路线依据：`docs/v3-技术架构总览.md` 第 8 节；当前处于 **阶段 0：技术验证**。
> 规范文档（`docs/`）只读；实验结论写入 `docs/experiments/` 或本文件。

## 已完成

### 里程碑 0-1：解决方案骨架与分层门禁

- 建立 `FileSync.sln`，共 7 个模块工程 + 1 个测试工程：
  | 工程 | 职责 | 项目级依赖 |
  |---|---|---|
  | `src/FileSync.Abstractions` | 端点 / 状态存储 / 变化源 / 租约 / IPC 契约 | 无 |
  | `src/FileSync.Core` | 三方判定词汇（SyncDecision、Fingerprint、PathState、BaseEntry） | Abstractions |
  | `src/FileSync.Storage` | Journal + Snapshot 磁盘布局（`StateLayout`） | Abstractions |
  | `src/FileSync.Platform.Windows` | NTFS / SMB / USN / FSW 平台层；阶段 0 探测实验落点 | Abstractions |
  | `src/FileSync.Engine` | SyncTask / ScanEpoch / ScanResult / SyncPlan 模型 | Abstractions, Core, Storage, Platform.Windows |
  | `src/FileSync.Host` | CLI 入口（`version` / `doctor` / `help`） | Abstractions, Core, Engine, Storage, Platform.Windows |
  | `src/FileSync.Ui` | 原生 Win32 + GDI 窗口骨架（WinExe，未使用 WinForms/WPF） | Abstractions |
  | `tests/FileSync.Tests` | xUnit 测试工程 | 全部（仅测试用） |
  | `tools/FileSync.Experiments` | 阶段 0 实验驱动（只观测，不写同步状态） | Abstractions, Platform.Windows |
- `Directory.Build.props`：net8.0、Nullable、ImplicitUsings、LangVersion latest、TreatWarningsAsErrors；产物统一输出到 `artifacts/`。
- `Directory.Packages.props`：集中包版本管理。
- **分层门禁**（`tests/FileSync.Tests/ArchitectureTests.cs`）：
  - 按 csproj 校验项目级依赖方向与总览 §3 完全一致；
  - 按程序集校验 P/Invoke 只允许出现在 `Platform.Windows` 与 `Ui`；
  - `Core` 不得引用 `System.IO.FileSystemWatcher`；
  - `Ui` 不得引用 `Engine` / `Storage` / `Core`。
- **路径安全基线**：`RelativePath` + `PathValidator`（防路径穿越、保留设备名、尾随点/空格、非法字符、通配符），含单元测试。
- 验收结果：`dotnet build` 0 警告 0 错误；`dotnet test` 50/50 通过；`FileSync.Ui.exe` 实测可启动并保持存活。

### 里程碑 0-2：NTFS 侧能力探测（实验一）

- 实现：`src/FileSync.Platform.Windows/Endpoints/EndpointCapabilityProbe.cs` + `Native/WindowsNative.cs`；驱动 `tools/FileSync.Experiments endpoint`。
- 探测 14 项能力，全部留下可复现证据；结论写入 `docs/experiments/01-ntfs-capability-probe.md`。
- **关键结论（直接约束阶段 1 实现）**：
  1. 提交原语必须是 `SetFileInformationByHandle(FileRenameInfoEx)` + `REPLACE_IF_EXISTS | POSIX_SEMANTICS`。
     `File.Move(overwrite: true)` 在目标被打开时直接失败（Win32 错误 5）；缺 POSIX 标志同样失败；带 POSIX 标志时替换成功且旧句柄读到完整旧内容、新读者读到完整新内容（原子替换成立）。
  2. 共享冲突是常态：目标被独占打开时替换失败（0x80070020 / 0x80070005）。必须映射为可重试错误，不得解释为「文件不存在」或删除依据。
  3. `CREATE_NEW` 是原子的（2 线程并发创建只有 1 次成功），可作多客户端任务租约文件的创建原语。
  4. 文件 ID 在重开与重命名后稳定、复制后改变 → 重命名检测可用文件 ID 作第一判据（仍需处理硬链接/卷迁移/ID 重用）。
  5. mtime 以 100ns 粒度存储，但只可用于快速筛选。
  6. 本卷大小写不敏感 → 路径比较必须用端点声明规则，禁止全局 `OrdinalIgnoreCase`。
  7. .NET 8 托管 API 不受 MAX_PATH 限制；平台层原生调用必须自行加 `\\?\` 前缀。
  8. ADS 可用 → 必须显式排除或单独建模。
  9. 本机 USN 读取在 C:/D:/E: 全部失败（Win32 错误 1，当前进程非管理员）→ 扫描必须完整遍历子树。
  10. `FlushFileBuffers` 成功不等于掉电持久化 → 提交后仍须内容复核。
- 回归门禁：`tests/FileSync.Tests/EndpointCapabilityProbeTests.cs`（10 个断言）把上述语义固定下来。

### 里程碑 0-3：Journal 半写与崩溃恢复（实验二）

- 实现（可直接进入阶段 1 复用）：
  - `src/FileSync.Storage/Journal/JournalFormat.cs` —— 记录格式定稿
  - `src/FileSync.Storage/Journal/JournalWriter.cs` —— 追加式写入、串行、序号分配、校验和
  - `src/FileSync.Storage/Journal/JournalReader.cs` —— 流式重放、尾部半写截断、中间损坏只读诊断
  - `src/FileSync.Storage/Snapshots/SnapshotStore.cs` + `StateManifest.cs` —— 临时快照 → Flush → 重读校验 → 发布 → 原子替换 manifest
- 实验驱动：`tools/FileSync.Experiments journal`，7 个故障注入场景全部通过；结论写入 `docs/experiments/02-journal-crash-recovery.md`。
- **关键结论**：
  1. 记录格式：32 字节固定头 + TaskId + Payload；校验和覆盖「头 [0,28) + TaskId + Payload」，不含校验和字段自身；算法标识写入 Flags 字段自描述。
  2. 校验和用 CRC-32/ISO-HDLC（规范允许「CRC32C 或等效校验」）：.NET 8 的 `System.IO.Hashing` 只提供 `Crc32`，`Crc32C` 自 .NET 9 起才有。
  3. **尾部半写可安全截断，中间损坏必须停机**，区分依据是损坏位置是否为文件最后一条记录。中间损坏时既不得跳过继续写，也不得截断。
  4. 长度完整但校验和失败的**末条**记录按尾部半写处理（截断末条不丢数据，比停机更安全）。
  5. 序号不连续必须停机（记录丢失无法靠截断修复）。
  6. 追加式写入已验证：追加不改变任何既有字节。
  7. 真实崩溃已验证：子进程被强杀后重放得到干净前缀，截断恢复后完全健康。
  8. Snapshot 提交流程已验证：崩溃时 manifest 仍指向旧快照、旧快照文件完好、遗留 `.tmp` 无引用；旧快照清理只发生在 manifest 更新之后。
  9. 重放内存有界：40 MB journal 全量重放，强制 GC 后保留堆增量 0 KB。
- 回归门禁：`tests/FileSync.Tests/JournalTests.cs`（8 个）+ `SnapshotStoreTests.cs`（6 个）。

### 里程碑 0-4：三方状态机与随机模型测试（实验三）

- 实现：`src/FileSync.Core/Merge/ThreeWayMerge.cs` —— 判定表实现，输出判定 + 依据 + 是否破坏性 + 是否需要冲突副本。
- 判定表逐行单测：`tests/FileSync.Tests/ThreeWayMergeTableTests.cs`（15 行判定表全覆盖 + 6 个边界断言）。
- 随机模型测试：`tests/FileSync.Tests/ThreeWayMergeModelTests.cs`（200 种子 × 60 步 = 12 000 次判定）。
- 结论写入 `docs/experiments/03-three-way-state-machine.md`。
- **关键结论**：
  1. 「已变」必须由完整指纹证明；Metadata/Quick 指纹不足以判定变化，缺完整指纹即 Unknown，不得猜测。
  2. 未扫描到 ≠ 不存在：某侧未观察到且观察非 Complete → 直接 Unknown，不产生删除结论。
  3. 名称冲突优先于一切判定，停止该路径自动写入。
  4. 删除类判定标记为破坏性（走回收区 + 熔断）；冲突类标记为需要保留双方副本。
  5. 墓碑等价于「Base 不存在」：文件在一侧重现时向另一侧传播。
  6. 随机模型必须触发全部 12 种判定，否则测试判为无效（覆盖不足即失败）。
- **测试有效性已验证**：故意把「A → B」注入成「B → A」，判定表单测与随机模型测试同时失败；还原后全绿。

### 里程碑 0-5：SMB / UNC 端点能力探测（实验四）

- 探测工具泛化：`Ntfs/NtfsCapabilityProbe` → `Endpoints/EndpointCapabilityProbe`，新增 UNC 支持
  （`--unc-server` / `--unc-share`，命令名 `ntfs` → `endpoint`），新增「降级提交协议」探测项。
- 探测环境（`tools/smb-lab/`，可完整重建）：
  | 端点 | 服务端实现 |
  |---|---|
  | `E:\` | 本机 NTFS（对照组） |
  | `\\localhost\E$` | Windows 内置 SMB 服务端 |
  | `\\172.22.255.186\filesync` | WSL 内的 Samba 4.15.13（不同实现） |
- 结论写入 `docs/experiments/04-smb-endpoint-capability.md`。
- **关键结论**：
  1. **两种 SMB 服务端都不支持 `FileRenameInfoEx`**（三个场景全部 Win32 错误 87）→ 提交原语必须按
     `EndpointCapabilities.AtomicReplace` 分支，本地 NTFS 的结论**不得外推到 NAS**。
  2. **降级提交协议在两种 SMB 上都实测可执行**：旧版本移动进回收区 → 新文件移入正式路径 → 复核内容，
     旧版本完整保留。崩溃窗口 = 正式路径暂时不存在，必须靠 CommitIntent + OperationId 收口。
  3. **ADS 支持因服务端而异**：NTFS 与 Windows SMB 支持，Samba 不支持（HRESULT 0x8007007B）→ ADS 必须显式排除。
  4. SMB 端点无 USN → 扫描必须完整遍历子树 + 周期对账。
  5. `FlushFileBuffers` 成功不等于持久化 → **不声明 `DurableFlush`**，提交后必须内容复核。
  6. `CREATE_NEW` 在 SMB 上保持原子 → 可作租约文件创建原语。
  7. 文件 ID 是服务端本地概念（Samba 与 Windows SMB 卷序列号不同），不可跨端点比较。
- 回归门禁：`tests/FileSync.Tests/SmbEndpointCapabilityTests.cs`（7 个断言，环境变量
  `FILESYNC_PROBE_SMB_ROOT` 指向 SMB 根目录时生效，未设置时整体跳过）。
- 验收结果：`dotnet build` 0 警告 0 错误；`dotnet test` 106/106 通过（配置 SMB 端点时），
  99 通过 + 7 跳过（未配置 SMB 端点时）。

### 里程碑 0-6：SMB 断线 / 重连 / 权限变化 / 凭据失效（实验五）

- 驱动：`tools/FileSync.Experiments smb-fault`（`SmbFaultCommand.cs`），直接对 Samba 注入
  `pkill smbd` / `chmod 0000` / 改密码，并记录**原始 Win32 错误码**。
- 结论写入 `docs/experiments/05-smb-fault-injection.md`。
- **关键结论**：
  1. **UNC 上的 `ERROR_BAD_NETPATH(53)` 是「服务端不可达」，不是「路径不存在」。**
     断线时读取一个确实存在的文件报的是 53，不是 2/3。判成 NotFound 会把远端当成空目录 → 批量删除。
  2. **端口可达 ≠ 端点可用**：服务端重启后 TCP 445 立即可达，客户端却要 **58 次尝试 / 29.5 秒** 才恢复，
     期间错误码始终是 53。恢复判定必须实际读写一次，重试必须带退避 + 抖动 + 预算。
  3. 恢复窗口内的错误码与「服务端彻底不可用」完全相同 → 客户端无法区分重启与宕机，不得据此推断恢复进度。
  4. 权限收回 → Win32 **5**（Access denied）；凭据失效 → Win32 **1326**（用户名或密码不正确）；
     两者都归 `AccessDenied`，**不得无限重试**；实测恢复后立即可用。
  5. 断线前持有的句柄在断线后立即失效（写入报 59）→ 断线期间的操作必须整批重做。
- 实现：`src/FileSync.Platform.Windows/Endpoints/WindowsErrorClassifier.cs`
  （Win32 → `EndpointErrorKind` 映射，未知错误码归 `Unknown` 且不可重试）。
- 回归门禁：`tests/FileSync.Tests/WindowsErrorClassifierTests.cs`（22 个断言）。

### 里程碑 0-7：NAS 任务租约与双客户端竞争（实验六）

- 驱动：`tools/FileSync.Experiments lease-race`（`LeaseRaceCommand.cs`）。
  **竞争者用多个独立进程模拟**（每个进程一条独立 SMB 会话），参数经作业文件传递
  （UNC 路径经命令行与 Git Bash 传递会被折叠掉反斜杠）；所有竞争者等到同一时刻再发起抢占。
- 结论写入 `docs/experiments/06-nas-lease-and-client-race.md`。
- **关键结论**：
  1. **抢占用不覆盖式创建（`CREATE_NEW`）可靠**：6 个独立客户端并发抢占，恰好 1 个成功，
     其余收到 Win32 80（`ERROR_FILE_EXISTS`）。本地 NTFS 与 SMB 一致。
  2. **续租不能用「写临时文件 + `File.Move(overwrite)`」**：只要有读者持有租约文件，替换就失败
     （本地 44/87、SMB 55/80）。本地可改用 `FileRenameInfoEx`；SMB 上该原语不可用（实验四），
     只能走**定长原地覆盖**。
  3. **读者必须以 `FileShare.ReadWrite | Delete` 打开租约**：默认 `File.ReadAllText` 只共享读，
     读者自身约 5% 的读取被共享冲突拒绝，且会堵死续租方；改共享后 BUSY 归零。
  4. **租约记录必须定长**（512 字节）且原地覆盖不改变长度：实测本地 6 万次、SMB 6 千次并发读取
     **MALFORMED 均为 0**（未观察到撕裂读）。
  5. **释放必须先读出内容比对 `LeaseId`**：不匹配的释放被拒绝，租约文件仍在。
  6. **过期接管必须二次确认**：过期 → 等宽限期 → 重读确认心跳未推进 → 才接管；心跳推进则拒绝。
  7. 租约不是互斥锁：阻止不了用户直接改 NAS 文件，破坏性操作前仍须复核目标现状。

### 里程碑 0-8：10 万 / 100 万文件流式扫描与内存曲线（实验七）

- 驱动：`tools/FileSync.Experiments scan-memory`（`ScanMemoryCommand.cs`）。
  合成树：100 个宽目录（每目录 1 万文件）+ 100 层深层目录 + 4 KB 小文件 + 2 个 256 MB 大文件。
- 测量分开报告：托管堆（存活/原始）、Working Set、Private Bytes、GC 次数、累计分配。
- 结论写入 `docs/experiments/07-scan-memory-curve.md`。
- **关键结论**：
  1. 文件数 1 万 → 100 万（100 倍），**存活托管堆稳定在 440–450 KB**，Working Set 36 MB → 45 MB，
     Private Bytes 15 MB → 22 MB → **不按文件数线性增长**（符合《低内存存储与扫描架构》§6 第 1 条）。
  2. 累计分配从 6 MB 涨到 890 MB，但全是可回收垃圾；**存活量与文件数无关**。
  3. 对照路线：条目放进 `List` 约 **319 字节/文件** → 100 万文件 ≈ **304 MB** 托管堆
     → 扫描结果必须流式落盘，不得在内存里累积全量条目。
  4. 增量哈希 256 MB 大文件时峰值内存不涨（固定 128 KB 缓冲）。

### 里程碑 0-9：文件提交协议与崩溃恢复（实验八）

- 原型：`tools/FileSync.Experiments/CommitPrototype.cs` + `CommitRecoveryCommand.cs`
  （命令 `commit-recovery` / `commit-worker`）。**是实验原型，不是生产实现**，
  阶段 1 的 Executor 按本实验结论重写。
- 规模：31 个场景（1 正常路径 + 15 个崩溃点 × 2 种起点）× 3 种运行环境
  （本地 NTFS 原子替换 / 本地降级协议 / **Samba 共享降级协议**），全部通过四条不变量。
- 结论写入 `docs/experiments/08-commit-and-recovery.md`。
- **关键结论**：
  1. **恢复时的「重新执行提交阶段」必须重放「旧目标移入回收区」** —— 这是实验查出的真实缺陷：
     第一版原型直接提交临时文件，原子替换把旧目标覆盖掉，**旧版本静默丢失**（5 个场景失败）。
     规范 §4.1 覆盖四步必须整体重放。
  2. 临时文件不完整 → 删除并标记 `Retryable`，**绝不**把半截文件当正式文件提交。
  3. Base 只在正式路径确实是预期新内容时推进；目标被外部改成别的 → `TargetChanged` 停止自动恢复。
  4. 降级协议在 Samba 上跑通全部场景，与 NTFS 判定一致；新版本不可用时**回滚旧版本**，不留空目标。
  5. 恢复阶段往已有 journal 追加记录时**序号必须接续**，否则重放判定为中间损坏。
  6. 崩溃注入**不能用 `Environment.FailFast`**（交互式 Windows 会弹「应用已停止工作」对话框卡住），
     改用「标记文件 + 父进程强杀」，效果一致且无副作用。
- 新增产品代码：
  - `FileSync.Abstractions.State.StateRecordType` 追加 8 个事务状态（追加在末尾，既有数值不变）；
  - `FileSync.Platform.Windows.Endpoints.AtomicReplace.TryReplace` —— 公开的原子替换原语。
- 回归门禁：`tests/FileSync.Tests/AtomicReplaceTests.cs`（5 个断言）。

## 进行中

- 阶段 0 退出条件复核；随后进入阶段 1（可靠同步核心）。

## 下一步

1. **阶段 0 退出条件复核**（总览 §8）：逐条对照清单，确认每个关键语义都有可复现实验结论、
   每个不可靠能力都有安全降级方案。
2. **进入阶段 1：可靠同步核心** —— 端点抽象、扫描、三方判定接入、计划、事务执行、回收区、恢复。
   建议顺序（上游依赖最少的前置优先）：
   a. 端点抽象（`IFileSystemEndpoint` 的 Windows 实现 + FakeEndpoint）+ 端点能力档案；
   b. 扫描器（流式、有界内存，对齐实验七的曲线）；
   c. 三方判定接入扫描结果（复用 `ThreeWayMerge`）；
   d. 计划生成与事务执行（按实验八的协议重写）；
   e. 回收区与恢复器（按实验八的判定表）。
3. 阶段 1 期间继续跟进两个环境缺口：管理员权限复测 USN、真实商用 NAS 探测。

## 已知风险与未决问题

- .NET 8 已于 2026-11-10 结束 Microsoft 支持（总览 §2.1）。项目按已确认决策保留 .NET 8，发布前需产品负责人确认风险接受。
- **真实商用 NAS 尚未实测**：已覆盖 Windows SMB 与 Samba 两种服务端实现，但规范 §10 要求的「常见 NAS」硬件仍缺。
  结论不得从 Samba / Windows SMB 外推到任意 NAS。
- **跨机器的租约续期可见性未测**：本实验的读者与持有者同机，可能共享 SMB oplock 缓存。
  实现对「读到过期租约」必须保守（宁可多等一轮宽限期）。
- 时钟漂移与网络分区下的租约接管未测。
- 网络分区（丢包 / 慢响应 / 超时未断）未测；多客户端并发断线未测（属阶段 2）。
- 独占共享语义在 SMB 上**可能由本机重定向器强制而非服务端强制**，跨机器占用行为未验证。
- 本机 USN 探测全部失败，无法区分「权限不足」与「卷不支持」。需要在管理员权限下复测。
- manifest 原子替换用 `File.Move(overwrite)`：manifest 被其它进程独占打开时会失败，必须映射为可重试错误。
- 本阶段的「崩溃」是进程被强杀（OS 仍刷新文件缓存）；「未刷盘数据丢失」是建模出来的（截断临时文件），不是实测掉电。
- 提交实验只覆盖单文件覆盖操作；目录级操作、删除协议、多客户端并发未纳入（阶段 1 / 2）。
- 随机模型只覆盖判定层。
- `FileSync.Ui` 目前只是窗口骨架，尚未接入 `IHostBridge`；完整 UI 属阶段 4。
- Git Bash 会把 UNC 路径与相关环境变量里的 `\\` 折叠成 `\`：命令行传 UNC 会失效，
  环境变量必须在 Windows 侧（PowerShell）设置。工具已用 `--unc-server` / `--unc-share` 规避。
- WSL 里的 Samba 对 `interfaces` 匹配很敏感（`0.0.0.0/8` 只覆盖 0.x 段），实验环境不要限制 `interfaces`。

## 最近一次 commit

- `b04ad40 feat(skeleton): 建立 .NET 8 解决方案骨架与依赖分层门禁`
- `52a497b feat(platform): 阶段 0 实验一 —— NTFS 侧能力探测`
- `9c09259 feat(storage): 阶段 0 实验二 —— Journal 半写与崩溃恢复`
- `4fdebd9 feat(core): 阶段 0 实验三 —— 三方状态机与随机模型测试`
- `469189f feat(platform): 阶段 0 实验四 —— SMB/UNC 端点能力探测与降级提交协议`
- `9478134 feat(platform): 阶段 0 实验五 —— SMB 断线/重连/权限变化与错误码映射`
- `5291c0d feat(platform): 阶段 0 实验六 —— NAS 任务租约与双客户端竞争`
- （下一步：提交里程碑 0-8 / 0-9）
