# 实验结论：SMB（Server Message Block，服务器消息块，Windows 的文件共享协议） 断线、重连、权限变化与凭据失效

> 阶段 0 技术验证实验（实验五）。结论来自可复现的观察，不是假设。
> 规范来源：`docs/v3-NAS与本地文件系统适配层.md` §9 错误映射与重试、§3 远端错误处理。
> 本实验不改规范文档，只提供实现依据。

## 1. 目的

总览 §8 阶段 0 要求实测「SMB 断线/重连、权限变化、文件锁、重命名、Flush/替换语义」。
文件锁、重命名、Flush/替换语义已在实验四覆盖，本实验补齐断线、重连、权限变化与凭据失效。

要回答的问题是：**服务端故障在客户端到底表现为哪些 Win32（Windows 32-bit API，Windows 平台原生应用编程接口） 错误码**。
只有拿到真实错误码，才能定死「哪些错误可以重试、哪些错误必须暂停删除判定」。

## 2. 方法

- 端点：`\\172.22.255.186\filesync`（WSL（Windows Subsystem for Linux，适用于 Linux 的 Windows 子系统） 内的 Samba 4.15.13，见 `tools/smb-lab/`）。
- 故障注入方式：直接 `pkill -x smbd` / `chmod 0000` 共享目录 / `smbpasswd` 改密码，然后重启服务端。
- 驱动：`dotnet run --project tools/FileSync.Experiments -- smb-fault --unc-server <IP> --unc-share filesync`。
- 每次观测都记录**原始 Win32 错误码**，而不是异常类型或文案。
- 每个场景前先用真实读写确认端点处于可用状态，避免把"服务端没起来"误当成被测场景。

## 3. 观测结果

| 场景 | 操作 | 原始错误 | Win32 码 |
|---|---|---|---|
| 断线 | 在断线前已持有的句柄上继续写 | 出现了意外的网络错误 | **59**（`ERROR_UNEXP_NET_ERR`） |
| 断线 | 新建文件 | 找不到网络路径 | **53**（`ERROR_BAD_NETPATH`） |
| 断线 | 读取**断线前就存在**且未被本进程锁住的文件 | 找不到网络路径 | **53** |
| 重连 | 服务端重启后 TCP 445 可达 | — | 立即可达 |
| 重连 | 客户端真正恢复可用 | 需要 **58 次尝试 / 29.5 秒**，期间错误码始终为 53 | **53** |
| 权限变化 | `chmod 0000` 后新建文件 | Access to the path is denied | **5**（`ERROR_ACCESS_DENIED`） |
| 权限变化 | `chmod 0000` 后枚举目录 | Access to the path is denied | **5** |
| 权限变化 | 恢复 `chmod 0777` 后新建文件 | 成功（1 次尝试 / 0 秒） | — |
| 凭据失效 | 改密码后访问共享 | 用户名或密码不正确 | **1326**（`ERROR_LOGON_FAILURE`） |
| 凭据失效 | 恢复密码后访问共享 | 成功（1 次尝试 / 0 秒） | — |

**最关键的一条**：断线时读取一个**确实存在**的文件，报的是 53（找不到网络路径），**不是 2/3（文件/路径不存在）**。
这说明在 UNC（Universal Naming Convention，通用命名约定，即「服务器/共享」形式的网络路径） 上「找不到网络路径」与「找不到文件」在错误码上是可区分的，
但前者的字面含义与后者极易混淆 —— 实现绝不能把它归入 NotFound。

## 4. 落地决策

1. **`ERROR_BAD_NETPATH(53)` 必须映射为 `EndpointUnavailable`，不得映射为 `NotFound`。**
   判成 NotFound 会让远端被当成空目录，直接触发批量删除。
   已固化为 `src/FileSync.Platform.Windows/Endpoints/WindowsErrorClassifier.cs` 与
   `tests/FileSync.Tests/WindowsErrorClassifierTests.cs`。

2. **端点不可达期间必须暂停"依赖远端缺失"的判定与删除动作。**
   `EndpointException.IsAvailabilityLoss` 就是这条规则的开关（`EndpointUnavailable` / `Timeout`）。

3. **端口可达不等于端点可用。** 服务端重启后 TCP 445 立即可达，但客户端仍需约 30 秒才真正恢复。
   因此：恢复判定必须实际做一次读写；重试必须带指数退避 + 随机抖动 + 最大次数/时间预算；
   不得用"连得上端口"推断"同步可以继续"。

4. **恢复窗口内的错误码与"服务端彻底不可用"完全相同（都是 53）。**
   客户端无法区分"服务端正在重启"与"服务端不在了"，因此实现不得依据错误码推断恢复进度，只能靠重试与预算。

5. **断线期间的操作必须整批重做。** 客户端持有的句柄在断线后立即失效（写入报 59），
   任何"已经写到一半"的本地状态都不能作为继续的依据。

6. **权限变化表现为 `ERROR_ACCESS_DENIED(5)`，凭据失效表现为 `ERROR_LOGON_FAILURE(1326)`。**
   两者都归入 `AccessDenied`，按 NAS（Network Attached Storage，网络附加存储） 适配层 §9 **不得无限重试**。
   实测权限与凭据恢复后**立即可用**（1 次尝试 / 0 秒），说明这类失败不是"端点坏了"，
   重试预算可以很短，但也不应把用户的权限问题伪装成网络抖动反复重试。

7. **共享冲突仍然是可重试错误**（实验四的 32），与端点不可达（53/59）区分开：
   前者退避重试，后者暂停删除判定。

### 错误分类表（实现依据）

| Win32 | 含义 | `EndpointErrorKind` | 可重试 | 暂停删除判定 |
|---|---|---|---|---|
| 2 / 3 | 文件/路径不存在 | `NotFound` | 否 | 否 |
| 5 | 访问被拒 | `AccessDenied` | 否 | 否 |
| 1326 | 登录失败 | `AccessDenied` | 否 | 否 |
| 32 / 33 | 共享冲突 / 锁 | `SharingViolation` / `Locked` | 是 | 否 |
| 53 / 59 / 64 / 67 | 服务端不可达 | `EndpointUnavailable` | 是 | **是** |
| 121 / 10060 | 超时 | `Timeout` | 是 | **是** |
| 123 / 206 | 名称非法 / 超长 | `InvalidName` / `PathTooLong` | 否 | 否 |
| 112 | 磁盘满 | `OutOfSpace` | 否 | 否 |
| 其它 | 未识别 | `Unknown` | 否 | 否 |

未识别的错误码一律归入 `Unknown` 并按**不可重试**处理 —— 宁可停下让人看，也不要猜着重试。

## 5. 本阶段无法证明的事项

- **真实商用 NAS 的行为可能不同**：本实验只用 Samba，NAS 自带的 SMB 服务端可能给出不同的错误码。
  拿到设备后必须用同一套 `smb-fault` 重跑。
- **网络分区（丢包/半断）未测**：本实验是"服务端完全停止"，没有覆盖部分丢包、慢速响应、超时未断。
- **多客户端并发断线未测**：两个客户端同时持有句柄时的表现未覆盖（属阶段 2 租约与双客户端竞争）。
- **凭据保存在 Windows 凭据管理器时的失效行为**（过期、DPAPI 不可用）未测。
- 断线时**服务端侧**是否已落盘未验证。

## 6. 对阶段 1 的直接约束

- 端点层所有 I/O 异常必须经 `WindowsErrorClassifier` 转成 `EndpointException`，不得把异常直接往上抛。
- 扫描遇到 `IsAvailabilityLoss` 必须返回 `Incomplete Scan` / 端点级错误，**不得返回空目录冒充成功**。
- 重试策略实现必须落在 `EndpointException.IsRetryable` 上，不得在调用点另写一套。
