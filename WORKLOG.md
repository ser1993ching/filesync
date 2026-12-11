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

- 实现：`src/FileSync.Platform.Windows/Ntfs/NtfsCapabilityProbe.cs` + `Native/WindowsNative.cs`；驱动 `tools/FileSync.Experiments ntfs`。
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
- 回归门禁：`tests/FileSync.Tests/NtfsCapabilityProbeTests.cs`（8 个断言）把上述语义固定下来。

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

## 进行中

- 阶段 0 收尾：汇总阶段 0 结论，评估退出条件是否满足。

## 下一步

1. 真实 NAS（两种 SMB 服务端）能力探测；本机无 NAS，需外部环境或本地 Samba/Windows 共享服务配合。**这是阶段 0 唯一的硬缺口**（总览 §7：真实 NAS 验证必须在阶段 0 开始）。
2. 管理员权限下复测 USN（当前非管理员导致所有固定卷读取失败）。
3. 阶段 0 退出条件复核后进入阶段 1：端点抽象、扫描、三方判定接入、计划、事务执行、回收区、恢复。

## 已知风险与未决问题

- .NET 8 已于 2026-11-10 结束 Microsoft 支持（总览 §2.1）。项目按已确认决策保留 .NET 8，发布前需产品负责人确认风险接受。
- **阶段 0 尚未完成 NAS 侧验证**：SMB 的原子替换、Flush、文件锁、时间精度、租约语义全部未实测。这是当前最大风险，退出条件未满足。
- 本机 USN 探测全部失败，无法区分「权限不足」与「卷不支持」。需要在管理员权限下复测。
- manifest 原子替换用 `File.Move(overwrite)`：manifest 被其它进程独占打开时会失败，必须映射为可重试错误。
- 本阶段的「崩溃」是进程被强杀（OS 仍刷新文件缓存），只能证明协议层面的半写识别与恢复，不能证明掉电持久性。
- 随机模型只覆盖判定层，尚未覆盖执行层的故障注入（临时文件、提交、回滚），属阶段 2。
- `FileSync.Ui` 目前只是窗口骨架，尚未接入 `IHostBridge`；完整 UI 属阶段 4。

## 最近一次 commit

- `b04ad40 feat(skeleton): 建立 .NET 8 解决方案骨架与依赖分层门禁`
- `52a497b feat(platform): 阶段 0 实验一 —— NTFS 侧能力探测`
- `9c09259 feat(storage): 阶段 0 实验二 —— Journal 半写与崩溃恢复`
- （下一步：提交里程碑 0-4）
