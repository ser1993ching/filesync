# 实验十一：SMB 端点的异常诊断矩阵（T2.2）

> 时间：2026-12-13 夜（执行者 t37，监督者 t34）。
> 目的：把「配置看起来对、实际不可用」的三类远端故障的**原始 Win32 错误码**与
> **CLI 退出码**固定成一张可复核的表，并让提示文案能区分「环境问题」与「配置写错」。
> 机器：Windows 10.0.26300 x64 / .NET 11.0.1；NAS：`\\192.168.1.101\filesync`
> （服务端实现**未取得**：能力探测没有暴露软件/版本，本表只记录客户端观测到的 Win32 码，
> 不对服务端实现作任何推断）；本机为普通用户（非管理员）。

## 1. 结论速览

| 场景 | 路径 | 原始 Win32 码 | CLI 退出码 | 提示要点 |
|---|---|---|---|---|
| 共享可达、目录存在 | `\\192.168.1.101\filesync\night-t37-x` | —（成功） | 0 | — |
| 共享不存在 | `\\192.168.1.101\nosuchshare` | **67** ERROR_BAD_NET_NAME | 6 | 共享或主机不可达 |
| 主机不存在 | `\\nosuchhost.invalid\filesync` | **53** ERROR_BAD_NETPATH | 6 | 共享或主机不可达 |
| 共享可达、目录不存在 | `\\192.168.1.101\filesync\night-t37-missing` | **3** ERROR_PATH_NOT_FOUND | 6 | 路径不存在（共享可达，但该目录没有建） |
| 同步 root 指向文件 | `\\…\night-t37-x\a.txt` | **50** ERROR_NOT_SUPPORTED | 6 | 路径不是目录，请修正配置 |
| 端点不可写（本地 NTFS 拒绝写） | `E:\…\local-ro` | **5** ERROR_ACCESS_DENIED | 6 | 目录不可写或权限不足 |

判定原则：**只要是端点层面的失败，一律退出码 6（端点或环境不可用）**，不报 3；
但提示必须把「不可写/权限不足」「共享或主机不可达」「路径不存在」「不是目录」分开说，
并带上原始 Win32 错误码（现场排障的第一手证据）。

## 1.1 监督者独立复测（未复用执行者的脚本）

t34 在真 NAS 上另起任务独立复跑，结论与上表一致（原文照录）：

```
92.168.1.101
osuchshare     → exit=6；Win32 67（ERROR_BAD_NET_NAME）；「共享或主机不可达」
\nosuchhost.invalidilesync  → exit=6；Win32 53（ERROR_BAD_NETPATH）；「共享或主机不可达」
\192.168.1.101ilesync
ight-does-not-exist
                                → exit=6；Win32 3（ERROR_PATH_NOT_FOUND）；「路径不存在（共享可达，但该目录没有建）」
                                  跑完后共享内**没有**出现该目录（探测层不再替用户建目录）
```

## 2. 实测过程与原始输出

### 2.1 共享不存在（S2）

```
[task add] exit=0
[sync --run] exit=6
错误[endpoint_unavailable]：端点不可用：\\192.168.1.101\nosuchshare
  （共享或主机不可达（共享名/主机名不对、NAS 掉线或凭据失效）；
    Win32 错误 67（ERROR_BAD_NET_NAME）；原始信息：找不到网络名。 : '\\192.168.1.101\nosuchshare'.）
```

### 2.2 主机不存在（S4）

```
[sync --run] exit=6
错误[endpoint_unavailable]：端点不可用：\\nosuchhost.invalid\filesync
  （共享或主机不可达（共享名/主机名不对、NAS 掉线或凭据失效）；
    Win32 错误 53（ERROR_BAD_NETPATH）；原始信息：找不到网络路径。 : '\\nosuchhost.invalid\filesync'.）
```

### 2.3 共享可达、目录不存在（S3）——修复前后对照

修复前（探测层直接 `Directory.CreateDirectory(probeRoot)`）：

```
[sync --run] exit=0
计划：1 项（复制 1、删除 0、无需处理或跳过 0）
执行：成功 1 / 失败 0 / 跳过 0
基线已推进。
# 跑完之后：\\192.168.1.101\filesync\night-t37-missing 被**悄悄建出来**了
```

也就是说：路径写错 → 在 NAS 上建出一个谁也没打算用的目录 → 把文件复制进去 → **退出码 0**。
用户看到的现象是「同步成功了」，而真正的目标目录一个文件都没收到。

修复后（探测层先确认端点存在）：

```
# root-b = \\192.168.1.101\filesync\night-t37-missing-003214  (exists before run = False)
[sync --run] exit=6
错误[endpoint_unavailable]：端点不可用：\\192.168.1.101\filesync\night-t37-missing-003214
  （路径不存在（共享可达，但该目录没有建；请先创建该目录或修正配置）；
    Win32 错误 3（ERROR_PATH_NOT_FOUND）；原始信息：Could not find a part of the path '…'.）
# 目录在跑完之后是否被偷偷建出来: False
```

### 2.4 端点不可写（S6，本地 NTFS）

NAS 侧**造不出**只读目录（见 §3），因此「不可写」用本地 NTFS 的真实 ACL 拒绝来复现
（`icacls <dir> /deny <user>:(W)`，不提权、非管理员即可）：

```
[task add] exit=0                      # task add 只管配置，不碰端点（有意为之）
[sync --run] exit=6
错误[endpoint_unavailable]：端点不可用：E:\code\filesync\work-night-t37\local-ro
  （目录不可写或权限不足（凭据/ACL 问题，不是配置写错）；
    Win32 错误 5（ERROR_ACCESS_DENIED）；原始信息：Access to the path '…' is denied.）
```

### 2.5 同步 root 指向文件（S5）

```
[sync --run] exit=6
错误[endpoint_unavailable]：端点不可用：\\…\a.txt
  （路径不是目录（同步 root 必须是一个目录，请修正配置）；
    Win32 错误 50（ERROR_NOT_SUPPORTED）；原始信息：不支持该请求。 : '…'.）
```

## 3. 为什么 NAS 侧造不出「不可写目录」（如实记录）

`icacls` 对这台 NAS 的共享**能改成功、但完全不起作用**：

```
=== icacls /inheritance:r /grant:r Everyone:(RX) ===
processed file: \\192.168.1.101\filesync\night-t37-ro
Successfully processed 1 files; Failed processing 0 files

=== 改完之后写文件 ===
WRITE SUCCEEDED (still writable)
```

`icacls /deny Everyone:(WD)` 同样「成功」，写文件照样成功。
原因：该 NAS 用 POSIX 权限做访问控制（ACL 里 `S-1-22-2-1001` 就是 Unix 的 other 组），
服务端不按 Windows ACL 判定（很可能是没启用 ACL 映射，具体原因未取得服务端配置，**不作断言**）。
因此「NAS 侧不可写」在本机权限下造不出来，改用本地 NTFS 的真实 ACL 覆盖同一分支（见 §1 末行）。
本机又拿不到 NAS 的 shell（无 SSH/面板），因此「对当前进程不可写的 NAS 目录」无法构造。
「不可写」这一条因此改用本地 NTFS 的真实 ACL 复现（§2.4）——
判定逻辑在平台层是同一条代码路径（SMB 与本地都走 `EndpointCapabilityProbe`）。

## 4. 修复前后的退出码对照（同一批场景）

| 场景 | 修复前 | 修复后 |
|---|---|---|
| 共享不存在 | 6（提示只有英文原话，无 Win32 码） | 6 + 「共享或主机不可达」+ Win32 67 |
| 主机不存在 | 6（同上） | 6 + 「共享或主机不可达」+ Win32 53 |
| 共享可达、目录不存在 | **0**（并偷偷建目录） | **6** + 「路径不存在」+ Win32 3，且**不建目录** |
| 同步 root 指向文件 | 6（提示「端点不可用」，看不出是配置错） | 6 + 「路径不是目录，请修正配置」+ Win32 50 |
| 端点不可写 | 6（英文原话） | 6 + 「不可写或权限不足」+ Win32 5 |

## 5. 映射盘与 UNC 的等价性（同一张表的补充）

`net use Z: \\192.168.1.101\filesync` 建立映射后，`Z:\…` 与 `\\192.168.1.101\filesync\…`
必须完全等价。旧判定只认 UNC，把映射盘当**本地卷**，实测三处不一致：

| 行为 | UNC | 映射盘（旧判定） | 映射盘（修复后） |
|---|---|---|---|
| 端点类型 | SmbUnc | **LocalNtfs**（错） | SmbUnc |
| 共享身份 `VolumeName` | `192.168.1.101\filesync` | `Z:\`（错） | `192.168.1.101\filesync` |
| 远端被清空 → 不得删本地文件 | 退出码 5（拦住） | **退出码 0，本地文件被删掉（数据破坏）** | 退出码 5（拦住） |
| 回收区同卷校验（root 用 `Z:\`、状态目录用 UNC） | 同卷 | **判成跨卷 → 退出码 3（误拒）** | 同卷，通过 |
| 删除落点 | NAS 侧 `<state>\recycle\<日期>\<op>\gone.txt` | 同左 | 同左 |

「远端被清空 → 本地文件被删」这一条是 §34（WORKLOG）抓到的数据破坏 bug 从映射盘绕回来的路径，
修复后两条路径行为完全一致。

## 6. 遗留与未做

- 真实断线（445 被阻断 / 物理断网）下的 53/59 仍未复测：需要一次管理员会话（§34.3 的同一结论）。
- 凭据过期（1326 / ERROR_LOGON_FAILURE）本轮没有单独场景，未列入矩阵。
- NAS 侧的「不可写」只能靠 NAS 侧权限手段制造（需要面板或 SSH），本机做不到（§3）。
