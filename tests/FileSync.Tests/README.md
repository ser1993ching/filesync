# FileSync.Tests（测试与门禁）

**定位**：全解决方案的自动化测试与**架构门禁**。xUnit 驱动，一个项目覆盖所有层。

## 测试面

| 类别 | 代表用例 |
|---|---|
| 纯逻辑 | `ThreeWayMergeTableTests`（判定表逐行）、`PathOrderTests`、`RelativePathTests`、`RetryBackoffTests` |
| 随机模型 | `SyncRandomModelTests` / `ThreeWayMergeModelTests`：随机操作序列（改/删/改名/并发）后检查**两端是否收敛**，用种子复跑 |
| 状态与存储 | `JournalTests`、`JournalCompactionTests`、`SnapshotStoreTests`、`ScanIndexTests`、`CrossVersionStateTests`（读 .NET 8 真实写出的旧状态字节） |
| 崩溃与故障注入 | `RecoveryCrashTests`、`FaultInjectionTests`、`CrashInjectionSupport`（标记文件 + 父进程强杀整棵进程树） |
| 引擎端到端 | `SyncEngineEndToEndTests`、`SyncEngineRetryTests`、`SyncEngineLeaseTests`、`SyncEngineMonitorTests` |
| 平台 | `WindowsFileSystemEndpointTests`、`WindowsErrorClassifierTests`、`SmbEndpointCapabilityTests`、`MappedDriveEquivalenceTests`（映射盘与 UNC 等价） |
| 凭据 | `WindowsCredentialStoreTests`（真写 Windows 凭据管理器，用完即删） |
| 低内存 | `ScannerMemoryTests`、`MemoryAcceptanceToolTests` |
| 架构门禁 | `ArchitectureTests`：逐项目核对依赖方向、P/Invoke 白名单、命名空间一致性 |
| CLI | `HostCliTests`、`HostCliEndpointFailureTests`、`HostCliMonitorTests` |

## 技术原理（通俗版）

1. **不放宽断言换取绿**。测试红了先怀疑实现。
2. **每条新用例都要能被变异杀死**：故意改坏一处实现，用例必须变红；否则说明它什么都没守住。这一步是流程的一部分，不是可选项。
3. **崩溃注入用「标记文件 + 父进程强杀整棵进程树」**，不用 `Environment.FailFast`——后者会弹出「已停止工作」对话框，把实验卡死。
4. **故障注入一律在测试侧**（装饰器 / 独立工作进程），生产代码不留测试专用钩子。
5. 分层门禁（`ArchitectureTests`）读各项目 `csproj` 校验依赖：Core 不许引平台、UI 不许引引擎、P/Invoke 只许出现在平台层与 UI。

## 门禁

```bash
dotnet build FileSync.sln --nologo
dotnet test  FileSync.sln --nologo
dotnet format FileSync.sln --verify-no-changes --no-restore
```

基线要求：**Build 0 警告 0 错误**、测试全绿（SMB 真机用例需 `FILESYNC_PROBE_SMB_ROOT`，未设置时跳过，**跳过不代表 NAS 验收**）、格式检查干净。

## 目录里的特殊件

| 路径 | 作用 |
|---|---|
| `Fixtures/net8-state/` | .NET 8 真实写出的状态字节，用于守住存储格式向后兼容。**不要删** |
| `Fixtures/`（其余） | 各种静态夹具 |
| `ProjectFiles/`（构建产物） | 从各项目 csproj 复制而来，供 `ArchitectureTests` 读取 |

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| xUnit | — | .NET 常用单元测试框架 |
| UNC | Universal Naming Convention | 通用命名约定（`\\server\share`） |
| SMB | Server Message Block | 服务器消息块（Windows 文件共享协议） |
| NAS | Network Attached Storage | 网络附加存储 |
| CLI | Command-Line Interface | 命令行界面 |
| csproj | C# Project File | C# 项目文件 |
