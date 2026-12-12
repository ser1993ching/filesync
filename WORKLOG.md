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

### 里程碑 1-1：端点抽象、能力档案与提交协议（阶段 1 起手）

- 契约（`FileSync.Abstractions`）：
  - `IFileSystemEndpoint` 补齐端点原语：流式枚举、元数据、读写、临时文件、Flush、
    提交、**端点内移动 `MoveAsync`**、回收区、删除。枚举是"物理视图"（含临时文件），
    "什么是用户文件"由扫描器判断。
  - `TemporaryFileNaming` —— 临时文件命名约定（`.{目标名}.filesync-tmp.{操作标识}`），
    目标名过长按单级名称上限截断；解析取**最后一个**标记，目标名本身含标记也能正确还原。
  - `TemporaryFile` —— 端点返回的临时文件句柄（路径 + 可写流），
    调用方不需要知道端点怎么生成临时文件名。
  - `ContentDigest` —— SHA-256 增量摘要（128 KB 固定缓冲），
    放在 Abstractions 是因为平台层与引擎层都要用，两者是同层兄弟不能互相引用。
  - **`CommitProtocol`** —— 提交协议的唯一实现（Abstractions 层），本地端点与 NAS 端点共用：
    复核临时文件（长度 + 摘要）→ 复核目标身份 → 旧版本移入回收区 → 提交（按能力分支）
    → 提交后复核。提交失败且正式路径为空时把旧版本搬回（不留空目标）；
    正式路径被他人占用时不覆盖，旧版本留在回收区。
- 平台实现（`FileSync.Platform.Windows`）：
  - `WindowsFileSystemEndpoint` —— 本地 NTFS 与 UNC/SMB 共用一套代码，差异只来自能力档案。
    原子替换走 `FileRenameInfoEx`（`AtomicReplace.TryReplace`），降级路径走不覆盖式改名，
    目标已存在就失败（绝不静默覆盖别人刚写入的文件）。
  - 端点不可达（Win32 53/59 等）与"文件不存在"严格区分：查询返回不存在时会再探测可达性，
    不可达抛 `EndpointUnavailable`（否则远端会被当成空目录 → 批量删除）。
  - 读写一律 `FileShare.ReadWrite | FileShare.Delete`（实验六结论）。
  - `WindowsErrorClassifier` 补 80/183（目标已存在 → 永久性冲突）。
- 门禁：`tests/FileSync.Tests/WindowsFileSystemEndpointTests.cs`（每例独占临时目录）、
  `CommitProtocolTests.cs`（用内存假端点注入提交阶段故障）、`TemporaryFileNamingTests.cs`；
  假端点 `FakeEndpoint` 升级为完整实现并复用同一个 `CommitProtocol`。
- **实现过程中查出的两个真实缺陷**（都已修）：
  1. `FileInfo.Exists` 对**目录恒为 false** —— 用它判断目录会让子目录整个消失
     （枚举与元数据两处都中招），改用 `File.GetAttributes`。
  2. 提交前必须**释放临时文件的写入句柄**：改名之后句柄仍指向正式路径上的文件，
     别的程序再以独占方式打开它就会失败（Windows 共享模式冲突）。
- 测试总数 167：160 通过 / 0 失败 / 7 跳过（跳过项是需要 SMB 环境的用例）。

### 里程碑 1-2：流式、有界内存扫描器（阶段 1 起手第二块）

- 新增契约（`FileSync.Abstractions`）：
  - `Scans/ScanEntry` —— 扫描观察条目（路径、类型、长度、时间、属性、文件身份、可选完整摘要）。
  - `Paths/PathOrder` —— **前序遍历序**排序：目录排在自己的子项之前，分段内按端点声明的大小写规则比较，
    比较键相同时按原文字典序收尾（保证是全序）。这个序与「深度优先遍历」是同一个序列，
    两侧端点的索引可以直接 merge-walk。比较过程零分配（按分段扫描字符串，不做 Split）。
  - `Endpoints/EndpointErrors` —— 与平台无关的异常分类入口（Win32 码映射仍留在平台层）。
- 新增磁盘格式（`FileSync.Storage/Index`）：
  - `ScanIndexFormat` —— 扫描索引的定长头 + 长度前缀记录流 + 尾（条目数 + CRC-32 + 结束魔数）。
  - `ScanIndexWriter` —— **写临时索引 → Flush → 校验 → 重新读取验证 → 改名发布**；
    未完成时临时文件被删除，绝不留下半截索引冒充有效观察结果。
  - `ScanIndexReader` —— 流式读取；读完校验校验和，并校验索引按前序遍历序**严格递增**
    （乱序索引会让 merge-walk 漏项）。
- 新增扫描器（`FileSync.Engine/Scan`）：
  - `Scanner` —— 显式栈的深度优先遍历：每个目录单独枚举 → 有界排序 → 写索引 → 再下钻。
    临时文件用 `TemporaryFileNaming` 过滤；联接/符号链接不跟随（避免环路）。
  - `DirectoryChildSorter` —— **单目录有界缓冲 + 溢写排序段 + 多轮归并**：
    内存里的条目数超过 `MaxEntriesInMemory` 就写临时排序段，段数超过 `MaxOpenRuns` 就多轮归并。
    宽目录因此不会造成无界内存增长（规范 §3「单目录项目数超过内存阈值时，写入临时排序段并归并」）。
  - `ScanRunFile` —— 排序段与索引使用同一套记录编码，归并时不必转换格式。
- **关键结论**：
  1. **扫描结果必须落盘为有序索引**：内存里只保留当前目录的有界缓冲，
     索引文件（`scan-<epoch>.idx`）是本轮 ScanEpoch 的有效观察结果。
  2. **端点不可达 → 抛端点级错误**：根目录枚举失败或错误类别为 `EndpointUnavailable`/`Timeout`
     时直接抛 `EndpointException`，绝不返回「空目录」冒充成功（实验五：UNC 断线报 Win32 53 而不是 2/3）。
  3. **子目录失败 → 整轮不完整**：失败的目录记入 `FailedDirectories`（有界 256 条），
     `IsComplete=false`，因此**不得据此产生删除候选**（规范 §3.1）。
  4. **取消/中断不发布索引**：临时索引被删除，半截索引不可能被当成有效观察结果。
  5. **USN 不可用 → 一律完整遍历**：本机 USN 读取在阶段 0 全部失败（需管理员权限），
     第一版不使用「目录 mtime/条目数」跳过任何子树，`TraversalMode=FullTraversal`。
  6. **完整指纹必须稳定**：哈希前后复核元数据，文件在计算过程中变化则摘要作废（不参与等价判断）。
- **内存曲线复测（实验七 §6 的落地要求）**：新增实验命令 `scan`，用**产品扫描器**跑同一棵树。
  | 规模 | 存活托管堆 | Working Set | Private Bytes | 耗时 |
  |---|---:|---:|---:|---:|
  | 20,102 文件 | 534 KB（基线 307 KB） | 45.8 MB | 21.7 MB | 0.3 s |
  | 100,302 文件 | 543 KB（基线 307 KB） | 49.5 MB | 24.5 MB | 1.4 s |
  文件数 ×5 → 存活堆只多 8 KB，**存活堆与文件数无关**（实验七：100 倍文件数、存活堆 1.02 倍）。
  单元测试（合成端点）：1 万文件 80 KB、10 万文件 216 KB，增长 136 KB。
- **顺带修掉的一个真实缺陷**：`FakeEndpoint` 的根目录枚举会返回**所有层级**的文件
  （过滤条件写反），只有扫描器这种真正递归下钻的消费者才会暴露它。
- 门禁：`tests/FileSync.Tests/ScannerTests.cs`（15）、`ScanIndexTests.cs`（6）、
  `PathOrderTests.cs`（7）、`ScannerMemoryTests.cs`（2）；新增合成端点 `SyntheticEndpoint`。
- 测试总数 198：191 通过 / 0 失败 / 7 跳过（跳过项是需要 SMB 环境的用例）。
- **本里程碑未做**：扫描 checkpoint（中断后从未完成目录续扫，规范 §3 要求）——
  当前实现是「取消即丢弃、未完成扫描不推进 Base」，续扫留到 1-5 恢复器一并处理。

### 里程碑 1-3：三方判定接入扫描结果

- `src/FileSync.Engine/Reconcile/Reconciler.cs` —— 三方 merge-walk：
  两侧扫描索引 + Base 索引按同一前序遍历序做一次线性归并，
  **内存里只保留三路的当前条目**（与文件数无关）。
- `ScanEntry` 扩展：增加 `IsTombstone`（墓碑）与 `LastOperationId`，
  因此 **Base 索引与扫描索引共用同一套磁盘格式**（少一套编解码器，也少一套格式漂移风险）。
- `PathOrder.CompareKeys` —— 只比较比较键、不附加原文字典序收尾，
  用于识别「比较键相同但原始名称不同」= **名称冲突**。
- **判定表逐行对齐实验三**（`ReconcilerTests`，15 个用例）：
  | Base | A | B | 判定 |
  |---|---|---|---|
  | 不存在 | 有 | 无 | CreateOnB |
  | 不存在 | 无 | 有 | CreateOnA |
  | 不存在 | 有 | 有（相同） | AdoptAsBase |
  | 不存在 | 有 | 有（不同） | KeepBothConflict |
  | 存在 | 未变 | 已变 | UpdateOnA |
  | 存在 | 已变 | 未变 | UpdateOnB |
  | 存在 | 已变 | 已变（相同） | AdoptAsBase |
  | 存在 | 已变 | 已变（不同） | KeepBothConflict |
  | 存在 | 删除 | 未变 | DeleteOnB |
  | 存在 | 未变 | 删除 | DeleteOnA |
  | 存在 | 删除 | 已变 | DeleteModifyConflict |
  | 存在 | 已变 | 删除 | DeleteModifyConflict |
  | 存在 | 删除 | 删除 | DeleteBoth |
  | 墓碑 | 有 | 无 | CreateOnB（墓碑 = Base 不存在） |
- **关键结论**：
  1. **Unknown / Incomplete 不产生删除结论**：`PathDecision.CanDelete` 要求
     「判定不是 Unknown + 判定是破坏性 + 两侧观察都是 Complete」三重条件同时成立。
  2. **缺失的可信度按子树粒度判定**：失败目录与跳过路径下的条目为 Incomplete，
     其余条目仍为 Complete（规范 §3.1：只把受影响子树标记为 Unknown，
     不得把它的所有后代当作已删除）。失败/跳过清单被截断时保守地整体降级。
  3. **被跳过的路径（联接/符号链接）会让扫描标记为不完整**：它们的内容本轮未被观察，
     缺失不得据此判定为删除。
  4. **名称冲突优先于一切判定**：两侧路径的比较键相同但原始名称不同 → 双方都判 Unknown。
     判定流为此带一项延迟（看到下一个路径才能确认冲突）。
  5. **类型冲突（同名一侧是目录、一侧是文件）→ Unknown**，停止自动写入。
  6. 目录本身不产生复制/删除动作（子项各自判定）；空目录的清理留给计划生成阶段。
- **内存复测**：判定 1 万文件与 10 万文件，存活堆增长 < 2 MB（实测远低于此）。
- 门禁：`tests/FileSync.Tests/ReconcilerTests.cs`（15）、`ScannerMemoryTests` 增加判定内存用例（1）。
- 测试总数 220：213 通过 / 0 失败 / 7 跳过。

## 进行中

- 阶段 1（可靠同步核心）进行中；里程碑 1-1（端点抽象 + 能力档案 + 提交协议）、
  1-2（流式有界内存扫描器）、1-3（三方判定接入扫描结果）已完成。

## 下一步

1. **阶段 1 里程碑 1-4**：计划生成与事务执行（按 `CommitProtocol` 的顺序重放，每一步先落 journal 再动作）。
2. **阶段 1 里程碑 1-5**：回收区与恢复器（按实验八的判定表）+ 扫描 checkpoint 续扫。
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
- **端点枚举是「物理视图」**：临时文件与目标同目录，必然出现在枚举结果里。
  扫描器必须用 `TemporaryFileNaming` 过滤，否则会把半截临时文件当用户文件同步出去。
- **提交前必须释放临时文件的写入句柄**：改名之后句柄仍指向正式路径上的那个文件，
  别的程序以独占方式打开它会失败（Windows 共享模式冲突）。
- 目录元数据不能用 `FileInfo.Exists` 判断（对目录恒为 false），必须用 `File.GetAttributes`。
- `IFileSystemEndpoint` 的临时文件契约：路径由端点给出（`TemporaryFile` 句柄），
  调用方不自己拼文件名；同一 operationId 的残留临时文件会被替换。

## 最近一次 commit

- `b04ad40 feat(skeleton): 建立 .NET 8 解决方案骨架与依赖分层门禁`
- `52a497b feat(platform): 阶段 0 实验一 —— NTFS 侧能力探测`
- `9c09259 feat(storage): 阶段 0 实验二 —— Journal 半写与崩溃恢复`
- `4fdebd9 feat(core): 阶段 0 实验三 —— 三方状态机与随机模型测试`
- `469189f feat(platform): 阶段 0 实验四 —— SMB/UNC 端点能力探测与降级提交协议`
- `9478134 feat(platform): 阶段 0 实验五 —— SMB 断线/重连/权限变化与错误码映射`
- `5291c0d feat(platform): 阶段 0 实验六 —— NAS 任务租约与双客户端竞争`
- `5110252 feat(platform): 阶段 0 实验七/八 —— 扫描内存曲线、提交协议崩溃恢复与退出复核`
- `3b344af feat(platform): 阶段 1 里程碑 1-1 —— 端点抽象、能力档案与统一提交协议`
- `a58180d feat(engine): 阶段 1 里程碑 1-2 —— 流式、有界内存扫描器`
- （本次提交：里程碑 1-3 三方判定接入扫描结果）
