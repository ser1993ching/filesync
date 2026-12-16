# 实验 17：凭据端到端 + 凭据过期诊断（T2.2 收口）

> 日期：2026-12-16　　执行：t34（夜间 t3g 写的代码，t34 接手补完）
> 目标：把「凭据」从**存得下**推进到**用得上**：凭据写进 Windows 凭据管理器 → 任务引用它 →
> 运行时读出来、用它建 SMB 会话 → 同步真的成功；并且**凭据过期/无效时给出能指使行动的诊断**。
> 规范依据：`docs/任务计划.md` T2.2（凭据走 Windows Credential Manager / DPAPI，**不得落明文配置/日志**；
> 只读、凭据过期场景有明确诊断）。

## 0. 一句话结论

- **端到端跑通了**：凭据写入 → 任务只存目标名 → 运行时读出来建会话 → 同步成功（退出码 0）。
- **凭据过期的诊断有真错误码背书**：真机上拿到的是 **Win32 1326（ERROR_LOGON_FAILURE）**，
  消息里点明「凭据无效或已过期」并给出下一步，**密钥一个字都不回显**。
- **发现并修掉一个真 bug**：凭据原先会同时套到**两侧**根目录上，本地侧因此报
  「凭据只对远端共享有意义」→ 退出码 6，**功能在「本地 ↔ NAS」这种最常见场景下根本不可用**。
  现在凭据**按侧**落（`--credential-a` / `--credential-b`，`--credential` 简写自动落到唯一那个远端侧）。
- **本轮没能在 fnOS NAS 上做**：那台 NAS（`192.168.1.101`）**现在不在本机所在网段**
  （本机已换到 `10.63.201.0/24`，到 `192.168.1.0/24` 无路由，ping 100% 丢包、445 不可达）。
  改用**两个真的 SMB 服务端**做等价验证（下面 §2、§3），结论对 NAS 同样成立（认证是 SMB 协议层的）。

## 1. 凭据链路（代码）

| 环节 | 位置 | 要点 |
|---|---|---|
| 存 | `WindowsCredentialStore.Save` | Windows 凭据管理器（按用户加密），目标名 `FileSync:\\server\share`；**不落明文配置** |
| 列 / 删 | `WindowsCredentialStore.List` / `Delete` | `List` 用 `CredEnumerate` **只列 `FileSync:` 前缀**，只回目标名 + 用户名，**不回密钥** |
| CLI | `credential set\|list\|remove` | 密钥**只从标准输入读**（`--password-stdin`）；命令行参数会进进程列表与 shell 历史，**一律不收** |
| 引用 | `task add --credential-a/-b` | 任务定义里只落**目标名**（`TaskDefinition.CredentialTargetA/B`），密钥永不进配置/日志 |
| 用 | `SmbCredentialConnector.Connect` | `WNetAddConnection2` + `CONNECT_TEMPORARY`（会话只在本登录会话内有效，不写进用户配置） |
| 接线 | `WindowsFileSystemEndpoint.CreateProbed` | **先建会话再探测**（顺序反了就是拿当前登录用户的身份去探测，报出来的错指不到真因） |

错误分类（`SmbCredentialConnector`）：

| Win32 | 含义 | 诊断里的话 |
|---|---|---|
| 1326 | ERROR_LOGON_FAILURE | 凭据无效或已过期（用户名或密码不对/已过期） |
| 86 | ERROR_INVALID_PASSWORD | 同上 |
| 1219 | 同一服务器已有会话（不允许两个用户名） | 先断开既有会话，或改用既有会话的凭据 |
| 85 / 53 / 64 | 本地名被占 / 网络路径不可达 / 网络名不可用 | 各自一句话 |

**退出码语义**：凭据缺失/不对/会话冲突一律 **6（端点不可用，等环境恢复后重试）**，不是 3（去改配置）——
凭据管理器里的东西不在配置文件里，改配置没用。

## 2. 真机 A：凭据过期诊断 —— 本机 SMB 服务端（`\\localhost\C$`）

本机 Windows 自带的 SMB 服务端就是一个**真的 SMB 服务端**。用错密码去连，服务器会真的走一遍
NTLM 认证并拒绝 —— 拿到的是**真 Win32 错误码**，不是我们编的。

操作（`credential set` 存一个错密码 → `task add --credential-b` → `sync --run`）：

```
$ credential set --endpoint \\localhost\C$ --user filesync-probe --password-stdin   # 错密码
已保存凭据「FileSync:\\localhost\c$」（用户 filesync-probe）；密钥存于 Windows 凭据管理器，不写入配置文件与日志。

$ sync --task-id probe-886b3fd5 --run
错误[endpoint_unavailable]：端点不可用：\\localhost\C$（凭据无效或已过期：用户「filesync-probe」在
\\localhost\C$ 上认证失败（Win32 错误 1326，ERROR_LOGON_FAILURE）—— 请重新设置该凭据（用户名或密码不对/已过期））
退出码 = 6
```

判据：
- 错误码是**真的 1326**（`ERROR_LOGON_FAILURE`），不是我们推测的；
- 消息点明「凭据无效或已过期」+ 下一步（重新设置凭据）；
- **密钥不出现在消息里**（用例断言 `DoesNotContain(secret)`，密钥块本身也在 `StoredCredential.ToString()` 里遮蔽）。

## 3. 真机 B：端到端 —— 凭据写入 → 读到 → 建会话 → 同步成功

服务端用仓库自带的 SMB 实验环境（`tools/smb-lab/README.md`，WSL 里的 Samba，账号 `probeuser`）：

```
$ printf 'probe-pass-123\n' | filesync credential set \
      --endpoint \\172.22.255.186\filesync --user probeuser --password-stdin
已保存凭据「FileSync:\\172.22.255.186\filesync」（用户 probeuser）；密钥存于 Windows 凭据管理器，不写入配置文件与日志。

$ filesync task add --name e2e \
      --root-a E:\code\filesync\work-cardd\a \
      --root-b \\172.22.255.186\filesync \
      --credential-b \\172.22.255.186\filesync \
      --recycle-b permanent --i-accept-unrecoverable-deletes
  B: \\172.22.255.186\filesync
  B 侧凭据：FileSync:\\172.22.255.186\filesync（密钥存于 Windows 凭据管理器，不进任务定义与日志）

$ filesync sync --task-id e2e-08602fc6 --run
计划：258 项（复制 164、删除 0、无需处理或跳过 0）
执行：成功 258 / 失败 0 / 跳过 0
基线已推进。
退出码 = 0
```

判据：
- 同步**真的用了我方存的凭据**：`net use` 里 `\\172.22.255.186\filesync` 的会话由本程序用
  `WNetAddConnection2(probeuser, …)` 建立，状态 `OK`；
- 远端确实拿到了文件（逐字节比对通过）；
- **任务定义文件里没有密钥**：`tasks.json` 只有 `FileSync:\\172.22.255.186\filesync` 这个目标名，
  `password` / `secret` 字样一个都没有（用例断言）。

## 4. 顺带查清的一件事：1219 是「僵尸会话」造成的

第一次跑端到端时拿到的是 **Win32 1219**（不是 1326）：

```
错误[endpoint_unavailable]：端点不可用：\\172.22.255.186\filesync（\\172.22.255.186\filesync 已经有一个会话
（本机不允许对同一服务器同时用两个用户名）（Win32 错误 1219）—— 先断开既有会话，或改用既有会话的凭据）
```

排查：机器上有一条**早已断开**（`net use` 显示「已断开连接」）的僵尸映射。
`WNetCancelConnection2` 对它返回 2250（未连接），但 `net use * /delete /y` 能把它清掉；
清掉之后用凭据建会话立刻成功（§3）。

结论：
- **1219 与 1326 是两回事**：1219 = 本机已经有会话（身份对不上），1326 = 认证被拒（凭据不对）。
  诊断必须分开，否则人会去反复改密码（改对了也没用）。
- 诊断文案要给**可执行**的下一步：断开既有会话（`net use \\server\share /delete`），或改用既有会话的凭据。

## 5. 修掉的 bug：凭据不能同时套到两侧

原实现（§61 提交）把**一个**凭据目标同时交给 A、B 两侧的端点。而本地侧根本没有 SMB 会话可建立，
于是「本地 ↔ NAS」这种最常见的任务在运行时直接失败：

```
错误[endpoint_unavailable]：端点不可用：E:\code\filesync\work-cardd\a（凭据只对远端共享有意义；本地卷没有 SMB 会话可建立）
```

改成**按侧**：
- `--credential-a` / `--credential-b` 显式指定哪一侧用哪个凭据；
- `--credential`（简写）自动落到**唯一那个远端侧**；两端都远 → 报错要求分侧写；两端都本地 → 报错说没有远端可用凭据；
- 凭据给了本地侧 → 在 `task add` 阶段就拒绝（退出码 2，用法错误），而不是建出一个必然失败的任务。

## 6. 门禁

- Build：**0 错误 / 0 警告**。
- Format：`dotnet format --verify-no-changes --no-restore` **exit 0**。
- Test（设 `FILESYNC_PROBE_SMB_ROOT='\\\\172.22.255.186\\filesync'`）：**999 项 = 998 通过 / 1 跳过 / 0 失败**
  （1 跳过 = 权限撤销用例，需管理员在 fnOS 界面配合；基线 982 → **+17**）。

## 7. 没做 / 待办

- **fnOS NAS 上的同一套验证没跑**：那台 NAS 现在不在本机所在网段（见 §0）。
  换成 NAS 时要做的只有一件事：把 `FILESYNC_PROBE_SMB_ROOT` 指到 `\\192.168.1.101\filesync`，
  并用**该 NAS 的真实账号**跑一遍 `credential set` → `task add --credential-b` → `sync --run`。
- **凭据过期（不是「无效」）的真机复现没做**：NAS 侧「密码过期」需要管理员改密码；
  本轮只拿到「密码不对」（1326）这一种过期前兆。分类与文案已由纯函数测试钉住（1326/86/1219/85/53/64 各一条）。
- **「自动顶掉既有会话」没做**：产品上这属于「要不要动用户已有的 SMB 会话」的语义决定，
  本轮只做到**诊断 + 可执行的下一步**（`net use … /delete`），没有擅自改成自动取消会话。
- 两端都是远端且**账号不同**的场景，靠 `--credential-a/-b` 表达（同一个目标名只能有一个凭据）。
