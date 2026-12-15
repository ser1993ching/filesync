# 各项目 README 索引

每个项目目录下的 `README.md` 说明该项目**做什么**、**为什么这样分层**、依赖方向与术语。缩写一律给出全称与中文名。

| 项目 | 一句话 |
|---|---|
| [`src/FileSync.Abstractions`](src/FileSync.Abstractions/README.md) | 公共契约（接口/枚举/值类型），不写逻辑 |
| [`src/FileSync.Core`](src/FileSync.Core/README.md) | 三方判定与内容指纹，纯计算 |
| [`src/FileSync.Storage`](src/FileSync.Storage/README.md) | 日志式状态存储、扫描索引、回收区、租约 |
| [`src/FileSync.Platform.Windows`](src/FileSync.Platform.Windows/README.md) | Windows 适配层：端点、能力探测、错误分类、凭据 |
| [`src/FileSync.Engine`](src/FileSync.Engine/README.md) | 同步引擎：扫描 → 判定 → 计划 → 执行 → 恢复 |
| [`src/FileSync.Host`](src/FileSync.Host/README.md) | 宿主与命令行、退出码契约 |
| [`src/FileSync.Ui`](src/FileSync.Ui/README.md) | 自绘桌面窗口骨架 |
| [`tests/FileSync.Tests`](tests/FileSync.Tests/README.md) | 测试与架构门禁 |
| [`tests/FileSync.CrashWorker`](tests/FileSync.CrashWorker/README.md) | 崩溃注入工作进程 |
| [`tools/FileSync.Experiments`](tools/FileSync.Experiments/README.md) | 实验与内存/租约验收工具 |
| [`tools/smb-lab`](tools/smb-lab/README.md) | 第二套 SMB 服务端实验环境（WSL + Samba） |

分层依赖（单向向下，由 `ArchitectureTests` 强制）：

```
Host ──► Engine ──► Core ──► Abstractions
  │        │  └──► Storage ──► Abstractions
  │        └─────► Platform.Windows ──► Abstractions
  └──────────────► 上述全部
Ui ──► Abstractions（只经 IPC 与 Host 对话）
```
