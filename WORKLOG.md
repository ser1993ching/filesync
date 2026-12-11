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
- `Directory.Build.props`：net8.0、Nullable、ImplicitUsings、LangVersion latest、TreatWarningsAsErrors；构建产物统一输出到 `artifacts/`。
- `Directory.Packages.props`：集中包版本管理（xunit 2.9.2 / test sdk 17.11.1）。
- **分层门禁**（`tests/FileSync.Tests/ArchitectureTests.cs`）：
  - 按 csproj 校验项目级依赖方向与总览 §3 完全一致；
  - 按程序集校验 P/Invoke 只允许出现在 `Platform.Windows` 与 `Ui`；
  - `Core` 不得引用 `System.IO.FileSystemWatcher`；
  - `Ui` 不得引用 `Engine` / `Storage` / `Core`。
- **路径安全基线**：`RelativePath` + `PathValidator`（防路径穿越、保留设备名、尾随点/空格、非法字符、通配符），含单元测试。
- 验收结果：`dotnet build` 0 警告 0 错误；`dotnet test` 50/50 通过；`FileSync.Ui.exe` 实测可启动并保持存活（Win32 路径可用）。

## 进行中

- 阶段 0 实验一：**NTFS 侧能力探测**。

## 下一步

1. NTFS 侧能力探测：原子创建 / 同目录重命名 / 原子替换 / Flush 持久化 / 文件锁 / 时间戳精度 / 文件 ID 稳定性 / 大小写折叠 / 长路径。结论写入 `docs/experiments/`。
2. Journal 半写与崩溃恢复实验。
3. 三方状态机随机模型测试。
4. 真实 NAS（两种 SMB 服务端）能力探测。

## 已知风险与未决问题

- .NET 8 已于 2026-11-10 结束 Microsoft 支持（总览 §2.1）。项目按已确认决策保留 .NET 8，发布前需产品负责人确认风险接受。
- NAS 端语义尚未验证：SMB 的原子替换、Flush、文件锁、时间精度必须实机探测后才能确定安全降级策略。
- 本机无 NAS 环境，阶段 0 的 SMB 实验需要外部 NAS，或本地 Samba / Windows 共享服务配合。
- `FileSync.Ui` 目前只是窗口骨架，尚未接入 `IHostBridge`；完整 UI 属阶段 4。
- `FileSync.Core` 目前只有词汇类型，三方判定算法属阶段 1。
- `StateLayout` 尚未实现读写；`IStateStore` 只有契约，Journal 实现在阶段 1。

## 最近一次 commit

- （待提交）
