# 方案 A 详案：把自动同步并进 `ipc serve`

> 状态：**方案待实施**，代码未动。
> 登记位置：`docs/待办清单.md` **#40**
> 依据实验：`docs/experiments/26-双进程并存与内存实测.md`
> 日期：2026-12-20

## 1. 问题陈述

用户问：「两个长驻进程（`ipc serve` / `monitor serve`）都能驱动同一个任务，是否是冗余？能否合并？」

**是冗余，且有治理缺口。**

### 1.1 冗余在哪

同步的核心代码只有一份（`SyncEngine.RunAsync`），两个进程重复的是**调度层**：

```
ipc serve      : 等管道命令 ──────────┐
                                      ├─→ SyncEngine.RunAsync  ← 同一个引擎
monitor serve  : 等文件变化/等 15 分钟 ┘
```

### 1.2 治理缺口（这才是「功能有问题」的实质）

| # | 缺口 | 证据 |
|---|---|---|
| 1 | **无互斥**：`lease` 默认 `false`，两进程可同时操作同一任务 | `TaskDefinition.Lease` 默认 false |
| 2 | **单实例承诺是假的**：`SingleInstanceGuard` 只被 `ipc serve` 占用 | `IpcCommand.cs:71`，全仓唯一调用点 |
| 3 | **多任务不可行**：`--task-id` 是单值，3 个任务要开 3 个 monitor = 7 个进程 | `MonitorCommand.cs:55` |

### 1.3 进程数账（§26 实测）

| 场景 | 进程数 | 工作集 |
|---|---|---|
| 1 个任务自动同步 | 3（1 ipc + 2 monitor） | 98 MB |
| 5 个任务自动同步 | 11 | ~290 MB |
| **合并后目标（5 个任务）** | **1** | **~80 MB** |

> ⚠️ `monitor serve` 会派生 worker 子进程，只看同名的父进程会严重低估（15 MB vs 实际 47.6 MB）。
> 以后测内存必须按 `CommandLine` 分类，不能按进程名数。

## 2. 现状事实（代码取证，改前必读）

| 事实 | 位置 | 含义 |
|---|---|---|
| `SingleInstanceGuard` 只被 `ipc serve` 占用 | `IpcCommand.cs:71` | 互斥承诺不覆盖 monitor |
| `monitor serve` 有自己的 `ServeSpec` | `MonitorCommand.cs:688` | 可开任意多个 |
| `--task-id` 单值 | `MonitorCommand.cs:55` | 一个 monitor 一个任务 |
| 两者都调 `SyncEngine.RunAsync` | `MonitorCommand.cs:408` / `SyncRunManager.cs` | 引擎只有一份 |
| `ipc serve` 已有 `Task.Run` 后台执行 + 运行记录 + 取消 | `SyncRunManager.cs:93,182,729` | 常驻轮次的地基已存在 |
| 脏标记按任务隔离 | `StateLayout.MonitorStatePath`（在 `DataRoot` 下） | 多任务共存无路径冲突 |
| `MonitorLoop` 只认一个 `HasChangeAsync` | `MonitorLoop.cs:291` | 每任务需一条独立循环 |

## 3. 目标形态

```
FileSync.exe（双击）
  └─ FileSync.Host.exe ipc serve --tray --auto-sync
       ├─ 管道监听（现有 20 个请求）
       ├─ 任务循环 × N（每个启用自动同步的任务一条）
       │    ├─ ChangeMonitor（FSW / SMB Change Notify）→ 置脏
       │    └─ MonitorLoop（1s 轮询脏标记 / 15min 周期轮）
       └─ 托盘图标
```

## 4. 开关设计：任务属性，不是进程参数

```csharp
// TaskDefinition 新增
/// <summary>是否加入常驻自动同步。默认 false —— 不改变现有行为的默认值。</summary>
public bool AutoSync { get; init; }

/// <summary>无变化时的周期轮间隔；null = 15 分钟（MonitorLoop 默认）。</summary>
public long? AutoSyncIntervalTicks { get; init; }
```

### 4.1 为什么是任务属性

进程参数（`ipc serve --auto-sync`）只能「全开或全不开」，而用户真实需求是「这个任务要自动、那个不要」。任务属性还能随 `tasks.json` 跨机器传递。

### 4.2 ★ 与 `--audit-interval` 的区别（必须写清，否则用户会踩）

| 字段 | 语义 | 默认 |
|---|---|---|
| `--audit-interval` | 多久强制一轮**全量对账** | 关闭 |
| `AutoSync` | 要不要加入**常驻实时**同步 | 建议关闭 |

**不得复用同一个字段**——否则用户开审计就意外开启了常驻同步。

### 4.3 CLI 与 JSON

- `task add --auto-sync [--auto-sync-interval 15m]`
- `status --json` 新增 `autoSync` / `autoSyncInterval`（**只加不改**，与 §108 `effectiveStateRoots` 同一约束）

## 5. ★ 最大风险：任务级串行化

`ipc serve` 里合并后会有**两条**能跑同步的路：

| 路径 | 入口 | 现状 |
|---|---|---|
| 手动（UI） | `StartSync` → `RunExecuteAsync` | 验证指纹后执行 |
| 自动（新增） | `MonitorLoop.RoundRunner` | 待实现 |

同一任务两条路并发 = #39 那类问题的温床。**必须显式串行**。

### 5.1 设计

```csharp
// 进程内任务门闩
ConcurrentDictionary<string, SemaphoreSlim> _taskGates

// 手动同步
await gate.WaitAsync();
try { ... } finally { gate.Release(); }

// 自动轮次
gate.Wait(TimeSpan.Zero) ? 跑 : 跳过本轮
```

### 5.2 为什么自动轮次「抢不到就跳过」而非排队

自动轮次的语义是「有变化就对齐」。排队会堆出一堆过时轮次；下一轮周期轮会兜底，**不丢正确性**。

### 5.3 为什么不直接用 `lease.json`

租约是**跨进程/跨机器**的（要求端点 `ReliableLease`），而这里是**同一进程内**的两个代码路径。用 `lease` 会额外要求 NAS 能力、增加心跳开销。

**两层都要**：进程内用 `SemaphoreSlim`，跨进程仍靠 `lease`。

### 5.4 ★ 必须拒绝的诱惑

**不要用「取消上一轮」做去重。** 取消中途的同步会留下半个操作，违反「不产生不可恢复状态」的硬约束。

## 6. 实施拆分（按依赖顺序，每步可独立验收）

| 步 | 内容 | 依赖 | 风险 |
|---|---|---|---|
| **0** | 先修 **#39**（KeepBoth 报账缺陷） | 无 | 低（但必须在合并前：自动频率变高会放大它） |
| **1** | `TaskDefinition` 加 `AutoSync` / `AutoSyncIntervalTicks` + JSON schema + `task add` 参数 + `status --json` 新字段 | 无 | 低（纯新增） |
| **2** | 任务级 `SemaphoreSlim` 串行化，**先把手动路径包上**，写并发测试 | 1 | 中（确保不阻塞只读请求） |
| **3** | 把「单任务一条 `ChangeMonitor` + `MonitorLoop`」抽成 `TaskSyncLoop` 类（搬 `MonitorCommand` 的组装代码） | 2 | 中（`MonitorCommand` 前台形态也要复用它） |
| **4** | `ipc serve --auto-sync`：开机对 `AutoSync == true` 的任务各起一条循环，退出时全部停止 | 3 | **高**（生命周期 / 异常隔离） |
| **5** | UI 配置页加「自动同步」勾选 + 间隔字段 | 1 | 中（字段索引表要同步更新） |
| **6** | `monitor serve` 保留为**排障形态**，帮助文本标「日常不需要」 | 4 | 低 |
| **7** | 文档：使用手册补 `auto-sync`、已知限制更新「常驻形态」 | 6 | 低（`docs/` 只读，需授权） |

### 6.1 第 4 步的异常隔离硬要求

**一条任务的循环抛异常，不得拖垮整个 Host**：

- 每条循环包 `try/catch(Exception)`，只记日志 + 标记该任务「循环已停」；
- 不重试无限次：连续失败 N 次后停该任务，在 `status` 里显式报「自动同步已停，原因 …」
  —— **静默停掉比报错更坑**；
- 端点不可达（`EndpointUnavailable`）**不算失败**，走 `MonitorLoop` 自带退避等恢复；
- Host 关闭时所有循环**优雅停**（等当前轮跑完再退，不半截杀）。

## 7. 验收标准

| # | 断言 | 证据 |
|---|---|---|
| 1 | 单任务自动同步：改文件后 ≤ 5s 到达对侧 | 沿用 §26 实测方法 |
| 2 | 5 个任务同时自动同步：**只有 1 个** Host 进程 | `Get-CimInstance Win32_Process` 按 CommandLine 分类 |
| 3 | 5 个任务内存 < 150 MB（对比现状 290 MB） | 同上 |
| 4 | 手动同步与自动轮次并发：无重复拷贝、无多余冲突副本 | 刷文件 + 连续 `sync --run` |
| 5 | `AutoSync == false` 的任务行为**逐字节不变** | 旧测试全绿 |
| 6 | 一条任务循环抛异常，其它任务继续跑 | 测试侧注入（装饰器，**不在生产代码加钩子**） |
| 7 | `status --json` 只多字段，旧字段一个不改 | 对比改前改后 JSON |

## 8. 不做 / 明确保留

- **不删 `monitor serve`**：§25/§26 实验靠它；排障需要「只盯一个任务、日志打终端」；
  `autostart` 脚本可能已引用。改为标注「日常不需要」。
- **不改 `lease` 默认值**：它解决跨机多客户端，与本次无关。
- **不承诺秒级**：`docs/监控设计.md` 第 7 条禁止这类承诺；真 NAS 实测端点发现延迟 ~64s（#34）。
- **不碰 `SyncEngine`**：合并只动调度层，引擎一行不改——这是控住风险的关键。

## 9. 实施前必须拍板的事项

| # | 问题 | 建议 | 影响 |
|---|---|---|---|
| 1 | 自动同步默认开还是关？ | **默认关**（不改变现有行为，符合保守基线） | 默认关意味着「升级后仍然不会自动同步」 |
| 2 | 老 `tasks.json` 无此字段，默认 `false` 是否合理？ | 是 | 同上 |
| 3 | UI 改了但 Host 没重启：实时生效还是提示重启？ | **先提示重启**，实时生效列为后续 | 减少一次改动面 |
| 4 | 与 #39 的先后？ | **#39 先修** | 若先合并，需接受冲突场景报账不准 |
| 5 | 新建任务向导里是否默认勾上自动同步？ | 需产品定 | 影响「双击图标后是否真的会自动同步」的直觉 |

## 10. 为什么不能简单地「把代码复制过去」

`MonitorCommand.RunServeAsync` 里有大量单任务假设：

- 单一 `task` 变量贯穿全程；
- 单一 `workspace`（任务工作区）；
- 单一 `lease` 决定；
- `ChangeMonitor` 的 `sources` 列表按「a 侧 / b 侧」构造，不含任务维度。

直接复制会得到「一个进程里跑 N 份同样的单任务代码」——进程数解决了，但：

- 每份都各自 `SingleInstanceGuard` 语义缺失；
- 每份都独立装配端点，重复做能力探测；
- 无法统一做异常隔离与优雅停机。

所以第 3 步「抽 `TaskSyncLoop`」是承重墙，不能跳过。

## 11. 与其它待办的关系

| 待办 | 关系 |
|---|---|
| **#39** KeepBoth 报账缺陷 | **前置**：自动同步频率变高会放大它 |
| #32 状态目录上限是代码常量 | 自动同步频率变高后，状态目录增长更快，建议一并处理 |
| #33 监控变化提示在高并发下会丢 | 合并后同进程内多任务共享线程池，需重新评估该 flake |
| #34 端点 IO 无超时 | 合并后一轮卡住会占住该任务的循环，需确认退避机制覆盖 |
