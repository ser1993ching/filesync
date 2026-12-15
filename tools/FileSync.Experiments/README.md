# FileSync.Experiments（实验与测量工具）

**定位**：技术验证与**测量**工具集。只做观测和取证，**不写任何生产同步状态**。用来回答那些单元测试答不了的问题：「真 NAS 上原子改名到底行不行」「10 万文件扫描占多少内存」「断电后能不能恢复」。

## 命令

| 命令 | 作用 |
|---|---|
| `endpoint` | 端点能力探测（本地盘或 UNC）：原子创建、同目录改名、稳定文件 ID、回收站、可靠租约、空目录回收、原子替换 |
| `smb-fault` | SMB 断线 / 重连 / 权限变化 / 凭据失效的现场取证 |
| `scan-memory` | 合成的十万级文件树上跑流式扫描，记录内存曲线 |
| `scan` | 用**产品扫描器**复测同一指标（避免「实验代码很好看、产品代码不好看」） |
| `memory-acceptance` / `memory-acceptance-worker` | 低内存验收：每个测量作业跑在**独立进程**里，父进程只造数据、派发、汇总六种内存口径 |
| `commit-recovery` / `commit-worker` | 提交协议崩溃注入与恢复 |
| `lease-file` / `lease-file-worker` | 租约真机验收：多独立进程同时抢首次租约、抢过期租约、检测锁持有区间是否重叠 |
| `lease-race` / `lease-worker` | 阶段 0 的租约并发探针（早期版本，保留作对照） |
| `journal` / `journal-crash-worker` | Journal 半写与崩溃恢复 |

## 技术原理（通俗版）

**为什么内存必须在独立进程里测**：如果测量跑在测试宿主里，测试框架本身就吃掉几十兆，数字没法归因到引擎。所以父进程只当调度器，引擎单独起进程，测出来就是这个引擎的真实开销。

**为什么用独立进程做并发验收**：线程级并发再密也可能被实现里的同步掩盖；独立进程才等价于「两台机器同时抢」。靠父子约定一个统一的启动时刻（预留启动窗口）对齐并发，而不是「谁的进程先起来谁先动手」。

**为什么实验要跑产品实现**：`lease-file` 用的是 `src/FileSync.Storage` 里的真租约实现，不是实验里另写一份。另写一份的结论对产品没有约束力。

## 用法

```bash
dotnet run --project tools/FileSync.Experiments -c Release -- <实验> [选项]

# 例：真机端点能力
dotnet run --project tools/FileSync.Experiments -c Release -- endpoint --unc-server 192.168.1.101 --unc-share filesync

# 例：真机租约验收（5 轮 × 10 进程）
dotnet run --project tools/FileSync.Experiments -c Release -- lease-file \
  --unc-server 192.168.1.101 --unc-share filesync --subdir night-lease --rounds 5 --clients 10
```

实验结论与原始数据落在 `docs/experiments/`，报告必须自带关键数字（临时数据集在收口时删除）。

## 依赖方向

```
FileSync.Experiments → FileSync.Abstractions, FileSync.Engine, FileSync.Platform.Windows, FileSync.Storage
```

## 约定

- 测量数据一律建在仓库根的 `work-*/` 下（已被 `.gitignore` 忽略），**任务收口即清**。
- 不通过改测量口径来「达标」；不达标就如实记差距。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| SMB | Server Message Block | 服务器消息块（Windows 文件共享协议） |
| UNC | Universal Naming Convention | 通用命名约定（`\\server\share`） |
| NAS | Network Attached Storage | 网络附加存储 |
| Journal | — | 追加式日志（本项目自研状态存储） |
| 内存六口径 | Managed Heap / Working Set / Private Bytes / Native Heap / Nonpaged Pool / GC 分配与暂停 | 托管堆 / 工作集 / 私有字节 / 原生堆 / 非分页池 / 垃圾回收分配与暂停 |
