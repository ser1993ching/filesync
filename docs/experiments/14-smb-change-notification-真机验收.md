# 实验：SMB Change Notification 真机验收（T3.3）

> 目的：回答「远端（NAS/UNC）目录的变化能不能以**提示**的形式进入监控层」，
> 并把实现里最容易踩空的几处（OVERLAPPED 布局、一次性 API、启动竞态、提示消费口径）用**真机观察**钉死。
> 规范依据：`docs/监控设计.md` 第 1/3/4 条（通知只是 Dirty 提示，不是权威变化事实；
> NAS/SMB 不假设存在可靠持久变化日志，必须周期对账）；
> `docs/v3-NAS与本地文件系统适配层.md` §7（SMB Change Notification/FSW 只是提示，断线、缓冲溢出、
> NAS 实现差异可能丢事件）。任务卡：`docs/任务计划.md` T3.3。
> 本文件**不改任何规范语义**，只记录观察、命令与结论。
> 编号说明：本文件占用 `14-`（紧接既有实验 13）；后续 NAS 验收矩阵（T2.7）请改用 `15-nas-field-*.md`。

## 1. 环境

| 项 | 值 |
|---|---|
| 时间 | 2026-12-15 |
| 客户端 | Windows 11 家庭中文版 `10.0.26300`，AMD64，.NET 11 SDK（`global.json` 钉 11.0.101） |
| 客户端地址 | `192.168.1.2`（WLAN）/ `172.22.240.1`（WSL 虚拟网卡，未参与本实验） |
| NAS | **飞牛 fnOS**（Web 管理界面 `http://192.168.1.101:5666/`，`<title>飞牛 fnOS</title>`，nginx + SPA） |
| NAS 地址 | `192.168.1.101`，MAC `00-e0-4c-93-f4-1e`（ARP 静态项） |
| 固件版本 | **未取得** —— Web UI 需登录，`/api/v1/system/*` 未登录时返回 SPA 兜底页；需要管理账号才能读（T2.7 补） |
| SMB 版本 | **SMB 3.0.2**（协议层实测，见 §3.6） |
| 共享根 | `\\192.168.1.101\filesync` |
| 挂载方式 | **UNC**（`\\server\share`）；映射盘未用（`net use` 现有条目是 WSL 的 `\\172.22.255.186\filesync`，与本实验无关） |
| 认证 | 客户端当前登录用户凭据（未显式 `net use`，未配置凭据管理器条目） |
| 权限 | 普通用户会话（**非管理员**）：`Get-SmbConnection` 返回「拒绝访问」，故 SMB 方言只能从协议层问 |
| 工具 | 临时单文件探针（`work-t3.3-probe/`，.NET 11），跑完即删，未入库 |

## 2. 结论速览

| 问题 | 答案 | 证据 |
|---|---|---|
| NAS 支持变化通知吗？ | **支持** | 增/改/删/改名全部送达（§3.1） |
| 通知覆盖子目录吗？ | **支持递归** | 子目录里的变化以「相对被监视根」的路径送达（§3.2） |
| 一批通知里的多条提示会丢吗？ | **不会** | 30 次改名 → 90 条提示，0 丢弃（§3.3） |
| 提示能当真吗？ | **不能** | `IsReliable=false`；只有 Overflow / SourceLost 才要求对账（§4） |
| SMB 版本？ | **3.0.2** | SMB2 NEGOTIATE 应答（§3.6） |

## 3. 实测矩阵

### 3.1 通知能不能到（增 / 改 / 删 / 改名）

在共享里自建子目录 `filesync-cn-<guid>`，用 `ReadDirectoryChangesW`（`FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED`）
监视它，然后做动作，看内核送来什么：

| 动作 | 内核通知（实测原文） | 映射后的提示 |
|---|---|---|
| 新建文件 `hello.txt` | `ADDED:hello.txt` + 后续 `MODIFIED` | `Created` |
| 修改文件 | `MODIFIED:edit.txt` | `Changed` |
| 删除文件 | `REMOVED:gone.txt` | `Deleted` |
| 改名 `old.txt → new.txt` | `RENAMED_OLD:old.txt, RENAMED_NEW:new.txt, MODIFIED:new.txt` | `Deleted(old.txt)` + `Renamed(new.txt)` + `Changed(new.txt)` |
| 新建子目录 | `ADDED:sub` + `MODIFIED:sub` | `Created` |

- 改名重复 8 次、删除重复 5 次，**每次模式完全一致**（不是偶然）。
- 映射口径与本地 FSW 源（T3.1）**刻意对齐**：改名 = 「旧名消失（Deleted）」+「新名出现（Renamed）」。
  只报一半的话，上层会把改名当成「一个文件没了」。

### 3.2 递归（`bWatchSubtree`）

服务端支持递归通知，且路径是**相对被监视根**的：

| 监视根 | 变化发生处 | 收到的通知 |
|---|---|---|
| 共享根 `\\192.168.1.101\filesync` | `<work>/deep/a.txt` | `ADDED:cn-probe4-xxxx\deep\a.txt` |
| 共享根下的子目录 `<work>` | `<work>/deep/b.txt` | `ADDED:deep\b.txt` |
| 共享根下的子目录 `<work>` | `<work>/c.txt` | `ADDED:c.txt, MODIFIED:c.txt` |

**注意**：文档写的是「`bWatchSubtree` 对远端目录并非所有服务端都支持」。
本机实测这台 NAS **支持**；但这是**服务端行为，不是协议保证**，所以实现上仍然保留降级路径（§4.4）。

### 3.3 提示会不会丢（压力测试）

用**真正的实现类** `SmbChangeNotificationSource`（不是探针的简化版）连续改名 30 次，
把所有提示收上来核对：

| 轮次 | Renamed | Deleted | Created | Changed | 合计 | 队列丢弃 | SourceLost | Overflow |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 1（20 次改名） | 20 | 20 | 20 | 60 | 120 | 0 | 0 | 0 |
| 2（30 次改名） | 30 | 30 | 30 | 90 | 180 | 0 | 0 | 0 |
| 3（30 次改名） | 30 | 30 | 30 | 90 | 180 | 0 | 0 | 0 |
| 4（30 次改名） | 30 | 30 | 30 | 90 | 180 | 0 | 0 | 0 |

结论：**一批通知里的多条提示不会丢**（含 RENAMED_OLD / RENAMED_NEW 这种成对的）。

### 3.4 源失效（SourceLost）

指向一个**不存在的共享**（`\\192.168.1.101\filesync-no-such-share-<guid>`）：
打开目录必然失败 → 源整条失效 → 产出 `SourceLost` 提示（`RequiresReconcile = true`），
随后按退避重连。实测：打开失败在数百毫秒内返回（服务端回「共享不存在」，不是超时）。

### 3.5 缓冲区溢出（Overflow）

内核通知缓冲溢出（`ERROR_NOTIFY_ENUM_DIR`，234）时，`ReadDirectoryChangesW` 调用失败。
本机缓冲 64 KB，实测**没有触发**（通知量太小）。该路径无法在这台 NAS 上自然复现，
故 Overflow 语义由**单测**（队列容量 1 + 8 个事件）覆盖，不假装有真机证据。

### 3.6 SMB 方言与服务端能力（协议层实测）

Windows 的 `Get-SmbConnection` / `Get-SmbMapping` 需要管理员，本会话不是管理员，
所以直接对 445 端口发 SMB2 NEGOTIATE，从应答里读方言与服务端能力位：

| 项 | 实测值 |
|---|---|
| 协商方言 | `0x0302` = **SMB 3.0.2** |
| SecurityMode | `0x0001` = **SIGNING_ENABLED（服务端支持签名）** |
| 服务端能力位 | `0x2D73616E` |
| 能力位解读 | Leasing=True、LargeMtu=True、**MultiChannel=True**、**DirectoryLeasing=True**、**Encryption=True**、DFS=False、PersistentHandles=False |
| MaxTransact | 30585 |

对实现的含义：
- **Directory Leasing** 说明服务端支持目录级 oplock/租约 —— 与 T2.4「服务端不支持可靠锁 → 强制单客户端」的
  判定口径一致（本机探测到 `ReliableLease` 能力，但那是**客户端侧** `CREATE_NEW` 的原子性，不等于服务端分布式锁）。
- 服务端**支持签名**（SecurityMode=0x0001 = SIGNING_ENABLED；注意这不是 SIGNING_REQUIRED=0x0002，
  即「支持但未强制」）→ 凭据/签名路径（T2.2 Card D）不能假设签名是可选的开关，
  但也不能报成「服务端强制签名」。

## 4. 实现与接线（结论落点）

### 4.1 能力位：置位只代表「能拿到提示」

`EndpointCapabilityProbe` 新增探测项「变化通知（SMB Change Notification / 目录通知）」：
**真的挂上监视 → 真的改一个文件 → 看通知能不能到**（本目录一条 + 子目录一条）。
只有本目录那条到了才置 `EndpointCapabilities.ChangeNotification`；两条都到才算递归可用，
证据文字里写清楚覆盖范围。

本机实测（NAS）：

```
| 变化通知（SMB Change Notification / 目录通知） | 支持 |
  本目录变化通知=收到，子目录变化通知=收到（共收到 4 条通知，探测根 \\192.168.1.101\filesync） |
```

`CapabilityPolicy.TrustChangeNotifications` 的既有分支（冻结契约，未改）：
有该能力 → `Allowed`（**仍然只是提示**）；没有 → `Degraded` =「只能靠周期对账触发扫描（功能等价，只是更慢）」。

### 4.2 事件源：Overflow ≠ SourceLost

契约（`src/FileSync.Abstractions/Changes/IChangeSource.cs`，冻结于 2e478f9）把两者分得很清楚，实现照办：

| 情况 | 提示 | `RequiresReconcile` | 处置 |
|---|---|---|---|
| 内核通知缓冲溢出（234） | `Overflow` | true | 重新武装，继续听 |
| 提示队列满（有界） | `Overflow` | true | 由 `ChangeHintQueue` 产出 |
| 目录打不开 / 监视中断 | `SourceLost` | true | 退避重连（5s → 60s 封顶） |
| 重连成功 | `Overflow` | true | 含义：「断线期间可能漏了提示」 |

**不许把 SourceLost 报成 Overflow**：后者是「还在监听、只是偶尔丢一点」，
前者是「整条源没了」。报错的后果是「我们还在监听，只是偶尔丢点」的错觉。

### 4.3 映射口径与「提示不是事实」

- 改名 → `Deleted(旧名)` + `Renamed(新名)`（与 FSW 源同口径）。
- `IsReliable` 恒为 `false`：服务端可能不投递、可能合并、可能丢。
- 监控层**不产生删除结论**：`Deleted` 提示的 `RequiresReconcile` 为 false ——
  「某个文件没了」只能由完整扫描得出。`Overflow` / `SourceLost` 才要求对账。
- 置脏由 `ChangeMonitor` 统一做（合并写入），置脏 → 下一轮强制全量扫描。

### 4.4 降级路径（服务端不支持递归 / 拿不到通知时）

| 情况 | 行为 | 功能性 |
|---|---|---|
| 服务端不支持 `bWatchSubtree`（武装返回 `ERROR_INVALID_PARAMETER` 87） | 自动降级为只监视本目录，`IsRecursiveDegraded = true` | 子目录的变化靠周期对账兜底 |
| 端点探测定不到变化通知 | `MonitorCommand` **不装**事件源，明确写「该侧靠周期对账覆盖」 | 功能等价，只是更慢 |
| 远端断开 | `SourceLost` → 置脏 → 强制全量；监控循环按退避重试 | 不产生伪删除（既有防线） |

### 4.5 接线

- `MonitorCommand`：本地卷继续装 FSW（T3.1）；远端且能力成立时装 `SmbChangeNotificationSource`，
  并在 notes 里写明「**仅提示，不可靠**（服务端可能不投递、可能丢）；一致性仍靠周期对账」。
- 真机用例（`HostCliMonitorSmbSourceTests`）断言：`sources` 里 A 侧 `kind=fsw`、B 侧 `kind=smbcn`，
  两侧 `reliable=false`，notes 含「仅提示」。

## 5. 踩过的坑（这一节是本实验最值钱的部分）

### 坑 1：OVERLAPPED 布局写错 → 「调用成功但事件永远不响」

`OVERLAPPED` 中间那个成员是**联合体**（`DWORD Offset` + `DWORD OffsetHigh`，共 8 字节）。
按「三个独立成员」写会让 `hEvent` 落到错误偏移，于是：

- `ReadDirectoryChangesW` **返回成功**（看起来一切正常）；
- 事件**永远不置位** → 通知一条都收不到。

**判据**：如果**本地目录**也收不到通知，那就不可能是 NAS 的锅 —— 先怀疑自己。

### 坑 2：没跑本地对照组，差点把结论写反

第一版探针的结论是「`bWatchSubtree` 在远端不递归」。加上**本地对照组**之后发现：
对照组（本地目录）也超时 —— 探针本身就是坏的（坑 1 + 坑 3）。
修正后真相反过来：**这台 NAS 支持递归**。

> **方法论**：任何「某台机器不支持 X」的结论，都必须先有一个「在已知支持 X 的机器上也失败」的对照组，
> 否则你测到的可能是自己的 bug。

### 坑 3：`ReadDirectoryChangesW` 是一次性的

收到一批通知后必须**重新武装**才能收到下一批。忘记重新武装 = 静默丢事件，
而且症状是「第一条之后就没动静了」，非常像「服务端只发第一条」。

### 坑 4：不能用 `GetLastError` 判断是否挂起

实测 .NET 下 `Marshal.GetLastWin32Error()` 在异步 `ReadDirectoryChangesW` 之后返回的是 **0**，
**不是** `ERROR_IO_PENDING`（997）。按 `!= ERROR_IO_PENDING` 分支处理会走进「同步完成」分支，
表现为**一条通知都收不到**。

可靠做法：直接问内核「结果好了没」——
`GetOverlappedResult(..., wait: false)`；返回 `ERROR_IO_INCOMPLETE`（996）才去等事件；
拿到事件后**先取结果再复位事件**（顺序反了会让等待中的线程永远醒不过来）。

### 坑 5：启动竞态 —— `StartAsync` 返回时监视还没挂上

第一版 `StartAsync` 只是起线程就返回，调用方紧接着改的那个文件**必然**被漏掉。
这不是概率问题，是必然。

修法：监视挂上（或已确定失败）之后才让 `StartAsync` 返回。
副作用很值：真机用例从 34 s（多处等到超时）降到 1 s。

### 坑 6：消费侧「等到匹配为止就丢掉其余」

提示是**流**。测试里写成「循环消费，匹配到就 return」时，
同一批里的其它提示（RENAMED_NEW）会被**消费掉但丢弃** → 偶发红。

真机压力测试证明实现本身不丢（§3.3），问题在消费方式。
现在测试改成「收齐一批再断言」，并把这条纪律写进注释。

### 坑 7：仓库基线本身有偶发红测试（与本刀无关）

复跑对比（同一台机器、同一 NAS、同一命令）：

| 树 | 第 1 轮 | 第 2 轮 | 第 3 轮 |
|---|---|---|---|
| 基线 `5bc1723`（无本刀改动） | `ChangeMonitorTests.溢出提示单独计数…` 红 | `MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立…` 红 | 全绿 925/925 |
| 本刀 | `MemoryAcceptanceToolTests.…` 红 | 全绿 947/947 | `MemoryAcceptanceToolTests.…` 红 |

即：**基线 3 轮里有 2 轮各红一个不同的测试**，本刀没有让偶发红变多，
但也没有把它修掉（那是另一张卡的事，本刀不碰既有断言）。

## 6. 复现命令

```bash
# 1) 能力探测（含变化通知项）
dotnet run --project tools/FileSync.Experiments -c Release -- endpoint \
  --unc-server 192.168.1.101 --unc-share filesync

# 2) 真机用例（提示到达 / 置脏 / 溢出 / 源失效 / 接线）
export FILESYNC_PROBE_SMB_ROOT='\\\\192.168.1.101\\filesync'   # Git Bash 里必须四个反斜杠
dotnet test FileSync.sln --filter 'FullyQualifiedName~SmbChangeNotification'

# 3) 解析器单测（不依赖 NAS）
dotnet test FileSync.sln --filter 'FullyQualifiedName~SmbChangeNotificationParserTests'

# 4) SMB 方言（协议层，绕开需要管理员的 Get-SmbConnection）
#    向 192.168.1.101:445 发 SMB2 NEGOTIATE，读应答里的 DialectRevision 与 Capabilities
```

## 7. 本刀没做 / 待办

- **固件版本没取到**（Web UI 需登录）→ T2.7 补，报告里必须写型号/固件。
- **跨客户端的通知未验证**：本实验的「另一端」是同一台机器的另一个进程。
  服务端通知是**服务端生成**的（改的是服务端上的文件），但「另一台 PC 改 NAS 文件也会通知」这件事
  严格说还没有跨机证据（T2.5 的多机矩阵可顺带覆盖）。
- **缓冲区溢出（234）没有真机复现**（64 KB 缓冲 + 少量通知打不满）→ 只有单测证据。
- **断线恢复的时序**（断连时的真实 Win32 错误码、恢复耗时、「错误码先变、数据后回来」）
  属于 Card C（X2 断联标定），本刀只覆盖了「源失效」这一侧。
- **映射盘（`net use Z:`）下的提示到达未单独验收**：能力档案那一层已经验了 ——
  `MappedDriveEquivalenceTests.映射盘与UNC_能力档案一致` 断言两侧 `Capabilities` **逐位相等**，
  而 UNC 侧本刀新得了 `ChangeNotification`，所以映射盘侧同样有该能力位（本轮全绿）；
  但「在映射盘路径下真的收到一条通知」没有单独跑一遍。
- 没有改 `docs/` 下的任何规范正文，也没有动 `src/FileSync.Abstractions/**`（契约面冻结于 2e478f9）。
