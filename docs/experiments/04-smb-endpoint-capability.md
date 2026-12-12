# 实验结论：SMB（Server Message Block，服务器消息块，Windows 的文件共享协议） / UNC（Universal Naming Convention，通用命名约定，即「服务器/共享」形式的网络路径） 端点能力探测

> 阶段 0 技术验证实验（实验四）。结论来自可复现的观察，不是假设。
> 规范来源：`docs/v3-NAS与本地文件系统适配层.md` §7 / §10，`docs/v3-文件操作事务与崩溃恢复.md` §3.3 / §8。
> 本实验不改规范文档，只提供实现依据。

## 1. 目的

实验一只在本地 NTFS（New Technology File System，新技术文件系统） 上验证过提交原语。总览 §7 要求「真实 NAS（Network Attached Storage，网络附加存储） 验证必须在阶段 0 开始」，
`docs/v3-NAS与本地文件系统适配层.md` §10 要求「真实集成测试至少覆盖 Windows NTFS + 两种 SMB 服务端」。
本实验把同一套能力探测跑到三种真实端点上，答案出能力差异矩阵，而不是把本地结论外推到 NAS。

## 2. 探测环境

| 端点 | 地址 | 服务端实现 | 说明 |
|---|---|---|---|
| 本地 NTFS | `E:\` | 本机 NTFS 卷 | 实验一同一端点，作为对照组 |
| Windows SMB | `\\localhost\E$` | Windows 内置 SMB 服务端 | 管理共享，走 Windows 重定向器 |
| Samba SMB | `\\172.22.255.186\filesync` | WSL（Windows Subsystem for Linux，适用于 Linux 的 Windows 子系统） 内的 Samba 4.15.13 | 与 Windows 服务端**不同的实现** |

Samba 端点的搭建步骤见 `tools/smb-lab/`（脚本 + 说明），可完整重建。

复现命令：

```bash
dotnet run --project tools/FileSync.Experiments -- endpoint --root 'E:\code\filesync\artifacts\probe-local' --out artifacts/probe-local.md
dotnet run --project tools/FileSync.Experiments -- endpoint --unc-server localhost --unc-share 'E$' --out artifacts/probe-smb-windows.md
dotnet run --project tools/FileSync.Experiments -- endpoint --unc-server 172.22.255.186 --unc-share filesync --out artifacts/probe-smb-samba.md
```

## 3. 能力矩阵

| 能力 | 本地 NTFS | Windows SMB | Samba SMB |
|---|---|---|---|
| 原子创建（CREATE_NEW 不覆盖） | 支持 | 支持 | 支持 |
| 替换（目标未打开，`File.Move overwrite`） | 支持 | 支持 | 支持 |
| 替换（目标已打开且共享 Delete，`File.Move overwrite`） | 被拒绝 | 被拒绝 | 被拒绝 |
| 非 POSIX（Portable Operating System Interface，可移植操作系统接口） 替换语义（目标被独占打开） | 被拒绝 | 被拒绝 | 被拒绝 |
| **原子替换（`FileRenameInfoEx`）** | **支持** | **不支持** | **不支持** |
| **降级提交协议（旧版本移入回收区 → 新文件移入 → 复核）** | 支持 | 支持 | 支持 |
| 同目录重命名（句柄保持打开） | 支持 | 支持 | 支持 |
| 文件锁 / 独占共享 | 支持 | 支持 | 支持 |
| Flush / WriteThrough | 支持 | 支持 | 支持 |
| 时间戳精度 | 100ns | 100ns | 100ns |
| 文件 ID 稳定性（重开 / 重命名不变，复制改变） | 支持 | 支持 | 支持 |
| 大小写折叠 | 不敏感 | 不敏感 | 不敏感 |
| 长路径（> MAX_PATH（260 字符路径上限，Windows 传统 API 的路径长度限制）） | 支持 | 支持 | 支持 |
| **备用数据流（ADS（Alternate Data Stream，备用数据流））** | 支持 | 支持 | **不支持** |
| USN（Update Sequence Number，更新序列号） Journal | 不支持（权限不足） | 不适用 | 不适用 |

推导出的端点能力：

- 本地 NTFS：`AtomicCreate, SameDirectoryRename, AtomicReplace, StableFileId, RecycleBin, ReliableLease`
- 两种 SMB：`AtomicCreate, SameDirectoryRename, StableFileId, RecycleBin, ReliableLease`（**无 `AtomicReplace`**）

关键差异证据：

- `FileRenameInfoEx` 在两种 SMB 服务端上全部三个场景都返回 **Win32（Windows 32-bit API，Windows 平台原生应用编程接口） 错误 87**（`ERROR_INVALID_PARAMETER`），
  连「目标未被打开」这一最宽松的场景也不支持。Windows 重定向器不转发 `FileRenameInfo` 的扩展类目。
- Samba 的 ADS 写入失败，HRESULT（结果状态码，Windows 原生 API 与 COM 的 32 位返回值） `0x8007007B`（`ERROR_INVALID_NAME`）；同一探测项在 NTFS 与 Windows SMB 上成功。
- Samba 与 Windows SMB 的卷序列号不同（`2586763073` vs `448776294`）→ 文件 ID 是**服务端本地概念**，不可跨端点比较。

## 4. 落地决策

1. **提交原语必须按端点能力分支，禁止把本地 NTFS 的结论外推到 NAS。**
   `EndpointCapabilities.AtomicReplace` 存在时使用 `SetFileInformationByHandle(FileRenameInfoEx)`；
   不存在时不得尝试该原语，直接走降级协议。

2. **SMB 端点的覆盖提交走显式降级协议**（对应 `docs/v3-文件操作事务与崩溃恢复.md` §3.3）：
   旧版本**移动**进回收区 → 新文件移入正式路径 → 复核正式路径内容。
   实测旧版本在回收区仍可完整读回，新版本在正式路径内容正确。

3. **降级协议存在崩溃窗口，必须用 OperationId 收口。**
   步骤一与步骤二之间「正式路径暂时不存在」。Executor 必须先持久化 `CommitIntent`（含 OperationId）
   再执行步骤一；崩溃后依据 OperationId 决定重放新版本还是回滚旧版本，不得靠目录状态猜测。

4. **降级协议不可用时必须拒绝自动覆盖。**
   若某端点连「移动旧版本」都不支持（返回 `UnsupportedCapability`），不得退化为「删除旧文件再写入」，
   也不得无限重试；应保留旧文件并要求用户处理。

5. **ADS 必须按端点处理，不能假定 NAS 支持。**
   同一探测项在 Samba 上失败、在 NTFS 与 Windows SMB 上成功 → 同步必须显式排除 ADS；
   遇到目标端无法表达的条目标记 `UnsupportedName`，不得改名后覆盖另一文件。

6. **SMB 端点没有可依赖的持久变化日志。**
   `UsnJournal` 能力在 SMB 上恒为 false；扫描必须完整遍历子树，禁止凭目录 mtime（modification time，文件修改时间） / 条目数跳过内容审计，
   并按规范要求做周期对账。SMB Change Notification / FSW（FileSystemWatcher，文件系统变化监视器） 只能当提示。

7. **共享冲突一律当可重试错误。**
   三种端点在目标被独占打开时都拒绝替换（`0x80070005` / `0x80070020`）。
   注意：SMB 上的独占共享语义**可能由本机重定向器强制而非服务端强制**，跨机器占用行为未验证，
   因此更不能把占用读数当作「文件不存在」或删除依据。

8. **不得声明 `DurableFlush`。**
   `FlushFileBuffers` 在三种端点上都返回成功，但这不等于服务端已落到稳定介质（见 §5）。
   提交后必须重新读取目标长度与完整指纹复核。

9. **任务租约原语在 SMB 上可用。**
   `CREATE_NEW` 在两种 SMB 服务端上都保持原子（2 线程并发只有 1 次成功）→ 可作租约文件创建原语。
   但租约过期接管、心跳丢失、网络分区下的保守策略仍需在阶段 2 用双客户端实测验证。

10. **文件 ID 只在单个端点内有意义。**
    重命名检测可以把文件 ID 作为第一判据，但必须限定在同一端点内比较，并处理硬链接、卷迁移与 ID 重用边界。

## 5. 本阶段无法证明的事项

- **真实 NAS 硬件（商用 NAS 的 SMB 服务端）未实测。** 本机没有 NAS 设备；Windows SMB 与 Samba 只能覆盖两种服务端实现，
  不能外推到所有 NAS。规范 §10 要求的「常见 NAS」这一项仍待补测，探测入口与用例可直接复用，无需改代码。
- 掉电 / 崩溃后的真实持久化：Flush 成功不等于已落盘。
- 文件 ID 在服务重启后是否仍然有效：本次只验证同一进程内的重开、rename、copy 行为。
- 跨机器的独占共享语义（可能由重定向器强制）。
- 服务端断线、重连、缓存一致性、凭据失效路径。
- SMB 多通道、`SMB3` 加密、签名与协商细节。

## 6. 对阶段 1 的直接约束

- 端点抽象必须暴露 `EndpointCapabilities.AtomicReplace` 与 `RecycleBin`，并由探测结果填充。
- Executor 的覆盖路径必须按能力分支，且两条路径都要留下 OperationId。
- 共享冲突、原子替换不可用都必须映射为可重试 / 可降级错误，不得当作数据丢失。
- 扫描实现不得依赖 USN，不得依赖目录 mtime 跳过子树。
- 回归门禁：`tests/FileSync.Tests/SmbEndpointCapabilityTests.cs`（7 条断言，通过环境变量
  `FILESYNC_PROBE_SMB_ROOT` 指向 SMB 根目录后生效，未设置时整体跳过）。
