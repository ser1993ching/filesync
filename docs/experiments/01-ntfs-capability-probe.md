# 实验结论：NTFS（New Technology File System，新技术文件系统） 侧能力探测

> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。
> 本实验不改规范文档，只提供实现依据。

- 探测时间：2026-12-11T14:31:27.0159046+00:00
- 探测根目录：`E:\code\filesync\artifacts\probe`
- 卷：`E:\`（名称 `新加卷`，序列号 0x1ABFC866）
- 文件系统：`NTFS`
- 推导出的端点能力：`AtomicCreate, SameDirectoryRename, AtomicReplace, StableFileId, ReliableLease`

## 落地决策（阶段 1 实现必须遵守）

1. **提交路径必须使用 `SetFileInformationByHandle(FileRenameInfoEx)` + `FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS`**。
   `File.Move(source, dest, overwrite: true)` 在目标被其他进程打开时直接失败（Win32（Windows 32-bit API，Windows 平台原生应用编程接口） 错误 5），不能作为提交原语；缺少 POSIX（Portable Operating System Interface，可移植操作系统接口） 标志时 `FileRenameInfoEx` 同样失败（错误 5）；带 POSIX 标志时替换成功，且旧句柄读到完整旧内容、新读者读到完整新内容，原子替换成立。
   该原语只在本地 NTFS 验证过。NAS（Network Attached Storage，网络附加存储） 端必须单独探测；不支持时降级为「写入临时文件 → 删除旧文件 → 重命名」，并把崩溃窗口记为 RecoveryRequired。

2. **共享冲突是常态，不是异常。** 目标被独占打开时替换失败（0x80070020 / 0x80070005）；独占共享语义可用。Executor 必须把 SharingViolation 与 AccessDenied 映射为可重试错误并退避，绝不可解释为「文件不存在」或删除依据。

3. **原子创建（CREATE_NEW）可用于任务租约。** 2 线程并发创建同一路径只有 1 次成功，可作为多客户端租约文件的创建原语。

4. **重命名检测可以用文件 ID 作为第一判据。** 文件 ID 在重开与重命名后不变、复制后改变。仍必须处理硬链接、卷迁移与 ID 重用边界。

5. **mtime（modification time，文件修改时间） 以 100ns 粒度存储，但只能用于快速筛选。** 按总览 §9，不得用 size + mtime + quick hash 断言内容未变。

6. **本卷大小写不敏感。** 路径比较必须使用端点声明的规则，禁止全局 `OrdinalIgnoreCase`；发现大小写折叠冲突时停止该子树自动写入。

7. **长路径**：.NET 8 托管 API（Application Programming Interface，应用程序编程接口） 走扩展长度路径，不受 MAX_PATH（260 字符路径上限，Windows 传统 API 的路径长度限制） 限制；平台层原生调用（`CreateFileW` 等）必须自行加 `\\?\` 前缀。

8. **备用数据流必须显式排除或单独建模**，否则目标端可能无法表达该条目。

9. **本机 USN（Update Sequence Number，更新序列号） 读取全部失败**（C:/D:/E: 均返回 Win32 错误 1，当前进程非管理员）。无论是权限原因还是卷不支持，扫描都必须完整遍历子树，禁止凭目录 mtime/条目数跳过内容审计。

10. **`FlushFileBuffers` 返回成功不等于掉电持久化。** 提交后仍必须依赖内容复核，不得把 flush 成功当作持久化证明。

## 复现方式

~~~
dotnet run --project tools/FileSync.Experiments -- ntfs --root <待探测目录>
~~~

探测在 `<待探测目录>` 下建立临时子目录并在结束后清理；只读取元数据，不修改任何既有文件。

## 探测结论

| 能力 | 结论 | 证据 | 对实现的影响 |
|---|---|---|---|
| 原子创建（CREATE_NEW 不覆盖） | 支持 | 2 线程并发创建同一路径：成功 1 次，失败 1 次（HRESULT（结果状态码，Windows 原生 API 与 COM 的 32 位返回值） 0x80070050）。 | CREATE_NEW 是原子的，可作为多客户端任务租约文件的创建原语。 |
| 替换语义（目标未被打开，File.Move overwrite） | 支持 | 替换成功；替换后目标内容 = 'new-content'。 | 目标未被占用时，File.Move(overwrite) 可完成替换。这条路径不能证明原子性，只能证明可用。 |
| 替换语义（目标被打开且共享 Delete，File.Move overwrite） | 支持 | 替换被拒绝: UnauthorizedAccessException, HRESULT 0x80070005 | MoveFileEx 的替换语义在目标被打开时失败，即使句柄已共享 Delete。提交路径不得依赖 File.Move(overwrite) 完成替换。 |
| 非 POSIX 替换语义（目标被独占打开时） | 支持 | 目标以 FileShare.Read（未共享 Delete）打开时执行替换：替换被拒绝: UnauthorizedAccessException, HRESULT 0x80070005；替换后目标仍存在=True。 | NTFS 是非 POSIX 语义：目标被其他进程打开且未共享 Delete 时替换失败。Executor 必须把共享冲突视为可重试错误，不得解释为删除或数据丢失。 |
| 原子替换（SetFileInformationByHandle / FileRenameInfoEx） | 支持 | 目标未打开 + REPLACE_IF_EXISTS: 成功, 源句柄读到 'new-content', 新开读到 'new-content', 旧句柄读到 '(无旧句柄)' → 原子替换成立；目标已打开(共享 Delete) + REPLACE_IF_EXISTS: 失败, Win32 错误 5；目标已打开(共享 Delete) + REPLACE_IF_EXISTS\|POSIX: 成功, 源句柄读到 'new-content', 新开读到 'new-content', 旧句柄读到 'old-content' → 原子替换成立 | FileRenameInfoEx 在目标被打开时仍可完成替换，且旧句柄读到完整旧内容、新读者读到完整新内容。提交临时文件→正式文件应使用该原语，不要用 File.Move(overwrite)。 |
| 同目录重命名（句柄保持打开） | 支持 | 重命名成功=True；句柄上的文件 ID 变化前=(448776294, 2533274790578787)，变化后=(448776294, 2533274790578787)，保持一致=True。 | 同目录重命名原子且不改变文件 ID。重命名检测可以使用稳定文件 ID 作为第一判据。 |
| 文件锁 / 独占共享 | 支持 | 第二次独占打开被拒绝: HRESULT 0x80070020 | 独占共享语义可用。文件被占用时应报告 SharingViolation 并退避重试，绝不可当作『文件不存在』或删除依据。 |
| Flush / WriteThrough 可用性 | 支持 | FlushFileBuffers 返回 True（Win32 错误码 0）；FileOptions.WriteThrough 打开成功。 | FlushFileBuffers 与 WriteThrough 可用且返回成功。但这不能作为掉电持久化的证明（见 Unproven）；提交后仍必须依赖内容复核。 |
| 时间戳精度 | 支持 | 写入并回读 mtime，偏差 0 ns（存储粒度判定依据）；写入时观测到 mtime 相对写入前偏移 -0.153 ms，落在写入窗口内=False（该偏移受系统时钟与文件系统时间源影响，不作为存储粒度依据）。 | mtime 以 100ns 粒度存储。可用于元数据快速筛选，但按总览 §9 不得据此断言内容未变：时间戳差异不代表内容变化。 |
| 文件 ID 稳定性 | 支持 | 首次读取=(448776294, 1970324837157481)；重新打开=(448776294, 1970324837157481)；重命名后=(448776294, 1970324837157481)；复制后=(448776294, 1970324837157482)。 | 文件 ID 在重开与重命名后稳定、复制后改变。可作为重命名检测的第一判据，但必须处理硬链接、卷迁移与 ID 重用边界。 |
| 大小写折叠行为 | 支持 | 创建 'CaseProbe.TXT' 后小写路径可解析=True；用 'caseprobe.txt' 写入 'y' 后原文件内容='y'；目录内文件数=1，枚举结果 CaseProbe.TXT。 | 卷大小写不敏感：不同大小写命中同一个文件。路径比较必须使用端点声明的规则，禁止全局 OrdinalIgnoreCase；扫描发现大小写折叠冲突时必须停止该子树自动写入。 |
| 长路径（> MAX_PATH） | 支持 | 构造路径长度 468 字符（>260=True）；托管 API 写入：成功；原生 CreateFile 无前缀：失败: Win32 错误 3；原生 CreateFile 带 \\?\ 前缀：成功。 | .NET 8 在 Windows 上走扩展长度路径，托管 API 不受 MAX_PATH 限制。原生调用（CreateFileW 等）必须自行加 \\?\ 前缀，否则长路径会失败。 |
| 备用数据流（ADS（Alternate Data Stream，备用数据流）） | 支持 | 写入成功且可读回 | NTFS 支持备用数据流。同步必须显式排除 ADS 或单独建模，否则目标端可能无法表达该条目。 |
| USN Journal 可用性 | 不支持 | C:\ → 不可用（FSCTL_READ_USN_JOURNAL 失败，Win32 错误 1）；D:\ → 不可用（FSCTL_READ_USN_JOURNAL 失败，Win32 错误 1）；E:\ → 不可用（FSCTL_READ_USN_JOURNAL 失败，Win32 错误 1） | 本机所有固定卷的 USN 读取都失败（可能是当前权限不足，也可能是卷不支持）。无论原因，扫描必须完整遍历子树，禁止凭目录 mtime/条目数跳过内容审计。 |

## 本阶段无法证明的事项

- 掉电/崩溃后的真实持久化：FlushFileBuffers 成功不等于数据已落到稳定介质，需要断电或强制崩溃实验。
- 文件 ID 在重启后是否仍然有效：本次探测只能验证同一进程内的重开、rename、copy 行为。
- SMB（Server Message Block，服务器消息块，Windows 的文件共享协议）/UNC 端点上的等价语义：本地 NTFS 的结论不可外推到 NAS，必须在真实 NAS 上单独探测。

