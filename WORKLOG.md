# FileSync 工作日志（断点 + 工程结论）

> 用途：新会话读这一份就能续上，不需要回读全部历史。
> 依据：`docs/v3-技术架构总览.md` §8 开发路线；规范文档（`docs/`）只读，实验结论写 `docs/experiments/`。
> **排期与任务卡以 [`docs/任务计划.md`](任务计划.md) 为准**（阶段 1–5 + 并行轨道 X/D + 门禁 G1–G5）。
> 规矩：每个增量 `dotnet build` 0 错 0 警告 + `dotnet test` 全绿 → 更新本文件 → `git commit`，
> 收工时 `git push origin main && git push gitee main`（GitHub 为主，Gitee 镜像）。
>
> **本文已于 2026-12-15 压缩**：历史章节压成「结论 + 数字 + 坑」的要点行。
> **二级章节号与三级标题编号全部保留**（`docs/任务计划.md` 与 `src/**` 注释里有 40+ 处 `WORKLOG §xx` 跨文档引用，编号不能指空）；
> 展开的原始叙述在 git 历史里（`git log -p -- WORKLOG.md`）。

## 1. 当前状态（2026-12-15）

- 阶段 0 **已完成并复核通过**（`docs/experiments/00-phase0-exit-assessment.md`：12 项 11 项本机闭环，可进入阶段 1）。
- 阶段 1 **已完成，G1 阶段 1 出口门禁通过**：1-1 ~ 1-13 全部 ✅（含 T1.11 故障注入矩阵、T1.12 低内存验收、
  T1.13 Host CLI 完整化），G1 六条全勾（数据安全不变量六条已逐条对到自动化用例，见 §28）。
- 阶段 2 **进行中**：T2.1（能力 → 行为判定表）✅ §29；T2.3 ✅ 全部落地（退避 + 可用性状态机 §30、
  引擎外层退避重试 §31、恢复后补偿对账 §32；只剩真机标定）；T2.2 三条语义 ✅ §36（不可写诊断、映射盘 ≡ UNC、
  端点不可达退出码矩阵）+ **凭据 ✅ §54 / §61 / §62**（凭据管理器存取 + `credential set|list|remove` CLI 接线
  + 1326/86/1219 诊断 + **端到端跑通（真 SMB 服务端：写入→读到→建会话→同步成功，退出码 0）**
  + **过期诊断拿到真错误码 1326** + 修掉「凭据同时套两侧」这个致命 bug（改为按侧）；
  fnOS NAS 上那一遍待网络恢复（§62.5）；T2.4 ✅（租约实现 §42/§46、真机验收与「双持有」缺陷修复 §51、
  接进 `SyncEngine` §52、**Host 侧开关 `task add --lease` + 心跳续租 §63**）；T2.6 🟡（判定/配置持久化/可复核报告/status 下次到期已落
  §38–§40、§43–§44，**后台定时触发已落（`audit daemon`，§65）**，只剩空闲时段审计与分级限速待做）；
  T2.5 / T2.7 🟡（要真机）。
  **T2.7 真机验收矩阵已跑（§59）**：NAS→本地 / 本地→NAS 逐字节一致、断线恢复（退出码 6、0.093 s、零删除）、
  端点不可达（Win32 67、零删除）三类通过；**权限撤销未做**（这台 NAS 客户端改 ACL 不生效，需管理员配合）。
- 阶段 3 **已开工**：T3.1 🟡、T3.3 🟡（SMB 变化通知：实现 + 能力探测 + 接线 + 真机验收，§58；
  **NAS 支持变化通知且支持递归**，实测 SMB 3.0.2）、T3.4 🟡、T3.5 🟡（五刀见 §47–§50、§56）；
  T3.2 经实验 13 定位为
  **有权限才启用的加速器**（非管理员读不到 USN 记录，降级走完整遍历，功能等价）；
  G3 门禁只点亮「事件队列溢出 / 事件全丢」那一半。
- **目标框架已迁移到 .NET 11**（`net8.0` → `net11.0`，见 §23）：SDK 钉在 11.0.101，`docs/` 规范里的 .NET 8 约束
  由用户 2026-12-13 的决定覆盖。
- 主线基线 `main`：以推送记录为准。
- 最新本地门禁：Build 0 warning / 0 error；Test **1173 项**（不设 SMB 时 **1141 通过 / 32 跳过 / 0 失败**；
  设上真机 SMB 则 1 跳过 = 权限撤销待管理员配合）；Architecture Gate 全通过。
  （基线 779 = 767/12/0；阶段 3 五刀 +79；T2.6 空闲审计、T2.2 凭据、T2.5 首刀、T4.1 IPC +28 另计；
  T3.3 SMB CN +22；T2.7 验收矩阵 +5；X2 断联标定 +2；T2.2 凭据 CLI +28；T2.2 凭据端到端与过期诊断 +17；
  T2.4 Host 开关与心跳 +10。§64 量具零扰动不改用例数，只是让它不再偶发红；T2.6 后台定时 +18（§65）；
  T4.2 UI 骨架 +42（§66）；T3.4 常驻形态 +42（§67）；T3.4 开机自启注册物 +28（§68）；
  **T4.3 首次预览/进度 +44（§69）**；
  §66.6 把「采样器按间隔采到样本」从时间假设改成等够为止，断言未放松。）
- **真实 NAS 当前不在本机网段**（2026-12-16）：本机已换到 `10.63.201.0/24`，到 `192.168.1.0/24` 无路由
  （ping 100% 丢包、445 不可达）⇒ 依赖 fnOS NAS 的用例暂时只能等网络恢复。
  凭据那一刀改用**两个真 SMB 服务端**做了等价验证（本机 `\\localhost\C$` 真 1326 + WSL Samba 端到端成功，见 §62）。
  坑：在 Git Bash 里设这个环境变量必须写**四个**反斜杠，否则被折成单反斜杠、路径变 `E:\192...`，
  会伪装成 9 项 SMB 用例失败 —— 这就是先前误判「NAS 不可达」的同一个坑（§5 坑 20）。

## 2. 断点（2026-12-16）

一句话：**阶段 1 已出闸；阶段 2/3 剩下的真机项现在都能做了**（**fnOS NAS 当前不在本机网段**，
本轮改用本机 `\\localhost\C$` 与仓库自带 WSL Samba 做等价真机验证，§62.5）。
下一步：**T2.2 凭据已彻底收口（§61 + §62）** —— 端到端跑通、真 1326 过期诊断、按侧凭据；
**T2.4 第三刀已收口（§63）** —— Host 侧 `--lease` 开关 + 心跳续租（能力门槛 ReliableLease）；
**T2.7 验收矩阵已跑完三类**（§59，权限撤销待管理员配合）；
**X2 断联标定已做**（§60）；
**T2.6 后台定时触发已落**（`audit daemon`，§65）—— 只剩空闲时段审计与分级限速；
**T4.2 UI 窗口骨架已落**（§66）—— 三区 + 底栏 + 全键盘可达就位，下一步 T4.3 接任务列表；
**T4.3 首次预览 / 决策 / 进度已落**（§69）—— 只读预览 + 观察指纹闸门 + 决策面 + 阶段级进度，
下一步 T4.4 冲突中心 / 恢复中心 / 日志；
**T3.4 监控常驻形态已落**（`monitor serve`， §67）—— 崩溃重启 + 日志轮转；
**开机自启已按产品口径做成「可选 + 用户自定义」**（`autostart show`，§68）——
只生成任务计划 XML / 启动文件夹 / `sc` 命令行，**不装任何东西**；推荐任务计划（用户会话里跑，
能读用户 SMB 凭据；服务形态 `LocalSystem` 读不到 → 1326，已在输出里明写）；
还剩 **monitor 的断线可观测性**（§60.4：断线期间监控报告完全静默 —— **需要产品拍板**）。
T3.3 SMB Change Notification **已做**（§58）。
T3.2 USN 已定为**可选加速器**（实验 13），不是门槛。
（并行会话同期还推进了：T3.3 契约面冻结、T2.5 首刀、10 个项目的 README、T4.1 IPC 服务端与 Host 真分页。）

已完成清单（细节见各章，**数字以各章为准**）：

| 阶段 | 已完成 | 章节 |
|---|---|---|
| 阶段 1 | T1.4 目录判定/创建事务、T1.5 回收区与仅空目录回收、T1.6 七行恢复判定表、T1.7 孤儿清理与隔离区、T1.8 扫描 checkpoint、T1.9 本地端到端、T1.10 随机模型、T1.11 故障注入矩阵、T1.12 低内存验收（差距经产品负责人签署接受）、T1.13 Host CLI 完整化、G1 收口 | §16–§28 |
| 迁移 | .NET 8 → .NET 11（SDK 钉 11.0.101 + 跨版本状态兼容用例） | §23 |
| 阶段 2 | T2.1 能力判定表、T2.3 三刀、逐侧删除策略、真实 NAS 接入、端点级数据目录、T2.2 三条语义、Card D、T2.6 四刀 + **后台定时触发（§65）**、journal 压缩两刀、租约四刀、用户文档首刀、**T2.7 真机验收矩阵（三类通过）**、**T2.4 Host 侧开关与心跳续租（§63）** | §29–§46、§59、§63、§65 |
| 阶段 3 | 第一刀 FSW 事件源 + 置脏强制全量；第二刀 Host `monitor` 命令；第三刀 F13 丢事件收敛验收；第四刀 NAS 断开韧性（跨轮退避 + 退出码 6 + 修 CLI 崩溃）；第五刀 伪删除防线验收（「链路恢复但数据没回来」）+ monitor 退出码第三档；**第六刀 SMB Change Notification**（远端变化提示源 + 能力探测 + `monitor` 接线 + 真机验收） | §47–§50、§56、§58 |

未完成清单：

- **阶段 3**：T3.4 剩余（monitor 服务化）；T3.2 USN 增量是**可选加速器**（有管理员会话才做）；
  T3.5 剩余（USN Journal 重建那一路，随 T3.2 一起变成可选）。
- **阶段 2**：T2.2 凭据（已落 §54 + §61；**真机换账号端到端待用户用自己的账号验一次**）、
  T2.5 双客户端竞争（F16 已钉，多机矩阵待做）、T2.7 NAS 验收矩阵（**三类已过**（§59），
  **权限撤销待管理员在 fnOS 界面配合**——客户端改 ACL 在这台 NAS 上不生效）、
  T2.4 的**跨机**验收（X4：两台机器竞争/时钟漂移；Host 开关与心跳已落 §63）、T2.5 的跨机/时钟漂移（X4）。
  **X2 断联标定已做**（§60；真·TCP 断链仍需管理员会话补做）。
- **阶段 4/5**：T4.4–T4.6（冲突中心/恢复中心/日志、设置与排除规则、UI 内存与隔离验收）、T5.1–T5.5（内存达标、24h 长稳、兼容性矩阵、打包发布、用户文档）。
- **T4.3 的已知缺口**：冲突策略「以 A 为准 / 以 B 为准 / 只同步新增」**引擎尚未实现**
  （计划器不读 `ConflictPolicy`），Host 对这三种策略**明确拒绝**并说明原因；
  要落地它们需要先扩展判定表的语义（规范只读，需产品拍板）。
- **界面类**：回收区/隔离区的查看·定位·还原界面属阶段 4；排除规则过滤属 T4.5（当前 `task add --exclude` 直接拒绝，退出码 2）。
- **文档类（需监督者，因 `docs/` 只读）**：`docs/使用手册.md` 还没有 `monitor` 命令；
  `docs/故障注入矩阵.md` 的 F13 行结论仍写「阶段 3/4」。

## 3. 里程碑进度

| 里程碑 | 内容 | 提交 | 报告/门禁 |
|---|---|---|---|
| 骨架 | 7 模块 + 分层门禁 + 路径安全基线 | `b04ad40` | `ArchitectureTests`、`RelativePathTests` |
| 0-1~0-9 | 九项技术验证：NTFS 能力、Journal 崩溃、三方状态机、SMB 能力、SMB 故障、租约竞争、扫描内存、提交协议、退出复核 | `52a497b`…`5110252` | `docs/experiments/0[1-8]-*.md`、`00-phase0-exit-assessment.md` |
| 1-1 | 端点抽象 + 能力档案 + 唯一 `CommitProtocol` | `3b344af` | 167 项 |
| 1-2 | 流式有界内存扫描器（磁盘索引 + 有界排序段归并） | `a58180d` | 198 项 |
| 1-3 | 三方判定接入扫描结果（merge-walk Reconciler） | `9eaea05` | 220 项 |
| 1-4 | 计划生成 + 事务执行收口（扩展目录同步） | Draft PR #3；目录判定/创建事务、Base 与计划格式边界加固已提交 | `f65c604` CI 全绿；目录删除/恢复未实现 |
| 1-5 | 回收区与版本区（含仅空目录回收、删除熔断） | `a87f300` | 368 项 |
| 1-6 | 启动恢复器（七行判定表 + 目录/删除恢复 + 崩溃注入） | 本地提交（未推送） | 394 项 |
| 1-7 | 孤儿临时文件清理与隔离区（五条件 + 隔离区 + 结构化报告） | 本地提交（未推送） | 409 项 |

## 4. 阶段 0 固化的工程硬约束（实现时不得违反）

**提交与恢复**
- 原子替换只能用 `SetFileInformationByHandle(FileRenameInfoEx)` + `REPLACE_IF_EXISTS|POSIX_SEMANTICS`；
  `File.Move(overwrite)` 在目标被任何句柄打开时直接失败（Win32（Windows 32-bit API，Windows 平台原生应用编程接口） 5）。
- SMB 服务端**不支持** `FileRenameInfoEx`（Win32 87）→ 提交必须按 `EndpointCapabilities.AtomicReplace` 分支，
  降级协议 = 旧版本移入回收区 → 新文件移入正式路径 → 内容复核。
- 恢复重放提交阶段时**必须重放「旧目标移入回收区」**，否则原子替换静默覆盖旧版本。
- 提交后必须内容复核；`FlushFileBuffers` 成功**不等于**持久化（不声明 `DurableFlush`）。
- Journal：尾部半写可截断，中间损坏/序号不连续必须停机；恢复追加必须接续序号。
- 临时文件不完整 → 删除并标 `Retryable`，绝不把半截文件当正式文件提交。

**错误分类与可达性**
- `ERROR_BAD_NETPATH(53)` = 端点不可达，**不是**「路径不存在」；判成 NotFound 会把远端当空目录 → 批量删除。
- 端口可达 ≠ 端点可用：SMB 重启后 445 立即可达，客户端仍需 58 次尝试 / 29.5 秒才恢复；
  恢复判定必须实际读写一次，重试带退避 + 抖动 + 预算。
- 权限 5 / 凭据 1326 归 `AccessDenied`，不得无限重试；未知错误码归 `Unknown` 且不可重试。
- **共享掉线与共享名写错在文件系统层分不开**：远端路径的「不存在」交给探测层判（退出码 6），不当配置错误（3）。
- **跨轮退避不能有次数预算**：NAS 可能断几天几夜，「用完预算就永远不再试」比断线本身更糟（监控变僵尸）；
  封顶的是等待时长，不是尝试次数。

**租约与并发**
- 抢占用不覆盖式创建（`CREATE_NEW`，并发 6 客户端恰好 1 成功）；续租只能**定长原地覆盖**（512 B）。
- 读者必须以 `FileShare.ReadWrite | Delete` 打开租约文件，否则自身读被拒且堵死续租。
- 过期接管必须「等宽限期 → 重读确认心跳未推进 → 才接管」；释放必须先比对 `LeaseId`。

**扫描与内存**
- 扫描结果必须流式落盘为有序索引：条目放 `List` 约 319 B/文件（1 万→100 万文件 = 304 MB 堆），不可接受。
- 存活堆与文件数无关（1 万→100 万，实测 440~450 KB 稳定；产品扫描器 5 倍文件数只多 8 KB）。
- 单目录宽目录用「有界缓冲 + 溢写排序段 + 多轮归并」；索引按前序遍历序严格递增（乱序会漏项）。
- USN 不可用 → 一律完整遍历；**禁止**凭目录 mtime（modification time，文件修改时间）/条目数跳过子树。

**判定语义**
- 「已变」必须由完整指纹证明；Metadata/Quick 不足以判定，缺指纹即 `Unknown`。
- 未观察到 ≠ 不存在：观察非 `Complete` 不产生删除结论；`CanDelete` 要三重条件同时成立。
- 名称冲突优先于一切（比较键相同、原始名不同 → 双方 `Unknown`）；类型冲突同样 `Unknown`。
- 墓碑等价于「Base 不存在」；破坏性判定走回收区 + 熔断。

**测试有效性**
- 随机模型必须触发全部 12 种判定，覆盖不足即失败；故意注入反向判定验证过测试能失败。

## 5. 开发过程中踩过的坑（现象 → 根因 → 对策）

| # | 现象 | 根因 | 对策 / 已修 |
|---|---|---|---|
| 1 | 子目录成批"消失" | `FileInfo.Exists` 对目录恒 false | 改用 `File.GetAttributes`（枚举与元数据两处） |
| 2 | 别人打不开刚提交的文件 | 提交前没释放临时文件写入句柄，改名后句柄指向正式路径 | 提交前显式释放句柄 |
| 3 | 恢复后旧版本静默丢失（5 场景失败） | 恢复只重放"提交临时文件"，没重放"旧目标入回收区" | 覆盖四步整体重放（实验八） |
| 4 | 断线时把远端当空目录 → 准备批量删除 | UNC 断线报 53，被当成"不存在" | 查询不存在时再探可达性，不可达抛 `EndpointUnavailable` |
| 5 | 服务端重启后长时间"卡在不可用" | 端口可达但会话未恢复（58 次/29.5 s） | 恢复靠实际读写 + 退避重试预算 |
| 6 | 续租频繁失败（本地 44/87、SMB 55/80） | 用「临时文件 + `File.Move(overwrite)`」替换被读者持有的租约文件 | 定长原地覆盖 |
| 7 | 读者自身 ~5% 读租约被拒，且堵死续租方 | `File.ReadAllText` 默认只共享读 | `FileShare.ReadWrite|Delete` |
| 8 | 租约读到半截内容 | 记录变长 + 覆盖写 | 定长 512 B 原地覆盖（6 万次并发 0 MALFORMED） |
| 9 | 两个客户端同时「抢到」租约 | 先读后写非原子 | `CREATE_NEW` 抢占 + 过期二次确认 |
| 10 | 崩溃注入把窗口卡死 | `Environment.FailFast` 在交互式 Windows 弹「已停止工作」对话框 | 「标记文件 + 父进程强杀」 |
| 11 | 恢复后 journal 被判"中间损坏" | 恢复阶段追加记录序号没接续 | 序号从现有尾接续 |
| 12 | 扫描 100 万文件时堆暴涨 | 条目累积在 `List`（319 B/文件） | 流式写磁盘索引 + 单目录有界排序段 |
| 13 | 索引乱序导致 merge-walk 漏项 | 写入未保证前序遍历序 | Reader 校验严格递增，失败即拒绝 |
| 14 | 合成端点测试"通过"却漏 bug | `FakeEndpoint` 根枚举返回所有层级（过滤条件写反） | 修正假端点；只有真递归消费者才暴露 |
| 15 | 半截临时文件被当用户文件同步 | 端点枚举是"物理视图"，临时文件与目标同目录 | 扫描器用 `TemporaryFileNaming` 过滤 |
| 16 | 升级协议在 NAS 上直接失败 | 把本地 NTFS 的 `RenameInfoEx` 结论外推到 SMB（错误 87） | 能力档案分支 + 降级协议 |
| 17 | 同一路径在不同机器判定不一致 | 大小写不敏感卷上用了全局 `OrdinalIgnoreCase` | 路径比较按端点声明的规则 |
| 18 | 长路径原生调用失败 | 托管 API（Application Programming Interface，应用程序编程接口） 不受 MAX_PATH（260 字符路径上限，Windows 传统 API 的路径长度限制） 限制，原生调用不受此保护 | 原生层自行加 `\\?\` 前缀 |
| 19 | 校验算法选型踩空 | .NET 8 的 `System.IO.Hashing` 只有 `Crc32`，`Crc32C` 自 .NET 9 | 统一 CRC-32/ISO-HDLC，算法标识写 Flags |
| 20 | 命令行传 UNC 路径被吃掉反斜杠 | Git Bash 折叠 `\\` | 工具改用 `--unc-server`/`--unc-share`；跨进程参数走作业文件 |
| 21 | WSL（Windows Subsystem for Linux，适用于 Linux 的 Windows 子系统） Samba 起不来/不可连 | `interfaces = 0.0.0.0/8` 只覆盖 0.x 段 | 实验环境不限制 `interfaces` |
| 22 | mtime/size 判"没变化"却内容变了 | 元数据只可快速筛选，不能证明未变 | 变化结论一律由完整指纹驱动 |
| 23 | 追加 journal 时抛 `NotSupportedException`（Specified method is not supported） | 异步迭代器的 `MoveNextAsync()` 返回值**不能阻塞等待**（`GetAwaiter().GetResult()`） | 一律用 `await foreach` 遍历；写 journal 前用 `await foreach` 取最后序号 |
| 24 | 崩溃注入点拦不住「旧目标入回收区」 | 装饰器把 `CommitAsync` 委托给内层端点，提交协议在内层跑，绕过了装饰器 | 装饰器自己跑 `CommitProtocol.ExecuteAsync(this, …)`，协议内部调用才经过装饰器 |
| 25 | 清理器把「已完成的操作」当成「仍在进行」，临时文件不删 | journal 重放时先看到 `Prepared`（进行中）后看到 `Completed`（终结），两个标志都置上了 | 终结记录到达时**清掉**进行中标志（终态不回退）；判定顺序先看终结再看进行中 |
| 26 | 同一个端点既是 A 又是 B，临时文件被数了两遍 | 清理时两个端点各扫一遍，同一个端点被扫两次 | 测试里 A/B 用两个端点实例；产品里 A/B 本就是两个不同端点 |
| 27 | NAS 侧数据目录建不出来时 CLI 直接崩 | `Directory.CreateDirectory` 抛的 IOException 没人接 | 转成 `EndpointException` → 退出码 6 + 可读消息（§50） |
| 28 | 不可达 UNC 在环回地址上返回 3 而不是 53 | 环回上没有该共享 → Win32 给 `ERROR_PATH_NOT_FOUND` | 共享掉线与共享名写错在文件系统层分不开 → 交给探测层判（§50） |
| 29 | 并行开发时 `artifacts/` 互相锁 | 两个会话共用同一输出目录 | 用各自的 `-p:ArtifactsPath=`；覆盖时**必须带结尾斜杠**（否则 `artifactsbin\…`） |

## 6. 未闭环项与风险

| 类别 | 内容 |
|---|---|
| **当前阻塞** | 无：NAS **已恢复可达**（`\\192.168.1.101\filesync`，925/925 真机全绿）；剩下的外部缺口见下两行 |
| 硬件缺口 | 真实商用 NAS 未完整实测（已覆盖 Windows SMB + Samba 两种实现），结论不得外推 |
| 权限缺口 | 非管理员 → USN **记录**读不到（实验 13：元数据可读，`FSCTL_READ_USN_JOURNAL` / `ENUM_USN_DATA` 均 win32=5）；USN 已定为**有权限才启用的加速器**，默认完整遍历 |
| 持久性 | 无掉电环境：「未刷盘丢数据」是建模（截断临时文件），不是实测 |
| 跨机 | 租约读者与持有者同机（可能共享 oplock 缓存）；时钟漂移、网络分区、多客户端并发断线未测（阶段 2） |
| 语义外推 | SMB 独占共享语义可能由本机重定向器强制，跨机器占用未验证 |
| 平台 | .NET 8 已于 2026-11-10 停止支持，发布前需产品负责人确认风险接受（目标框架已迁 .NET 11） |
| 功能面 | 提交实验只覆盖单文件覆盖；目录级操作、删除协议未纳入；随机模型只覆盖判定层；`FileSync.Ui` 仅窗口骨架（阶段 4） |
| 监控面 | `monitor` 还不是服务（无开机自启/崩溃重启/日志轮转）；远端（SMB）侧仍无事件源，只靠周期对账 |

## 7. 复跑工具（`tools/FileSync.Experiments`）

```bash
dotnet run --project tools/FileSync.Experiments -- endpoint        # 端点能力探测（--unc-server/--unc-share）
dotnet run --project tools/FileSync.Experiments -- smb-fault       # SMB 断线/权限/凭据注入
dotnet run --project tools/FileSync.Experiments -- scan-memory     # 扫描内存曲线（合成树）
dotnet run --project tools/FileSync.Experiments -- scan            # 用产品扫描器复测内存曲线
dotnet run --project tools/FileSync.Experiments -- lease-race      # 租约并发抢占（+ lease-worker）
dotnet run --project tools/FileSync.Experiments -- commit-recovery # 提交协议崩溃恢复（+ commit-worker）
dotnet run --project tools/FileSync.Experiments -- journal         # Journal 半写/崩溃恢复
```

实验环境重建：`tools/smb-lab/`（WSL Samba）；SMB 相关单测靠环境变量 `FILESYNC_PROBE_SMB_ROOT` 启用，未设置时跳过。

## 8. 2026-12-12 接续 T1.4：计划持久化与 Planner 测试

- **分支**：`feat/t1-4-plan-execution-tests`；Draft PR：#3。
- **新增测试**：4 项 `PlanStoreTests` 与 4 项 `PlannerTests`，覆盖记录往返、CRC / footer 条目数损坏、未完成临时文件清理、动作映射、单向方向限制、Unknown 跳过、删除安全复核及 OperationId 确定性。
- **坑（计划文件读取偏移）**：`PlanReader` 读取长度前缀后又从流中重复读取一次，导致正文解码错位 → 复用已读前缀，只读取一次正文。
- **完整性校验修复**：回读实际 CRC 与文件尾 CRC 比较；完整读取时校验 footer 条目数；最大记录缓冲区包含长度前缀。
- **决策（删除门禁）**：Planner 仅在 A/B 两侧观察完整且判定明确时才生成删除动作。
- **CI**：新增 Windows .NET 8 GitHub Actions；Build 0 warning / 0 error；Test 228 项（221 通过 / 7 跳过 / 0 失败）；Format Verify 通过（同时暴露并修正 Planner、CommitProtocol、LeaseRaceCommand 既有格式问题）。
- **补入测试**：ExecutorTests（8 项）与 BaseStoreTests（6 项），覆盖 journal 顺序、目标前置条件、不可用端点不生成半成品、提交失败保留旧目标、短读清理、文件身份复核、Base 合并/幂等/墓碑/排序；另新增源内容在计划后变化时拒绝提交的回归测试（待 CI 验证）。
- **仍未完成**：Executor 错误分类语义的独立断言；Planner 目录/空目录规则与分批等价测试；PlanStore 记录体截断及执行窗口测试；T1.4 目标测试数 ≥250。T1.4 仍保持进行中，禁止推进 T1.5。

## 9. 2026-12-12 T1.4：Executor / BaseStore 安全收口与回归

- **目标复核**：计划执行前复核现有目标的完整指纹和可用 FileId；覆盖、KeepBoth、回收删除均拒绝使用过期目标状态。
- **决策（删除计划）**：删除计划必须记录目标存在状态与完整指纹；覆盖现有目标但缺少完整目标指纹时不生成计划。
- **基线推进**：Executor 只在存在已验证的基线变更时推进 Base；无成功变更时 `BaseAdvanced=false`，并清理临时变更索引。
- **BaseStore 不变量**：发布前检查严格路径顺序与比较键冲突；大小写折叠后相同但原文不同的路径拒绝合并，防止在不区分大小写的端点上产生歧义。
- **坑（Base 原子发布句柄）**：合并完成后替换正式文件报句柄错误 → 先释放旧 Base 的读取句柄，再替换正式文件。
- **坑（冲突文件名模板）**：把命名占位符传给 `string.Format` 抛 `FormatException` → 改为显式替换 `{side}`。
- **测试与 CI**：新增测试覆盖 Planner、PlanStore、Executor、BaseStore；Windows CI 最新一次完整测试曾报告 254 项（246 通过 / 7 跳过 / 1 失败），失败原因是大小写冲突测试预期错误（已改为验证拒绝冲突并保留原 Base）；修复后的最新 CI 正在运行，尚不能标记通过。
- **仍未完成**：最新 CI 需全绿；Executor 错误分类 / 重试语义独立断言；Planner 目录/空目录和分批等价测试；PlanStore 执行窗口测试。T1.4 继续保持进行中。

## 10. 2026-12-12 接受建议后：T1.4 边界测试与可靠性修复

- **决策**：用户确认按建议继续 T1.4，不跳过未完成的可靠性门禁；分支 `feat/t1-4-plan-execution-tests`，Draft PR：#3，未合并 `main`。
- **本轮提交**：`9672b1c`（Executor 执行结果分类：源端 NotFound → RequiresRescan、AccessDenied → Permanent）、`c85de73`（PlanStore 记录体截断拒绝 + 跨 writer batch 逐条流式读取）、`464f2b7`（`PlannerOptions.MaxEntriesPerBatch` 默认 128，传给 PlanWriter，拒绝非正数）、`131bc8b`（批次 1 / 4 生成计划等价 + 非法批次大小被拒绝）、`f0463b8`（CI 独立 `architecture-gate` job 与 TRX 报告）、`a7ab250` + `bfa2187`（Windows 端点嵌套目标文件自动创建缺失父目录）、`df4f999`（Reconciler 三路 merge-walk 的 Head 枚举器未释放）。
- **坑（内存测试偶发失败）**：CI #118 中 `Reconcile_Memory_Does_Not_Grow_With_File_Count` 一次失败（10 倍文件数后存活堆增加约 2.04 MiB）→ 根因 Reconciler 的三个 Head 没有释放底层异步枚举器；对策 Head 实现 `IAsyncDisposable`、`ReconcileAsync` 用 `await using` 释放三路异步枚举器。修复后 CI #120 复验通过，原有 2 MiB 阈值未放宽。
- **CI #120**（run ID `48947569391`，代码提交 `df4f999`）全绿：Restore / Build / Test / Format Verify / 上传报告均成功；Build 0 warning / 0 error。
- **TRX 报告**：261 项，254 passed、7 skipped、0 failed；7 项跳过仍需 SMB 环境，不能当作真实商用 NAS 通过证据。
- **独立 Architecture Gate**：23 项，23 passed、0 failed；检查项目引用、程序集依赖、P/Invoke、Core 不依赖 FileSystemWatcher、UI 不依赖 Engine/Storage/Core。
- **目录语义（现状）**：Reconciler 已验证两侧均为目录时不生成目录动作、目录/文件类型冲突返回 Unknown；Windows 端点已能为嵌套文件创建缺失父目录；空目录仍没有独立计划动作、不会单独同步（PRD 当前未明确要求空目录同步）。
- **仍待确认**：首版是否必须同步空目录。若不要求，记录为明确产品限制即可收口 T1.4；若要求，先设计目录创建/删除的 journal、回收与恢复语义。不得把空目录功能默认为已支持。

## 11. 2026-12-12：确认首版必须支持空目录同步

- **决策**：用户明确要求首个正式版本支持空目录同步。
- **文档**：新增 `docs/目录同步与事务语义.md`（提交 `c03af8a`）定义目录三方判定、无指纹目录 Base、创建/删除顺序、类型冲突子树隔离、仅空目录回收、Journal 与恢复协议、测试矩阵；更新 `docs/任务计划.md`（提交 `c2b7336`）：T1.4 扩展目录专用判定/计划格式/创建事务，T1.5 加入仅空目录回收与后序删除，T1.6 加入目录崩溃恢复，T1.9 加入本地端到端目录树测试。
- **关键安全决策**：目录不伪造内容哈希；非空目录绝不递归删除或整体移动；文件/目录类型冲突阻断冲突子树；文件先于目录、子目录先于父目录；目录删除需完整扫描且仅空目录。
- **首批代码**：目录独立三方判定、空目录双向创建决策、目录/文件类型冲突子树隔离、计划动作、端点 CreateDirectory、Journal 创建事务与 Directory Base。当前 CI 待验证；目录删除仍未进入可执行计划，回收与崩溃恢复分别留在 T1.5/T1.6。

## 12. 2026-12-12：T1.4 首批目录同步代码

- **CI**：#134（run `48948488238`，文档提交 `ffed046`）第 2 次运行成功，Build/Test 与 Architecture Gate 均通过；首次运行中的内存门禁失败没有被隐去，重跑成功后才确认该文档提交门禁通过。
- **提交 `8184131`**（CI 待跑）：`SyncDecision` 追加目录创建/接纳/删除候选枚举值（既有枚举值不变）；Reconciler 将目录作为独立节点（目录无指纹；两侧都有目录 → 接纳 Directory Base；单侧新增目录 → 产生对端创建决策；Base 目录单侧缺失 → 删除候选；缺失观察不完整 → Unknown）。
- **子树隔离**：文件/目录同路径冲突后，将该路径的整个后代子树标为 Unknown，避免子项独立写入。
- **计划与端点**：Plan action 追加 `CreateDirectory`；Planner 持久化目录创建动作并执行单向方向限制；PlanFormat 使用既有 byte 动作字段、新增枚举值追加在末尾；`IFileSystemEndpoint` 增加幂等 `CreateDirectoryAsync`（Windows 与 FakeEndpoint 实现，SyntheticEndpoint 按其测试用途显式不支持）。
- **Executor 目录创建**：按 Prepared → Create → Verify → Completed → BaselineUpdated 顺序写 Journal；创建成功后仅写入 Kind=Directory、Length=0、无 FullHash 的 Base 条目；目录 Base 接纳时复核两端仍为目录。
- **BaseStore**：拒绝把同一路径的活动 Base 从文件类型改为目录或反向替换；目录类型冲突有回归测试。
- **新增测试**：Reconciler、Planner、Executor、Windows Endpoint 目录测试（空目录两向创建判定、双方目录接纳、目录删除候选、类型冲突子树隔离、不完整扫描保护、计划往返/方向限制、创建 Journal/Base、幂等创建、同路径文件保护、多级目录元数据与创建）。
- **坑（CI 编译失败）**：Architecture Gate 编译阶段 BaseStore 新增类型检查误用 `ScanEntry.Exists`（该属性不存在）→ 修复为检查 `IsTombstone`，并继续提交路径大小写兼容的冲突子树隔离修正；测试辅助方法改名以避免遮蔽 `System.IO.Directory`。
- **尚未完成 / 尚未验证**：`74fa3a8` 的 CI 已全绿（run `48950303888`）：Build 0 warning / 0 error；Test 278 项（271 passed / 7 skipped / 0 failed）；Format Verify 与 Architecture Gate 通过。目录创建代码已通过当前 CI，但目录创建崩溃恢复依赖 T1.6，目录删除计划与仅空目录回收依赖 T1.5/T1.6。不得宣称空目录同步已可发布。

## 13. 2026-12-12：目录同步首轮 CI 失败修复

- **前一轮 `f2e9d8a`**：Build 成功（0 warning / 0 error），Architecture Gate 成功；Test 276 项中 267 passed、7 skipped、2 failed。
- **坑 1（删除候选方向写反）**：`Existing_Base_Directory_Missing_On_A_Produces_Delete_Candidate_On_B` 失败 → A 缺失而 B 仍有目录时应删除 B，反向情况应删除 A；已修正。
- **坑 2（内存测试计数口径）**：`ScannerMemoryTests.Reconcile_Memory_Does_Not_Grow_With_File_Count` 失败 → 新增目录独立节点后 Reconcile 输出数应包含每个目录节点，原测试仍只统计文件数，修正为每目录加一个目录节点；2 MiB 内存增长阈值没有放宽。
- **修复提交**：`cf699d7`（目录删除候选方向）、`8184131`（内存测试计数口径）；当前分支 HEAD `8184131`；修复后的 CI 尚待完成，未声称测试通过。
- **范围**：当前目录实现仍仅覆盖判定、创建和 Directory Base；目录删除不进入 Planner 执行，T1.5 空目录回收与 T1.6 崩溃恢复仍未开始。

## 14. 2026-12-12：T1.4 目录创建与计划格式校验 CI 收口

- **提交/分支**：最新代码提交 `74fa3a8f6cc58c37e76f82279eeb692f20429fed`，分支 `feat/t1-4-plan-execution-tests`。
- **CI**：run `48950303888`（#202）已完成且全绿——Build 成功 0 warning / 0 error；Test 共 278 项（271 passed / 7 skipped / 0 failed）；Format Verify 成功；Architecture Gate 成功。
- **跳过项**：7 项跳过均为 SMB 能力/协议测试，需要配置 SMB 实验环境；不能将其解释为真实商用 NAS 已验收。
- **计划格式防御性校验**：拒绝不支持的旧/未来版本，并校验 action、direction、retryClass 枚举值；对应回归测试通过。
- **目录同步现状**：已具备目录独立三方判定、Directory Base、空目录创建计划、方向约束、类型冲突子树隔离、CreateDirectory Journal/复核/Base 更新；目录删除仍只是 Reconciler 候选，不进入 Planner/Executor。
- **下一步仍在 T1.4**：补齐计划格式兼容性边界、目录创建事务崩溃窗口/幂等性测试，以及分批/有界内存等价性验证；逐项检查 BaseStore 对 Directory 条目的合并、墓碑和类型约束。完成 T1.4 DoD 前不进入 T1.5。
- **阶段划分**：T1.5 才能实现仅空目录回收（禁止递归删除、移动非空目录或其内容）；T1.6 才闭环目录创建/回收崩溃恢复；T1.9 再做本地目录树端到端覆盖。

## 15. 2026-12-12：T1.4 目录 Base 与计划格式边界加固

- **提交/分支**：`05ace4097a4160b6731741754e55ff4666d39a23`，分支 `feat/t1-4-plan-execution-tests`；Draft PR #3 保持未合并。
- **CI**：run `48953699616` 全绿——Build 0 warning / 0 error；Test 295 项（288 passed / 7 skipped / 0 failed）；Format Verify 通过；Architecture Gate 通过。
- **BaseStore Directory Base 不变量**：目录必须为 `Kind=Directory`、`Length=0`、`FullHash=null`；对输入变更和既有 Base 记录逐条验证，非法条目不会被后续同路径记录覆盖掩盖。
- **BaseStore 回归测试**：目录无指纹写入、非零长度/非 null（包括空字符串）指纹拒绝、活动目录到文件类型替换拒绝、目录墓碑后同路径新建文件。
- **PlanFormat 严格解码**：限定在当前记录 payload 内；固定字段/字符串字段截断、尾随未知字节、非 0/1 布尔标记、未知 action/direction/retryClass、空 OperationId/TaskId 均拒绝；新增目录 CreateDirectory / AdoptBase 计划往返测试。
- **Planner 批次等价性**：扩展为混合文件创建、空目录创建与目录 Base 接纳动作，比较不同批次大小生成的计划结果。
- **Executor 目录创建 Journal 测试**：Prepared 载荷包含 OperationId、路径和目标侧；分别注入 Prepared、OperationCompleted、OperationBaselineUpdated 追加失败，验证 Prepared 写失败时不创建目标，创建后记录失败时 Base 不推进且保留正确的 Journal 前缀供 T1.6 恢复器判定。
- **坑（内存测试偶发失败）**：`ScannerMemoryTests.Reconcile_Memory_Does_Not_Grow_With_File_Count` 在 push workflow 中偶发失败（3.1–3.7 MiB 增长），同一提交的 PR workflow 通过 → 根因是全进程托管堆采样受并行测试分配干扰；对策为增加测量预热并将内存敏感测试集合设为禁止并行。**2 MiB 门槛未放宽**，最新 CI 已通过。
- **T1.4 仍未收口**：Prepared / Completed / BaselineUpdated 三个关键 Journal 写入边界已有故障注入测试；仍需审查目录创建其他端点 I/O 故障窗口、PlanStore/BaseStore 剩余边界与批次有界内存。T1.6 才实现实际恢复重放；完成 T1.4 DoD 前不进入 T1.5。目录删除依旧不得进入 Planner/Executor；仅空目录回收留在 T1.5，启动恢复器留在 T1.6。

## 16. 2026-12-12：T1.4 收口（目录模型 + 创建事务）

- **目标与范围**：按 `docs/目录同步与事务语义.md` 把 T1.4 收口。目录删除**只进计划不进执行**，回收与恢复分别留在 T1.5 / T1.6；不做 UI、不做恢复器、不做扫描 checkpoint。

### 16.1 目录专用三方判定（T1.4-1）

- `DecideDirectory` 明确只看「存在性 + 类型 + 观察可信度」，**不使用文件内容指纹**（回归测试证明两侧目录即使带不同指纹也不产生任何动作）；遇「一侧是文件」「基线是文件」一律返回 Unknown（类型冲突）；缺失侧观察不完整（Incomplete）时目录删除候选不成立；无基线目录记录时单侧目录只是新增，绝不产生删除结论；两侧都缺失且基线有目录 → `RemoveDirectoryBase`。

### 16.2 计划格式与动作（T1.4-2）

- `SyncAction` 末尾追加两个目录动作（既有持久化枚举值不变）：`DeleteDirectory`（目录删除）与 `RemoveDirectoryBase`（清理目录基线记录）；Planner 把 `DeleteDirectoryOnA/OnB` 映射为 `DeleteDirectory`（带方向、目标存在性、无指纹），把 `RemoveDirectoryBase` 映射为 `RemoveDirectoryBase`，两者都受方向限制与「两侧观察完整」门禁约束（目录删除还必须 `CanDelete`）。
- **删除动作只进计划、不进执行**：Executor 遇到 `DeleteDirectory` 一律拒绝（不删目录、不写 journal、不推进基线，仅空目录回收能力在 T1.5）；`RemoveDirectoryBase` 写目录墓碑（Kind=Directory、Length=0、无指纹），不触碰文件系统；`PlanStore` 往返测试覆盖两个新动作。

### 16.3 方向限制与顺序（T1.4-3）

- 计划项顺序即执行顺序，Planner 强制三条顺序规则：父目录先于子项（前序，目录创建先于该目录下的文件复制）；文件删除先于目录删除；子目录先于父目录（后序，目录删除段用「只保留当前目录层级」的栈改写成后序）。
- 实现保持有界内存：第一阶段按路径序直接写计划，目录删除单独收进磁盘段文件，栈里最多保留目录层级深度的条目、弹出即溢写，内存不随目录数线性增长；判定流乱序（路径不递增）时乱序项不进计划并计入人工处理清单；单向任务的反向目录动作（创建/删除）一律跳过，与文件动作的方向规则一致。

### 16.4 目录创建事务（T1.4-4）

- 目录不走「临时文件 → 提交」，改为**幂等创建**语义（CREATE_NEW 式：已存在目录视为成功，同路径是文件则报类型冲突），顺序固定 Prepared → 创建 → 复核目标仍是目录 → Completed → BaselineUpdated；幂等回归证据：同一个计划连续执行两次都成功，基线里仍然只有一个目录条目。
- journal 载荷新增 `Action` 字段（`Copy` / `CreateDirectory` / `DeleteDirectory` …），恢复器（T1.6）可据此区分目录操作、不再靠猜；源端类型变化（目录变成文件）时拒绝创建并保留目标端原状。

### 16.5 类型冲突与子树隔离（T1.4-5）

- 同一路径一侧是目录、一侧是文件（或基线类型不同）→ 该路径及其**全部后代**标记 Unknown，本轮停止自动写入；不尝试把文件覆盖成目录，也不把目录覆盖成文件。
- Planner 侧：冲突子树不产生任何计划项，冲突路径与其后代全部进入人工处理清单；Executor 侧：即便拿到过期计划，类型变化也会在执行前被拒绝（目标路径已是目录 → 停止执行；目录创建遇到同路径文件 → 拒绝），且不留临时文件残留；全程不提供递归删除原语（目录删除只进计划不进执行，T1.5），因此不存在递归破坏路径。

### 16.6 收口状态与遗留项

- **本轮提交（本地，未推送）**：`eadacec`（T1.4-1）、`5d7dd67`（T1.4-2）、`5d0b8b2`（T1.4-3）、`8b8ebc4`（T1.4-4）、`bfdaa68`（T1.4-5）、`84d6378`（注释）；本地门禁 Build 0 warning / 0 error，Test **321 项**（314 通过 / 7 SMB 跳过 / 0 失败），Architecture Gate 23 项全通过，新增测试 26 项（295 → 321）。
- **Format Verify 差异说明**：本地 SDK 8.0.406 对 3 个**本次未改动**的历史文件（`EndpointDescriptor.cs`、`PathValidator.cs`、`tools/.../CommitPrototype.cs`）的集合表达式排版报 WHITESPACE 差异（要求每个元素单独一行）；这三个文件自骨架提交 `b04ad40` 起未变，且内容与 CI run `48953699616`（Format Verify 通过）完全一致，说明是本地 SDK 与 CI SDK 的排版差异 → 为避免把 CI 门禁从绿翻红，本次**不动**这三个文件，本次新增/修改的所有文件格式干净；**仍不得宣称的能力**：目录删除（仅进计划、执行阶段拒绝）、目录删除的崩溃恢复（T1.6）、端到端目录树同步（T1.9）、真实 NAS 验收（阶段 2）；本轮未创建任何临时目录，测试临时文件均由测试自己清理（`%TEMP%` 下的 `filesync-*`）。

## 17. 2026-12-12：T1.5 回收区与版本区（含空目录回收）

### 17.1 回收区布局与状态目录落位门禁（T1.5-1）

- 新增 `RecyclePath`（Abstractions）：回收区命名空间路径 `<yyyyMMdd>/<OperationId>/<原名>`，与端点根下的相对路径**不是一回事**，混用会串目录；校验：日期桶必须 8 位数字、OperationId 只能字母数字与 `-_`、原名必须是单级合法文件名（拒绝含分隔符）。
- 新增 `StateRootGuard`（Abstractions）+ `RecycleLayout`（Storage）：回收区落在**任务数据目录**内 `<state>/recycle/...`（与端点同卷、同端点），**不在同步 root 里**（避免被同步到对端、也不污染用户目录视图）；**F15 落地**：任务数据目录与同步 root 任一方向重叠 → `EnsureNotOverlapping` 抛错拒绝运行，`WindowsFileSystemEndpoint.CreateProbed` 传入 state root 时强制校验；端点新增回收原语（移入 / 移出 / 查询 / 建占位目录 / 非递归删空目录 / 删条目 / 流式枚举）；新增能力标志 `EndpointCapabilities.EmptyDirectoryRecycle`，由能力探测实测：非递归删除空目录成功 + 非空目录被拒且内容不受影响。

### 17.2 文件删除协议（T1.5-2）

- 执行顺序固定为：**入回收区 → journal 记 `OperationRecycled` → 确认正式路径已消失 → `OperationCompleted` → `TombstoneRecorded` → 推进基线墓碑**；移入回收区是同卷改名（不是复制、不是立即永久删除），回收对象必须先验证存在才写 `Recycled`；端点未配置回收区时**拒绝删除**（没有回收区就等于永久删除）。
- 失败语义：回收区满 / 回收失败 → 删除失败、源文件原封不动、不写 `Recycled`、不写墓碑、基线不推进；**留给 T1.6 的恢复语义（文件删除）**：只有 `Prepared` → 源文件仍在则重放整个删除，源文件已不在且回收区也无 → `RecoveryRequired`；`Prepared` + `Recycled`（无 `Completed`）→ 内容已在回收区，确认正式路径已空 → 补记 `Completed` + 墓碑（幂等）；`Completed` 但基线未更新 → 只补基线墓碑。

### 17.3 目录删除协议（仅空目录回收）（T1.5-3）

- **只允许“仅空目录移入回收区”，绝不递归删除**：端点必须声明 `EmptyDirectoryRecycle` 能力，否则直接拒绝（不得用递归删除降级）；执行顺序：能力门禁 → `OperationPrepared` → 复核目标仍是目录且**确实为空** → 建本次操作唯一的回收占位目录 → `OperationRecyclePlaceholderCreated` → 非递归删除源空目录 → `OperationSourceRemoved` → `OperationCompleted` → `TombstoneRecorded` → 推进**目录墓碑**（Kind=Directory、无指纹）。
- 失败语义：目录非空（含未知/冲突子项）→ 拒绝且**不动任何内容**、不产生占位；同路径是文件 → 拒绝；源目录移除失败 → 只清理**本操作创建的空占位**（可证明归属），源目录保持原状；**留给 T1.6 的恢复语义（目录删除）**：只有 `Prepared` → 源目录仍在且为空则重放，源目录已不在且无占位 → `RecoveryRequired`；`Prepared` + `RecyclePlaceholderCreated`（无 `SourceRemoved`）→ 源目录仍在且为空则重放移除，源目录不在则补记 `SourceRemoved` + `Completed` + 墓碑，源目录非空 → `NeedsAttention`（不得删）；`SourceRemoved` 但无 `Completed` → 补记 `Completed` + 目录墓碑（占位目录就是回收对象）。

### 17.4 删除排序与基线归并（T1.5-4）

- 删除序：**文件先于目录、子目录先于父目录**；计划里已经是这个顺序（T1.4 的目录删除段），Executor 严格按计划顺序执行，测试用 journal 的 `OperationCompleted` 顺序验证；**发现并修掉一个真实缺陷**：基线合并是「旧基线 + 变更」两条有序流的线性归并，要求变更严格按路径递增；但删除的执行序（文件先、目录后序）**不是**路径序，目录删除一旦真的推进基线，变更索引就会乱序 → 索引读取直接报错；修法：Executor 把基线变更先送进**有界外部排序**（复用扫描器那套「缓冲 + 溢写段 + 多轮归并」），排成路径序后再写临时索引、再合并发布，内存占用与计划规模无关；同路径多条变更保留最后一条（与归并的“变更优先”一致）。

### 17.5 容量与保留双阈值清理（T1.5-5）

- 策略：字节上限（`MaxBytes`）+ 保留天数（`RetentionDays`）**双阈值**，另有 `MaxEntriesPerRun` 限制单次工作量，清理可整体关闭（可暂停）；清理顺序：超期条目到期即删，总量仍超上限时按**最旧优先**继续删未过期条目，因此端点必须按“由旧到新”枚举回收区（日期分桶是 `yyyyMMdd`，字典序即时间序）；**误删保护**：仍被 Operation 引用的条目一律不删（引用集来自 journal 里“已 `Prepared` 但未 `Completed`”的在途操作，由执行器自动收集）；清理可审计：每删一条写一条 `RecycleEntryPurged` 记录（载荷含 OperationId、回收路径、字节数）；清理是流式的（两遍：先统计总量，再按序删除），内存与回收区条目数无关。

### 17.6 删除熔断（T1.5-6，FR-05）

- 执行前先流式统计计划的删除规模（总数 + 删除数），超阈值就**拒绝整个计划**：什么都不执行、journal 一条不写，返回 `RequiresConfirmation = true` + 拒绝原因；双阈值：绝对数 `MaxDeleteItems`（默认 1000）+ 比例 `MaxDeleteRatio`（默认 0.3）；比例熔断有下限 `MinDeleteItemsForRatio`（默认 10），因为删 1 个文件也是 100%，小规模删除不应被拦住，而真正的批量误删一定同时超绝对数阈值；用户确认后 `DeleteFuseConfirmed = true` 解除熔断。

### 17.7 目录删除崩溃窗口（T1.5-7）

- 目录删除的两个崩溃窗口都有自动化证据，journal 状态对 T1.6 可恢复：源目录已删但 `OperationSourceRemoved` 未写成 → 恢复器凭“源目录不存在 + 占位目录存在”判定已完成；`OperationSourceRemoved` 已写但 `OperationCompleted` 未写成 → 恢复器只需补记完成与墓碑；两种情况下回收占位目录都保留（它是回收证据），源目录内容不受影响。

### 17.8 收口状态与能力声明

- **本轮本地提交**（分支 `wip/t1-5-recycle`，**未推送**）：`f8e8425`（半成品基线）→ `81e0ae4`（测试跟随接口）→ `1382978`（T1.5-1）→ `55266f2`（T1.5-2）→ `c525487`（T1.5-3）→ `cbd76cc`（T1.5-4）→ `75bc82c`（T1.5-5）→ `0d04915`（T1.5-6）→ `e0d0f0f`（格式修正与清理）→ 收尾文档提交；本地门禁：Build 0 warning / 0 error；Test **368 项**（361 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项全通过；新增测试 47 项（321 → 368）。
- **范围与能力声明（可对外说）**：本轮对应 `docs/任务计划.md` T1.5 七条 DoD，不做 T1.6 恢复器、不做版本区多代保留、不做 UI；✅ 目录创建（空目录/嵌套目录）可事务执行且幂等；✅ 文件删除先入回收区再删正式路径，可回溯、可重放；✅ **仅空目录**可移入回收区并推进目录墓碑，非空目录一律拒绝且不动内容；✅ 回收区支持字节上限 + 保留天数双阈值清理，被在途操作引用的条目不删；✅ 删除熔断（比例/绝对数双阈值）可拦住批量误删；❌ 目录删除的**崩溃恢复**仍未实现（T1.6，本轮只保证 journal 状态可恢复，不做恢复器）；❌ 回收区“查看/定位/还原”的产品界面未做（阶段 4）；❌ 版本区多代保留未做（首版只留最近一份旧版本）；本轮未创建任何持久临时目录，外部排序段与基线变更索引都在计划文件旁、用完即删。

## 18. 2026-12-12：T1.6 启动恢复器（Recovery）

### 18.1 恢复器骨架与证据链（T1.6-1）

- 新增 `src/FileSync.Engine/Recovery/*`（新模块内，不越层）：`RecoveryJournalIndex`（重放 journal，按「记录块」重建**未完成**操作，遇到终态记录立即丢弃 → 内存与 journal 总长度无关，只与「同时未完成的操作数」相关）、`RecoveryEvidenceCollector`（采集正式目标 / 临时文件 / 回收区旧版本 / 源端，每项带长度与完整 SHA-256；临时文件路径缺失时按命名约定在目标同目录找回 `TemporaryFileNaming`）、`RecoveryDecider`（**纯函数**判定表，规范 §5 七行，输入证据输出判定，不做任何 I/O → 每行可单独用测试钉住）、`StartupRecovery`（编排：journal 健康检查 → 取证 → 判定 → 执行 → 幂等推进 Base）。
- journal 操作载荷补字段 `ExpectedTargetHash` / `ExpectedTargetLength` / `TargetExpectedToExist`（恢复器判断「正式目标仍符合预期旧状态」的依据）；新增 `StateRecordType.RecoveryResolved` / `RecoveryRequired`（**追加在末尾，既有数值不变**）→ 恢复可重复执行（第二次启动无动作、无重复写入）；新增 `src/FileSync.Storage/Journal/JournalStateStore.cs`（真实 journal 上的 `IStateStore`：追加接续序号、尾部半写按截断规则处理、中间损坏停机）。

### 18.2 七行判定表逐行落地（T1.6-2 ~ T1.6-7）

- 七行判定（枚举 → 动作，测试 ✔）：目标 == 新内容、未记 `TargetCommitted` → `AlreadyCommitted`（补记 `TargetCommitted`/`Completed`/`BaselineUpdated` + 幂等推进 Base）；临时文件完整、目标仍为旧版 → `ReplayCommit`（重放提交阶段，**含旧目标入回收区**）；临时文件不完整、目标仍为旧版 → `DiscardTemporaryRetryable`（删除临时文件 + `Retryable`）；目标不等于新旧任一版本 → `TargetChanged`（停手，标记需要重扫）；旧版已入回收区、新版未提交 → `ReplayCommitAfterRecycle`（校验回收版本后继续提交；失败回滚旧版本，不留空目标）；源端已变、临时文件与预期不符 → `DiscardTemporaryRescan`（丢弃临时文件 + 标记重扫）；journal 损坏且证据不足 → `RecoveryRequired`（停手，禁止猜测；中间损坏时**一条记录都不再写**）。
- 关键理由：行 2 用产品自己的 `CommitProtocol` 重放（内部必然先「旧目标移入回收区」再改名 → **旧版本不会被静默覆盖丢失**，实验八结论 1）；行 5 回滚失败则判 `RecoveryRequired`（正式路径为空、旧版本仍在回收区，必须人工处理）→ 不留空目标；行 3 / 行 6 一律**不提交半截文件**（要么删除，要么整体提交）；Base 推进**幂等**（推进前先读 Base，已是期望内容不再重复写）；端点不可达（`EndpointUnavailable`）不判「文件不存在」：不动任何东西，等下次启动。

### 18.3 目录与删除类操作的恢复判定（T1.6-8）

- 目录创建：目标已是目录 → 补记完成并推进目录基线；目标尚不存在且源目录仍在 → 幂等补建；源目录已不在 → 判重扫。目录回收（**仅空目录**）：源目录已删 → 补记 `SourceRemoved`/`Completed`/目录墓碑；源目录仍在 → 先复核**确实为空**（非空一律拒绝，绝不递归删除），再补建唯一回收占位并删除空目录。
- 文件删除：回收区里有旧版本且正式路径已消失 → 补记 `Recycled`/`Completed`/墓碑；正式路径仍在且内容仍是预期旧版本 → 补删一次；回收区里没有旧版本 → 不凭猜测删除，判重扫。KeepBoth 冲突副本：旧文件被改名到冲突副本后崩溃 → 正式路径为空，按「冲突副本里是不是预期旧版本」判定：能继续提交就继续提交，不能就把它搬回正式路径（不留空目标），为此 journal 载荷新增 `AlternateTargetPath`；载荷损坏的操作记录（行 7 的另一半）无法归属到具体操作 → 计入「需人工恢复」，既不猜测也不做任何自动处置。

### 18.4 崩溃注入验收（T1.6-9）

- 崩溃注入方式沿用实验八：**标记文件 + 父进程强杀**（`Kill(entireProcessTree: true)`），**不使用 `Environment.FailFast`**（交互式 Windows 会弹「已停止工作」对话框把实验卡死）；新增 `tests/FileSync.CrashWorker`（独立工作进程）与 `tests/FileSync.Tests/RecoveryCrashTests.cs`；四个注入点用真实 NTFS + 真实 journal + 产品 `Executor`，不是手工摆状态。
- 四个注入点（崩溃后状态 → 恢复判定）：临时文件刚创建（临时文件存在但没内容、目标仍是旧版 → 行 3 删临时文件 + Retryable）；提交意图已落 journal（临时文件完整、目标仍是旧版 → 行 2 重放提交阶段，旧目标入回收区）；旧目标已入回收区（正式路径为空、旧版本在回收区 → 行 5 校验回收版本后继续提交）；新版本已就位但未记 `TargetCommitted`（正式路径已是新内容 → 行 1 补记 + 幂等推进 Base）。另有一项「恢复可重复执行」验收：恢复跑第二遍**没有待恢复操作**，journal 不再追加记录、Base 不再重写（逐字节比较 Base 文件确认）；「临时文件刚创建」这一档还验证了 journal 的 `TempCreated` 记录还没落盘时，恢复器仍能按临时文件命名约定找回临时文件并删掉它（半截文件绝不留在正式路径上）。

### 18.5 收口状态与能力声明

- 本地提交（分支 `main`，**未推送**）：`68ddfb0`（七行判定表 + 证据采集 + 幂等 Base 推进）→ `c86f7d3`（崩溃注入验收 + 恢复幂等）→ `be12cee`（载荷损坏判定 + KeepBoth 冲突副本恢复）。
- 本地门禁：Build 0 warning / 0 error；Test **394 项**（387 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项全通过。新增测试 26 项（368 → 394）。
- 能力声明（可对外说）：✅ 崩溃后重启能把复制/覆盖操作收敛到确定状态（规范 §5 七行判定表逐行有测试，含真实崩溃注入）；✅ 恢复可重复执行：第二次启动无动作、无重复写入；✅ 目录创建、**仅空目录**回收、文件删除的崩溃恢复判定已落地（恢复绝不递归删除目录）；✅ journal 尾部半写按截断规则处理并记录损坏位置，中间损坏 / 序号不连续一律停机（一条记录都不再写）；✅ 端点不可达不会被当成「文件不存在」（不动任何东西，等下次启动）。❌ 孤儿临时文件清理与隔离区未做（T1.7）：恢复器只判定归属，不清理无主文件；❌ 恢复阶段尚未接入 Host 启动流程（T1.13）：本轮交付的是引擎级恢复器 + 判定表。
- 接线约定：任务启动顺序必须是「`StartupRecovery.RecoverAsync` → 监控 → 新计划」，且 `RecoveryReport.CanStartMonitoring` 为 false（journal 损坏或存在人工恢复项）时不得启动监控与新计划。

## 19. 2026-12-13：T1.7 孤儿临时文件清理与隔离区

### 19.1 五个确认条件与判定顺序（T1.7-1）

- 规范 §6 的红线：**禁止启动时无条件删除所有 `.filesync-tmp` 文件**；五个条件必须**同时**成立才允许删除：① 文件名能解析出 TaskId/OperationId（`TemporaryFileNaming.TryParse`，不是本工具的文件 → **完全不动**）；② 不存在仍有效的 Operation 引用（journal 里该 Operation 已终结 `Completed`/`RecoveryResolved`；在途 → **保留**，待人工恢复 → **保留**（是证据））；③ 没有有效任务租约或文件句柄（`ILeaseProvider.QueryAsync` + 端点独占打开探测；租约有效 / 被占用 / **无法判断** → **保留**）；④ 不是用户手工创建的同名文件（该 OperationId 必须是本工具 journal 里出现过的，找不到 → 归属存疑 → **移入隔离区**）；⑤ 可证明它是孤儿（依据状态日志操作已终结，没有终结记录 → **移入隔离区**）。
- 「无法判断」一律按「不满足」处理：**宁可留，不可错删**；判定顺序：文件名 → 归属（journal）→ 在途 → 人工恢复态 → 终结 → 租约 → 句柄 → 删除。新增端点原语 `GetUsageStateAsync`（`NotInUse` / `InUse` / `Unknown`）：Windows 端点用**独占打开**探测（成功=没被占用，共享冲突=被占用，权限不足=Unknown）；租约提供方为 null 表示「本次运行不使用租约」（单客户端模式），此时租约条件视为已确认不成立；多客户端模式必须传入，否则可能在别的实例正在工作时删掉它的临时文件。

### 19.2 隔离区（T1.7-2）

- 布局：`<state>/quarantine/<yyyyMMdd>/<OperationId>/<原名>`（与回收区同构，但语义不同：回收区放「已确认删除的旧版本」，隔离区放「归属存疑的临时文件」）；隔离区在**任务数据目录**里：不会被同步到对端，也不会出现在用户的同步目录中；与端点同卷，移入走同卷改名。
- 每个隔离文件旁边写一份 `.quarantine-meta.json`：**原路径 + 原因 + 操作编号 + 时间 + 长度**；journal 里另写一条 `TemporaryFileQuarantined` 审计记录（载荷含原路径、原因、隔离路径）；隔离区里的文件**永远不会被自动删除**，等人工判断。

### 19.3 启动顺序与报告（T1.7-3 / T1.7-4）

- 新增 `StartupSequence`（`src/FileSync.Engine/Cleanup/`）：**恢复 → 清理 → 监控/新计划**；恢复未收敛（journal 损坏 / 需人工恢复）时**不做清理**，更不启动监控与新计划；清理在恢复判定之后：恢复仍在引用（或无法收敛）的操作，其临时文件一律保留；清理本身可重复执行：没有候选文件就什么都不做（第二次启动零动作、零写入）。
- 结构化报告 `TemporaryFileCleanupReport`：扫描数（扫到的全部文件）、临时文件候选数、删除数、隔离数、保留数、跳过数（本次配置不允许处理）、删除字节数、按原因分类的统计（`NotTemporaryName` / `UnknownOperation` / `LiveOperation` / `ManualRecoveryPending` / `TaskLeaseActive` / `FileInUse` / `UsageUnknown` / `DeleteFailed` …）、有界的逐条明细、诊断信息 —— 供 Host/CLI 与 UI 使用（UI 属阶段 4）。

### 19.4 收口状态与能力声明

- 本地门禁：Build 0 warning / 0 error；Test **409 项**（402 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项全通过。新增测试 15 项（394 → 409）。
- 能力声明（可对外说）：✅ 孤儿临时文件可安全清理：五条件缺一不可，证据不足一律不删；✅ 归属存疑的临时文件进隔离区并留原路径与原因，人工可回溯；✅ 用户手工创建的同名文件受保护（名字不合约定 → 完全不动；名字合约定但来源不明 → 隔离而非删除）；✅ 清理与恢复的先后顺序已固定（恢复 → 清理 → 监控/新计划），重复执行幂等。❌ 隔离区的人工处理界面未做（阶段 4）；隔离区条目不会自动清理（等人工判断）。❌ 清理尚未接入 Host 启动流程（T1.13 接线）。

## 20. 2026-12-13：T1.8 扫描 checkpoint 续扫 + T1.9 本地端到端

### 20.1 交付内容

- **T1.8 续扫**（`ScanCheckpoint` / `Scanner` / `ScanStreamMerge` / `ScanIndexSegmentMerger`）：checkpoint 载荷含已完成目录前缀、未完成目录链（interruptedChain）、枚举失败目录（FailedDirectories）、归并边界（mergeBoundary）、最后枚举成功目录、已完成目录计数、epoch、端点标识；续扫复用规则三层：①已完成前缀里「子树真正走完」的目录；②旧索引里「整棵子树都严格早于归并边界」的目录；③未完成链与失败目录**一律重走**（未观察到 ≠ 不存在）。
- 合并：旧索引前缀 + 新枚举流经 `ScanStreamMerge` 严格有序合并，再交给 `ScanIndexSegmentMerger` 落盘；`IsComplete` 只在「无失败目录 + 无未完成链 + 合并校验通过」时为 true；epoch：跨 epoch 续扫会开始新 epoch 并记住被打断的 epoch；索引格式版本 2（v1 仍可读，更高版本拒绝）。
- **T1.9 本地端到端**（`SyncEngineEndToEndTests`，`Category=IntegrationTests`，11 个用例）：预览零写 → 执行 → 基线提交 → 二次同步零差异；空目录/嵌套空目录双向创建与传播；单侧增删改一轮收敛；B 侧删除回传；目录变空后可删；目录树删除（文件走回收区 + 目录仅在空时移动）；目标侧非空目录保护；双侧并发改 KeepBoth；文件↔目录冲突停子树；不完整扫描不推进基线、不删除。

### 20.2 收口时修掉的真问题（agent 中途被限流、由监督者接手完成）

- **坑 1 排序段文件泄漏**：现象 `BuildFrameAsync` 把 `DirectoryChildSorter` 丢在局部变量里，枚举成功路径无人 Dispose，`run-*.tmp` 永久留在 spill 目录（宽目录 + 低内存必现，`Scan_Leaves_No_Spill_Files` 直接红）；根因 持有临时资源的对象没有挂到有明确生命周期的宿主上（局部变量在异常路径之外等于永久泄漏）；对策 排序器挂到目录帧（`Frame.Sorter`），由 `Frame.DisposeAsync` 统一收尾，成功/取消/失败三条路径都不漏删。
- **坑 2 复用候选漏判**：现象 只看「checkpoint 前缀的后一项」判断子树是否走完，遇到有兄弟子目录的路径（`a/b`、`a/c`）会误判「没走完」续扫白扫，同时「末项永不算」会把已经整段完成的兄弟分支白丢；根因 前缀判定口径本身错；对策 改为「最后一项是否仍落在候选子树内」，另加磁盘侧扫描（`FindCompleteSubtreesBeforeAsync`，栈深 = 目录深度）找「整棵子树都早于边界」的目录作为第二批复用候选。
- **坑 3 checkpoint 同源校验过严**：现象 原来要求「最后枚举成功的目录 == 归并边界」，而中断点与最后成功目录本就不同 → 合法 checkpoint 全被判为不可信、续扫直接失效；根因 校验用了等号；对策 改为「必须严格早于边界」（前序序比较）。
- **坑 4 用例基准错误**：现象 `Wide_Tree_Interrupted_Mid_Directory_Sorts_Resumed_Directory` 手写期望 46，而该树实际 51 条（45 文件 + 6 目录）——测试自己先错；对策 改为与「同一棵树干净全扫」逐条比对，不再手写常量。

### 20.3 收口状态

- 本地门禁：Build 0 warning / 0 error；Test **457 项**（450 通过 / 7 SMB 跳过 / 0 失败）；提交序列：`af6edb0` → `7bfd4c0` → `1b02116` → `8d826d4` → `345d5c2` → `35a872e`（T1.8）→ `c799beb`（T1.9）→ `c009b74`（收口修正）。
- 能力声明：✅ 扫描可中断可续扫，已完成子树不重复枚举，续扫结果与一次扫完逐条一致；✅ 索引格式版本化（v1 可读、v2 当前、更高版本拒绝），跨 epoch 续扫有明确上报；✅ 本地 NTFS 上 TwoWay 全链路可跑通（预览、执行、基线、二次零差异）。❌ 随机模型与故障注入矩阵（T1.10 / T1.11）未做；SMB/NAS 端到端仍待阶段 2。

## 21. 2026-12-13：T1.10 端到端随机模型（性质 1–6）

### 21.1 交付

- `tests/FileSync.Tests/SyncRandomModelTests.cs`（`Category=IntegrationTests`）：真实 NTFS 双临时目录 + 真实 `WindowsFileSystemEndpoint`，随机生成 A/B 用户操作（创建 / 修改 / 删除 / 重命名 / 双侧并发改 / 空目录增删），随机注入三类故障（扫描中断 / 写失败 `PermanentIo` / 中途断电），默认 6 轮 × 1–4 个操作；种子可复现：`FILESYNC_MODEL_SEEDS=1,2,3` 环境变量，失败时打印种子 + 完整操作序列 + 两端最终状态；默认种子 1..4（CI 约 15 秒），本地扫 `1..40` 约 2 分钟。
- 六条性质的断言口径（本轮最值得记住的部分）：①**不静默不一致**（而不是"必须完全一致"）—— 两端每个差异都必须出现在「计划条目 / 需人工处理 / 执行失败项」里，一侧删一侧改、非空目录删除这类本来就该停下来的状态硬压成"一致"反而是数据损失；②冲突两份内容都要能在 A / B / 回收区 / 隔离区找到，**用户后来亲手改掉的那份除外**（模型记录 `_userReplaced`，否则会把正常操作误判成丢失）；③扫描被打断的轮次，任何一侧都不许有文件消失；④幂等只在"已完全收敛"时断言，还存在待人工处理的项时"再跑一轮有计划"是正确行为；⑤断电后重启：恢复要么收敛，要么明确 `RecoveryBlockedException`（人工恢复态）；⑥模型写过的、用户没删过的内容必须仍能在某处找到。

### 21.2 顺手修掉的真问题

- **冲突副本命名冲突**（随机模型 seed 21/22 捕获）：现象 KeepBoth 的副本路径固定为 `<名>.filesync-conflict-<side>`，同一路径第二次冲突时第一份副本还在 → 该项永远失败，「计划里一直挂着一条失败项」而数据依旧不一致；根因 命名没有代数位；对策 `ReservedPaths.ConflictFileName(name, side, ordinal)`，第 1 代与原命名完全一致，执行器在落点被占用时按 2、3、4… 递增找空位（上限 64，超限报失败交人工），绝不覆盖已有副本。

### 21.3 收口状态

- 本地门禁：Build 0 warning / 0 error；Test **466 项**（459 通过 / 7 SMB 跳过 / 0 失败）；随机模型 40 种子连续两轮全绿；提交：`2e316e4`（冲突副本命名修复）→ `e5483d3`（随机模型）。
- 能力声明：✅ 随机操作序列下六条性质成立（本地 NTFS、KeepBoth、TwoWay）；✅ 三类故障（扫描中断 / 写失败 / 断电重启）都能被安全承接，不产生静默不一致。❌ 随机模型尚未覆盖 SMB/NAS（阶段 2）、尚未覆盖目录级 KeepBoth 与租约竞争（T1.11 起）。⚠️ 遗留债：永久失败的目录删除项会在每轮重复出现在计划里（能被看到，但会反复重试），建议在 T1.11 里加"连续失败 N 次后降级为需人工处理"的策略。

## 22. 2026-12-13：T1.11 故障注入矩阵 F01–F16（本地部分）

### 22.1 盘点与矩阵报告（子项 T1.11-1）

- 产出 `docs/故障注入矩阵.md`：F01–F16 一行一个场景，列出**注入点 / 用例全名 / 通过标准 / 当前结论 / 归属阶段**；注入方式统一成三类，全部在测试侧：跨进程强杀（标记文件 + 父进程强杀）、进程内端点装饰器、文件系统事实注入；复核过一条硬约束：`src/**` 里没有任何 `Environment.GetEnvironmentVariable` / `FailFast` 之类的测试分支，生产代码确实没有测试专用钩子（报告 §6.3 把这条写成了可核对的断言）。
- 盘点结论（逐条对着测试文件核过用例全名，不写"大概有"）：**已覆盖 7 条** F02（提交后未记 Base）、F03（journal 尾部截断 / 中间损坏）、F06（KeepBoth）、F11（名称 / 类型冲突）、F15（数据目录落在同步 root 内）、F04 的本地语义（不完整扫描不产生删除）；**部分覆盖 3 条** F07（判定层有、端到端保留行为缺）、F12（提交协议层有、"磁盘满发生在复制中途"缺）、F14（1 万 / 10 万已有，10 万规模的显式用例与内存曲线没落到报告）；**缺口 3 条** F01（复制 1% / 50% / 99% 被杀）、F08（size/mtime 不变但中间字节变了）、F09（目录 mtime / 条目数不变但子文件内容变了）；**阶段 2/3 共 5 条** F04（NAS 侧）、F05、F10、F13、F16 —— 报告里逐条写清"为什么本地跑不了 + 归属哪个任务"。

### 22.2 F01：复制 1% / 50% / 99% 时杀进程（子项 T1.11-2）

- **注入点扩展**：`FileSync.CrashWorker` 新增 `CopyProgress` 注入点与 `--progress <1..100>` 参数，临时文件的写流被换成"写到字节预算就停住"的流（`ProgressTripStream`）。**踩坑**：复制循环一次写 128 KiB（`ContentDigest.BufferSize`），"复制到 1%"如果按"写完一个缓冲区就停"实现，实际已经写了 6.25%，注入点等于"复制刚开始"，根本测不出中途崩溃 → 必须精确到字节：只写预算内的部分（`buffer[..remaining]`），写满即停；**另一个坑**：停住前必须 Flush（父进程强杀等价于"进程被杀"而不是"机器断电"，数据还在操作系统页缓存里，但不 Flush 的话文件长度可能还没更新，断言会飘），父进程要等标记文件**内容可读**再强杀（标记文件本身也是一次写）。
- **断言口径**（四步，别只写"没崩"）：①崩溃瞬间正式路径上是**完整的旧版本**（不是复制了一半的新内容）；②半截内容只在临时文件里，且字节数正好是 P%（证明注入点真的在"复制到 P%"）；③重启恢复判 `DiscardTemporaryRetryable`，临时文件被删，正式目标不动，Base 不推进；④再跑一轮目标收敛到新内容，**旧版本进了回收区**（不得静默丢失）。**顺手统一了注入基础设施**：抽到 `tests/FileSync.Tests/CrashInjectionSupport.cs`（`CrashTestWorkspace` / `CrashWorkerRunner` / `CrashRecovery`），恢复器用例（T1.6）与故障注入用例（T1.11）共用同一套现场与同一条强杀路径。门禁：Build 0 warning / 0 error；Test **469 项**（462 通过 / 7 SMB 跳过 / 0 失败）。

### 22.3 F07 / F08 / F09 / F12：内容类与写失败场景（子项 T1.11-3）

- 四条都是**真实 NTFS 双目录 + 真实端点 + 真实引擎**的端到端用例（`FaultInjectionTests`）：**F07**（一侧删、一侧改）判定为「删除/修改冲突」后引擎停手 —— 修改版一字不差仍在原处，删除侧**不被凭空造回来**（引擎不得猜），且该路径必须出现在 `Plan.AttentionPaths` 里（不许"静默"）；**F08**（size/mtime 不变、内容变）用例先把长度与 mtime **还原成原值**再跑同步，对端仍被更新 —— 证明判定走的是完整指纹，不是长度或时间戳。
- **F09**（目录 mtime / 条目数不变、子文件内容变）用例先把子文件与**目录**的 mtime 都还原、再断言目录条目数仍为 1，然后跑同步 —— 子文件的变化仍然被发现（扫描器当前根本没有"按目录 mtime 跳过"的逻辑，这条用例把该性质钉死，将来谁想加这个优化就会先红在这里）；**F12**（磁盘满）给目标端套 `DiskFullEndpoint` 装饰器（临时文件写一半抛 `PermanentIo`）—— 旧版本仍在正式路径上、Base **不推进**（摘要仍是旧内容的）、journal 里有可追溯的恢复记录、且后续启动恢复能把它收敛为"可重试"而不是"要人工恢复"；**踩坑**：给**目录**设置 mtime 不能用 `File.SetLastWriteTimeUtc`（它按文件打开目录，Windows 直接 `UnauthorizedAccessException`），要用 `Directory.SetLastWriteTimeUtc`。门禁：Build 0 warning / 0 error；Test **473 项**（466 通过 / 7 SMB 跳过 / 0 失败）。

### 22.4 F14：10 万文件扫描，内存有界 + 结果完整（子项 T1.11-4）

- 用例：`ScannerMemoryTests.Fault_F14_十万文件扫描_内存有界且结果完整可验证`（合成端点 200 目录 × 500 文件），钉两件事：**有界**（文件数 ×100 后存活堆增量仍在同一量级）、**完整**（观测条目数与索引条目数都是 100,200）。
- **测量口径的坑**：测的是「扫描前 / 扫描后 `GC.GetTotalMemory(forceFullCollection: true)`」的差值，扫描期间 GC 回收的垃圾比新分配的多时，差值会是**负数**（实测 -123 KB ~ -33 KB）；这类噪声与文件数无关，所以不影响"有界"这条结论，但写报告时必须说清楚，否则看起来像"内存变负了"。实测曲线（已写进 `docs/故障注入矩阵.md` §5.1）：1 千文件 +209 KB / 1 万文件 -123 KB / 10 万文件 +120 KB（连续三轮，量级稳定在百 KB 级），与实验七（1 万 → 100 万文件，443 KB → 451 KB）形状一致。**边界**：绝对内存上限（Working Set / Private Bytes / 100 万文件 / 固定基准机）属 T1.12，本轮只证"形状"，报告里明确写了"不得当作达标结论"。门禁：Build 0 warning / 0 error；Test **474 项**（467 通过 / 7 SMB 跳过 / 0 失败）。

### 22.5 遗留债：连续永久失败 → 降级为需人工处理（子项 T1.11-5）

- **问题**（WORKLOG §21.3 记的债）：永久失败的目录删除项会在**每轮**重复出现在计划里，反复重试既没意义，又把真正要人处理的问题淹没在日志里。**做法**（实现侧，规范不改）：新增 `src/FileSync.Engine/State/PermanentFailureLedger.cs`——一个**独立文件**的连续失败台账（`<data>/failures.json`），键格式 `side|action|path`；N = 3（`DefaultMaxConsecutiveFailures`），同一键成功执行过一次即清零；达到 N 后**计划器不再把该路径放进计划**（不再每轮重试），改列入 `PlanSummary.AttentionPaths`（必须明确报出来，不许静默）。
- **只记能分类的永久失败**：`RetryClass.Permanent` 且错误分类不是 `Unknown`（瞬时失败如端点不可达 / 超时 / 共享冲突本来就该重试；`Unknown` 说明判断不出是不是暂时问题，证据不足就不降级 —— 和"不猜"是同一条原则）。**为什么不写 journal**：`OperationFailed` 不是恢复器的终态记录，往 journal 里追加会让恢复器把这些操作当成"未完成操作"反复接管（实测会把启动序列卡住）；台账是纯旁路状态，文件损坏时按空台账处理（宁可多试几次）；人工清账用 `PermanentFailureLedger.ClearAndSave(key)`（Host/UI 恢复中心在 T1.13 / 阶段 4 暴露）。**测试**（11 项）：`PermanentFailureLedgerTests`（8 项：计数递增、成功清零、达到阈值才抑制、侧/动作互不干扰、落盘重读一致、人工清账、文件损坏降级为空台账、键格式与侧口径）、`PlannerTests.Planner_SkipsSuppressedPaths_AndReportsThemForManualAttention` / `PlannerTests.Planner_KeepsOtherPathsWhenOneIsSuppressed`（被抑制的键不进计划但进"需人工处理"，且**只影响那一个路径**）、`FaultInjectionTests.遗留债_连续永久失败的目录删除项_三次后降级为需人工处理且不再每轮重试`（端到端：前三轮每轮都失败且每轮都在计划里，第四轮不再进计划、路径进 `AttentionPaths`，台账里记着 3 次，清账后重新回到计划里 —— **降级不是死路**）。**踩坑**：注入端点的 `DeleteEmptyDirectoryAsync` 失败后，恢复器会在下一轮启动时**再试一次**删除（这是既有行为：未完成操作会被恢复器接管），用例因此用"每轮都失败"的装饰器，并断言的是"计划里还有没有这一项"，而不是"执行了几次"。门禁：Build 0 warning / 0 error；Test **485 项**（478 通过 / 7 SMB 跳过 / 0 失败）；随机模型 40 种子连续两轮全绿（新增的降级策略没有把随机模型搞红）。

### 22.6 T1.11 收口状态

- 本地门禁：Build 0 warning / 0 error；Test **485 项**（478 通过 / 7 SMB 跳过 / 0 失败）；随机模型 40 种子连续两轮全绿；`dotnet format FileSync.sln --verify-no-changes` 干净（0 个文件需格式化）；提交序列：`5bc7306`（盘点 + 矩阵报告）→ `905ac01`（F01 + 注入基础设施统一）→ `c433ec1`（F07 / F08 / F09 / F12）→ `4855c18`（F14）→ `7fa7dbd`（连续失败降级，清 §21.3 遗留债）；**报告与代码一致性**：矩阵报告 §2 / §4 / §6.5 里出现的每个用例全名都逐条 grep 过（类名 + 方法名能在 `tests/FileSync.Tests/` 里搜到）——写错用例名等于没有覆盖。
- 能力声明：✅ 跨进程注入钩子可停在指定 Operation 状态（含复制进度百分比），统一"标记文件 + 父进程强杀"；✅ 阶段 1 本地可跑的 F01 / F02 / F03 / F04（本地）/ F06 / F07 / F08 / F09 / F11 / F12 / F14 / F15 全部有自动化用例；✅ 永久失败的路径不再每轮重复出现在计划里（连续 3 次后降级为需人工处理，人工清账可恢复）。❌ F04（NAS 侧）/ F05 / F10 / F13 / F16 未做：需要真实 SMB、租约实现、事件队列 —— 归属阶段 2/3，报告 §3 已写清每条"为什么本地跑不了 + 归属哪个任务 + 触发条件"，不用本地假端点的结果冒充。⚠️ 100 万文件规模与绝对内存上限未做（T1.12 口径）；本轮只证"内存不随文件数线性增长"这条形状。

## 23. 2026-12-13：.NET 8 → .NET 11 迁移（Phase A–D）

用户决定：**由 .NET 8 迁移到 .NET 11**（覆盖 `docs/` 里原有的 .NET 8 约束；规范文档本身不改）；执行依据是监督目录的 `migration-dotnet11-plan.md`（Phase A–F）。

### 23.1 提交序列

- 提交序列：`0422502`（Phase A：新增 `global.json`，SDK 11.0.101 / `rollForward=latestFeature`；CI 两个作业同时安装 8.0.x + 11.0.1xx；**TFM 不动**，先证「换 SDK 不换 TFM」本身是绿的）→ `b66a170`（Phase B：`Directory.Build.props`：`net8.0` → `net11.0`；`CrashWorker.csproj` 删掉重复的 TFM 行改为继承；`System.IO.Hashing` 8.0.0 → 11.0.1）→ 本次（Phase C/D：跨版本状态兼容用例 + 迁移报告 + 本文档）。

### 23.2 结果：编译与分析器零阻力

- 换 TFM 后 `dotnet build FileSync.sln` **0 错误 0 警告**，一条新 analyzer 规则都没冒出来（`TreatWarningsAsErrors=true` + `AnalysisLevel=latest` 本来是预期的主要阻力）；原因值得记下来：仓库没有用 `BinaryFormatter` / `System.Drawing.Common` / `AppDomain` / `Thread.Abort` / 动态反射序列化这些"迁移雷区"，原生面只有 user32 / gdi32 / kernel32 共 25 处 `DllImport`——这些签名跨版本稳定。
- **测试栈按「最小升级」原则没动**（`Microsoft.NET.Test.Sdk 17.11.1` / `xunit 2.9.2` / `coverlet 6.0.2` 仍工作正常）；只升了 `System.IO.Hashing` 到 11.0.1 与运行时对齐。

### 23.3 运行时行为验证（Phase D）

- 用例集合：`dotnet test --list-tests` 存档（`migration-baseline/tests-net8.txt`，485 项），net11 上 485 项逐条仍存在、无用例消失；功能：全量测试 Release 连跑两轮 → 489 项 = 482 通过 / 7 SMB 跳过 / 0 失败（489 = 485 + 新增 4 项跨版本用例），两轮一致；随机模型 `FILESYNC_MODEL_SEEDS=1..40` → 40 种子全绿（63 s），与 net8 结论一致。
- 内存（10 万条目扫描，`ScannerMemoryTests` 4 项）：同一 DLL 用 `vstest` 跑 3 次、采样 testhost `WorkingSet64` 峰值 —— net8：83.7 / 84.3 / 86.1 MB；**net11：84.1 / 83.3 / 82.6 MB** → 无回归（噪声内，中位数略低）；崩溃注入 F01（复制 1%/50%/99% 强杀）/ F02 / F03 等含在 485 项内全绿；格式门禁 `dotnet format FileSync.sln --verify-no-changes` 全仓干净 —— 钉住 SDK 后 §16.6 记的 3 个历史文件差异消失，说明那本来就是 SDK 浮动导致的规则差异。
- **内存测量口径**（写清楚免得被误读）：采样的是 testhost 进程 `WorkingSet64` 峰值，40 ms 一次；这是粗口径对照，不是 §5 六口径的完整报告，T1.12 仍要按规范补 Managed Heap / Private Bytes / Native / 句柄 / FSW 内核池。

### 23.4 跨版本状态兼容（M4，本次新增用例）

- 产品承诺「升级客户端不丢状态」，但「格式没变」只有拿旧版本写出的真实字节读一遍才算证明；做法：在 `.NET 8` 的 worktree（`0422502`，TFM 仍是 net8.0）里用**临时生成器**真实跑两轮同步（A 端 `readme.txt` / `docs/a.txt` / `docs/b.txt` / 空目录 `empty`，B 端 `only-b.txt` 第二轮被改），把生成的状态目录（journal / 扫描索引 / 基线 / 计划）提交为夹具 `tests/FileSync.Tests/Fixtures/net8-state/`（47 KB，去掉 recycle 目录）；生成器只存在于 net8 worktree，不进仓库，仓库里只留「旧版本写出的字节」和读它的用例。
- `CrossVersionStateTests`（4 项，`Category=IntegrationTests`）在 .NET 11 上验证：①夹具随测试输出一起落地（防止有人把 csproj 的 `Content` 项删了，用例静默不跑）；②基线索引 `snapshots/base.idx`：`Header.Version == 2`、footer 计数与枚举条目数一致、6 个条目路径与类型正确、`docs/a.txt` 长度 5 —— 长度/类型字段位置没漂移；③四份扫描索引 `scans/{a,b}/*.idx`：全部可读、校验通过、条目合计 ≥ 6；④`journal/state.log`：`ReplayAsync` 回放 ≥ 4 条、序号唯一且单调 —— 半条或 CRC 错会直接抛。

### 23.5 明确没做的事（避免误读为已完成）

- **TFM 仍写 `net11.0`（没有改成 `net11.0-windows`）**：迁移期不同时改 TFM 形状，平台校验留给后续单独一步；**`DllImport` 没有改 `LibraryImport`**：`Marshal.GetLastWin32Error` 语义要单独对照，按计划列为独立提交；**发布形态未定**（self-contained / single-file / AOT 都没做）：属计划 Phase E，需要干净机验证。
- **`.NET 11 的支持期**（STS，约 18 个月）未做产品决策：迁移完成 ≠ 发行基线确定，仍需在发布前确认；**真实 NAS / 100 万文件长稳**没做（本来就是阶段 2 / T1.12 的口径）。

### 23.6 踩坑

- ①**用 `-p:TargetFramework=net8.0` 造 net8 对照构建行不通**：全局属性不往 `ProjectReference` 传，引用项目仍是 net11 → `NETSDK1005` / "不能被指向 net8.0 的项目引用"；对策 用 `git worktree add --detach <旧提交>` 单独构建，这也正是本次生成跨版本夹具的方式。②**`ScanIndexReader.IsVerified` 要读完才算数**：打开后立刻断言 IsVerified 会假红（footer 计数与页校验在完整枚举后才成立），用例里的断言顺序因此是"先枚举、再校验"。③**取证式夹具的价值**：夹具一旦进仓库，就变成"存储格式向后兼容"的永久门禁；以后任何人改 `ScanIndexFormat` 都会在这里撞红，比写在文档里的约定可靠。

## 24. 2026-12-13：T1.12 低内存验收（1 万文件单规模）+ 池化复核与真 bug 修复

### 24.1 背景

- 上一轮（HEAD `082775d`）已经把低内存验收的**测量工具**落库（`tools/FileSync.Experiments memory-acceptance`，独立进程测引擎，六口径采样），但**引擎侧的低内存优化还没收口**，工作区里挂着四个未提交改动：`ContentDigest`（摘要缓冲与 `IncrementalHash` 改自建池）、`Executor`（复制缓冲改自建池）、`WindowsFileSystemEndpoint`（三处 `FileStream` 的内部缓冲从 128 KB 改成裸魔数 `1`）、`ProcessMemoryProbe`（线程数采样节流 + 采样与入列同一把锁）；本轮任务：复核这四个改动 → 跑一轮 1 万文件验收（用户明确不跑 10 万 / 100 万口径）→ 落文档 → 收口提交。

### 24.2 复核结论：抓到一个真 bug + 一处必须改的语义

- **真 bug（已修）：`IncrementalHash` 池化会把「脏哈希器」放回池里** —— 现象 原实现在 `finally` 里无条件 `ReturnHash(hash)`，而 `GetHashAndReset()` 只在**正常读完**时才执行，取消或 IO 失败时哈希器里残留半截数据；根因 复用对象回池前未确认已复位；后果 下一个文件算出来的摘要是「上一个文件的半截 + 这个文件」的混合值 —— **摘要算错会让三方判定误判「内容不同」，静默触发多余复制**；对策 加 `reusable` 标志，**只有走完 `GetHashAndReset`（哈希器已复位）才回池**，异常路径直接 `Dispose`；并把 `ConcurrentBag` 换成带锁的 `Stack`（池上限固定 4 个，`ConcurrentBag.Count` 每次都要锁所有分片栈，收益为负）；回归门禁 `tests/FileSync.Tests/ContentDigestTests.cs`（4 项），其中 `OfStream_取消之后_后续摘要仍然正确` 用「第二次读才触发取消」的流，确保哈希器**已经吞进了一批数据**才失败（否则哈希器还是空的，用例验不出问题），**已验证该用例对原实现确实变红**（临时改回 buggy 版本跑出 1 项失败，再恢复）。
- **端点 `bufferSize = 1` 的语义：不是「无缓冲」，实测无收益，已改成命名常量 `NoInternalBufferSize = 0`** —— 探针实测（本机 .NET 11.0.101）：`bufferSize=1` 读 4 MB 的 SHA-256 与原文件一致（数据没错）；`bufferSize=0 / 1 / 128K` 异步读 16 MB（热身 2 次后计时 5 次）中位 3.7 / 3.8 / 4.0 ms，**无差异**；同时持有 50 个 `FileStream`（128 KB 档）每次构造只分配约 310 字节 —— **.NET 11 不按 bufferSize 预分配数组**；开关 1000 个文件后的常驻内存工作集增量 250–380 KB，各档在噪声内、**无差异**。
- 结论：**.NET 11 的 `FileStream` 不存在「每个实例一块 128 KB 内部缓冲」这回事**，原改动想省的那块内存本来就不存在；而 `1` 在 .NET 里是「1 字节缓冲」而不是「无缓冲」（无缓冲是 `0`），属魔数 + 语义误导 → 改为命名常量 `NoInternalBufferSize = 0`，并把上面这组实测写进常量注释，免得后人再改回去。**踩坑**：第一次测「`bufferSize=1` 异步读慢 4 倍」的结论是**假的** —— 那是进程的首次调用 JIT 开销，不是稳态差异；**热身 2 次 + 计时 5 次取中位**之后两者完全一样（量具自己把被测量抬高/压低在本项目已出现过一次：线程数采样抬高自身私有提交 5 MB）。**采样器改动**（线程数节流 + 采样与入列同锁）复核通过：线程数变化很慢，按秒刷新足够；采样与入列同锁修掉了「时间戳顺序与列表顺序不一致」的问题。

### 24.3 本轮 1 万文件实测（唯一口径，只跑这一轮）

- 命令：`dotnet run --project tools/FileSync.Experiments -c Release -- memory-acceptance --root work-t1.12-final --files 10000 --dirs 100 --deep-depth 100 --large-files 2 --out work-t1.12-final/report.md`；结果（依次为 Working Set 峰值 / Private Bytes 峰值 / 存活托管堆 / GC 累计分配 / GC 累计暂停 / 吞吐）：scan 56.3 MB / 25.6 MB / 1.1 MB / 41.2 MB / 5.2 ms / 2834 文件/s；sync 69.4 MB / 35.0 MB / 1.3 MB / 1.10 GB / 59.2 ms / 123 文件/s；steady 70.3 MB / 36.4 MB / 1.9 MB / 777.7 MB / 24.1 ms / 2277 文件/s。
- **「优化有没有用」的如实结论**：相对上一轮 `work-scan-10k-opt4`：**内存指标全在噪声内**（±2 MB），GC 分配量持平；吞吐是三轮里最好的一轮。相对**池化前**基线 `work-scan-10k`（这才是回答问题的正确基线）：GC 累计分配 −76%～−97%、GC 累计暂停 −95%～−98%、GC 次数 424 → 7（扫描作业）；**但 Working Set / Private Bytes 反而升了 3～8 MB** —— 分配少了 → GC 次数同步变少 → 两次回收之间的垃圾堆积变多（GC 已提交 6.8 → 14.2 MB）；**省下来的是 CPU，交出去的是常驻内存**。引擎自身的数据结构只占约 2 MB（存活托管堆 1.1–1.9 MB），Working Set 的其余部分是 GC 堆与运行时开销。
- **达标判定：口径待拍板，本轮不宣布达标。** 按 Working Set 判（稳态 70.3 / 同步峰值 69.4 MB）**不达标**；按 Private Bytes 判（36.4 / 35.0 MB）**达标**；托管堆口径规范明确不许代替进程预算，不作依据。详见 `docs/experiments/09-t1.12-low-memory-acceptance.md` §5。

### 24.4 已知差距（写在报告里，不藏）

- 只有 1 万一个规模点 → 规范主要通过标准「随文件数增长不线性增长」**未验证**（用户明确本轮不跑 10 万 / 100 万）；系统 Nonpaged Pool 未采集；稳态只跑 8.84 秒 → 「长时间无内存爬升」未验证；UI 4–7 MB 未测；「引擎稳态 < 40 MB」是否含 UI 进程，规范没定义。

### 24.5 门禁数字

- Build 0 warning / 0 error；Test **501 项 = 494 通过 / 7 SMB 跳过 / 0 失败**（比上一轮 497 项 +4 项 = 本轮新增的 `ContentDigestTests`）；随机模型 40 种子连续两轮全绿；`dotnet format --verify-no-changes` 全仓干净；Architecture Gate 全通过。

### 24.6 坑与约定

- ①**池化必须有「脏状态」防线**：任何可复用的对象，回池前必须确认已复位；异常路径一律丢弃，不复用（`ContentDigest` 已按此实现并有回归用例钉住）。②**性能结论必须热身**：首次调用的 JIT 开销能造出「慢 4 倍」的假象；一律热身后再计时取中位。
- ③**`work-*/` 测量数据在任务收口时清掉**（`.gitignore` 已忽略，但会占几十 GB）。④验收报告落库（`docs/experiments/09-*.md`）之后才删原始采样目录，报告要自带全部关键数字，不能靠临时目录里的文件才能读懂。

### 24.7 G1 剩余项（本轮同步到 `docs/任务计划.md`）

- ✅ 三方判定单测 + 端到端随机模型（40 种子本轮复跑全绿）、本地故障注入用例全绿、WORKLOG 与任务计划状态同步 —— 已勾选；⬜ T1.4–T1.13 全部 ✅（T1.12 口径待拍板、T1.13 未做）；⬜ 数据安全不变量（测试策略 §5 六条）有自动化核对 —— 六条是否逐条有自动化用例，本轮**未逐条核过**，不擅自勾选；⬜ 低内存报告达标或产品负责人签署差距接受 —— 等口径拍板。

## 25. 2026-12-13：T1.13（Host CLI 完整化）实施计划 —— **待监督者确认后再动手**

> 本节只是计划，**没有改任何代码**。等确认后再开工。

### 25.1 现状盘点（决定要补什么）

- `src/FileSync.Host/CommandLine.cs` 目前只有 `version` / `doctor` / `help` 三个命令（约 80 行），连 `doctor` 里的「目标框架」还写着 `net8.0`（迁移遗留，顺手改）；**任务没有持久化**：`FileSync.Engine/Model/SyncTask.cs` 里 `SyncTask` 直接持有两个 `IFileSystemEndpoint` 实例，**不可序列化** → `task add/list/remove` 必须先补一个可序列化的任务定义 + 任务仓库，这是本任务的主要新增量。
- 引擎侧能力已经齐了，不用改引擎：`SyncEngine.RunAsync` 已支持预览（`SyncEngineOptions.PreviewOnly`）、`StartupSequence`/`StartupRecovery` 可做 `recover`、`TaskWorkspace.Create` 已内建 F15 重叠校验、`WindowsFileSystemEndpoint.CreateProbed` 负责能力探测；**排除规则目前引擎里没有实现**（`ScanOptions`/`Planner` 里没有 exclude 概念），DoD 里的「排除规则」到底是「只校验配置」还是「要真实现过滤」，需要拍板。

### 25.2 计划改动清单

- **新增**（都在 `src/FileSync.Host/`，不污染引擎与分层门禁）：`TaskDefinition.cs`（可序列化的任务定义：TaskId / Name / 两侧 root 路径 / Direction / ConflictPolicy / UseRecycleBin / MaxTransferConcurrency / DataRoot / Exclude 规则）、`TaskStore.cs`（任务定义持久化：原子写（临时文件 + 替换）、按 TaskId 索引、读时校验 schema 版本）、`CliOptions.cs`（手写参数解析，不引第三方库：全局 `--data-root` / `--json`，子命令各自参数）、`ExitCodes.cs`（退出码/错误码表，成文，进 `docs/` 之外先落 `Host` 内常量 + `help` 输出）、`JsonOutput.cs`（稳定 JSON 契约：固定字段名 + `schemaVersion`，**不含时间戳等易变字段**）、`Commands/TaskCommands.cs`（`task add/list/remove`）、`Commands/SyncCommand.cs`（`sync --preview` / `sync --run`）、`Commands/StatusCommand.cs`（`status`：基线/计划/journal/失败台账摘要）、`Commands/RecoverCommand.cs`（`recover`：调 `StartupSequence`/`StartupRecovery` 输出恢复判定）、`EndpointFactory.cs`（路径 → 探测 → `WindowsFileSystemEndpoint`，本地 UNC 走同一入口）。
- **修改**：`src/FileSync.Host/CommandLine.cs`（派发到子命令；保留 `doctor`/`version`/`help`；`doctor` 的「目标框架」改成 `net11.0`；未知参数 → 退出码 2）、`src/FileSync.Host/FileSync.Host.csproj`（如需 `System.Text.Json` 之外的依赖再动，默认不引）；**不改**：`src/FileSync.Engine/**`、`src/FileSync.Storage/**`、`src/FileSync.Platform.Windows/**`（除非实施中发现引擎确实缺能力，再单独提）。

### 25.3 配置校验清单（DoD 要求的）

- ①数据目录不在同步 root 内 → 复用 `StateRootGuard.EnsureNotOverlapping`（F15，**硬拒绝**）；②两侧 root 互相重叠 → 同一把守卫（把 A、B 都当 root 查）；③路径本身合法 → 复用 `PathValidator`（保留设备名、非法字符）；④排除规则 → 语法校验 + 规范化（是否要真过滤，待拍板）。

### 25.4 验证方式

- 新增 `tests/FileSync.Tests/HostCliTests.cs`：每个命令的**退出码**断言（0 / 2 / 3 / 4 …，与 `ExitCodes` 表一一对应）、`--json` 输出**稳定性**（同一输入跑两次，JSON 字节一致，golden 断言）、配置校验用例（数据目录落在同步 root 内 → 拒绝且退出码明确，**不许运行**）、`task add → list → remove` 往返；端到端：临时目录里 `task add` → `sync --preview`（应为空计划或明确计划）→ `sync --run` → 二次 `sync --run`（应零差异）→ `status` → `task remove`，参照 T1.9 的 `SyncEngineEndToEndTests` 写法；门禁：`dotnet build` 0 错 0 警、`dotnet test` 全绿（基线 501 项）、`dotnet format --verify-no-changes` 干净、`ArchitectureTests` 分层门禁不反向（Host → Engine 的依赖方向已在 csproj 里确认过）；人工：`filesync help` / `doctor` / 各命令 `--json` 实际跑一遍，输出贴进 WORKLOG。

### 25.5 风险与待拍板项

- ①**退出码语义**：DoD 要求「错误码与退出码成文」，但仓库里没有既有约定；建议 0=成功、2=用法错误、3=配置校验失败、4=同步执行失败（有失败项）、5=需要人工处理（恢复阻塞）、6=端点/环境不可用；**这属于对外契约，需要拍板后再定稿**。
- ②**排除规则**是否要真实现过滤（引擎现在没有）。③**`--json` 是否允许含易变字段**（时间戳、耗时）：建议分「稳定字段（可断言）」与「诊断字段（易变）」。④`docs/UI方案-自绘低内存.md` 里提到的**退出码 8 是 UI 进程内提交契约**，不要和 CLI 退出码混用。

### 24.8 T1.12 的判定口径与签署（2026-12-13）

- **谁签的**：产品负责人（本项目用户），2026-12-13。**按什么口径**：低内存验收按 **Working Set 峰值**判定；Private Bytes 作为辅助口径**并列报告**，不作判据。**「引擎稳态」怎么定义**：指**不含 UI 的引擎进程**（内存验收现有的独立测量进程口径即符合）；UI 的 4–7 MB 另计，不并入引擎预算。
- **差距数字（1 万文件一轮实测）**：scan 56.3 MB（判据）/ 25.6 MB（辅助）/ 目标 — / 差距 —；sync（普通同步峰值）69.4 MB / 35.0 MB / 目标 < 50 MB / **超 19.4 MB**；steady（引擎稳态）70.3 MB / 36.4 MB / 目标 < 40 MB / **超 30.3 MB**。**结论**：**不达标**，差距由产品负责人**签署接受**；T1.12 按「完成 + 差距已接受」收口，**不作为遗留债继续追**（已在 `docs/任务计划.md` 把 T1.12 改成 ✅、G1 对应条目勾上）。
- **为什么这个差距可以接受**（依据都是本报告实测，不是推测）：①引擎自身的数据结构只占约 2 MB（存活托管堆 1.1–1.9 MB），Working Set 的其余部分是 GC 已提交堆 + 线程栈 / JIT 页等运行时开销；②其中最大且最可控的一块是 GC 已提交 19.7 MB，绝大部分是**两次回收之间的垃圾**，不是引擎持有的数据；③§24.3 已证明**继续池化不再降低 Working Set**（分配降了 96.8%，WS 反而涨 7.9 MB）。**同时接受的三项口径限制（非未完成项，不作为遗留债）**：只有 1 万一个规模点（→「不随文件数线性增长」未验证）、系统 Nonpaged Pool 未采集、稳态仅跑 8.84 秒（→「无长期爬升」未验证）。**下一步优化方向（给后续任务用，不是 T1.12 的遗留）**：压低 gen0 预算 / 让 GC 更早回收（`GCgen0size` 或作业结束后主动回收），而不是继续池化；再补 10 万 / 100 万规模点与长稳作业。**后续写内存数字的规矩**：一律**同时给 Working Set 与 Private Bytes**，并标明**判据是 Working Set**；不许只拿看起来达标的 Private Bytes 说话。

## 26. 2026-12-13：T1.13 Host CLI 完整化

### 26.1 做了什么

- Host CLI 从「只有 version / doctor / help」扩到任务卡要求的全套命令：`task add`（写一条任务定义，校验 root 存在、两侧不重叠、数据目录不落在 root 内（F15），**`--exclude` 直接拒绝**）、`task list`（列全部任务，只读任务清单，不碰端点）、`task remove`（删一条任务，任务不存在 → 退出码 3）、`sync --preview`（只算计划，不写任何东西，走引擎的 `PreviewOnly`）、`sync --run`（执行一轮同步，失败项 / 扫描不完整 → 4，删除熔断 → 5，端点不可用 → 6）、`status`（只读状态：基线 / 计划数 / 失败台账，**不探测端点**：NAS 掉线时 status 仍然可用）、`recover`（启动恢复，恢复未收敛 → 5）、`doctor`（环境自检，目标框架改为**运行时读** —— 迁移后一直是 net8.0，就是硬编码漏改的）。
- 新增文件全在 `src/FileSync.Host/`：`ExitCodes` / `TaskDefinition` / `TaskStore` / `TaskValidation` / `CliOptions` / `JsonEnvelope` / `CliContext` / `SyncExitPolicy` / `Commands/*`；**引擎与存储层一行没改**（§25.2 的计划就是这么定的）。

### 26.2 退出码表（对外契约）

- 0 成功（命令正常完成 → 进入下一步）；2 用法错误（未知命令 / 未知选项 / 缺必填选项 / 互斥选项同时给出 / **传了尚未实现的输入**（`--exclude`）→ 改命令再跑，**不要原样重试**）；3 配置校验失败（任务不存在 / 任务 id 重复 / 同步 root 不存在或不是目录 / 两侧 root 重叠 / 数据目录落在同步 root 内（F15）/ 配置里有尚未实现的字段 → 让用户改配置，**不要自动重试**）。
- 4 同步执行失败（有失败项；或扫描不完整，不允许删除、也没推进基线 → 可以重试，失败路径见 `result.execution.failedPaths`）；5 需人工处理（恢复未收敛（journal 损坏 / 有需人工恢复的操作）/ 删除熔断（整份计划一项未执行）/ 失败项降级为人工处理 → 提示用户人工处理后**再跑**，重试没有意义，系统故意没动）；6 端点或环境不可用（端点探测失败 / 端点不可达（NAS 掉线、权限不足）/ 数据目录不可用 → 等环境恢复后重试，**不要**当成配置问题改配置）；落点：`ExitCodes.cs` 常量 + XML 注释（触发条件与调用方动作）、`help` 输出末尾的表格、WORKLOG 本表；`docs/` 只读，**没有**改规范正文。

### 26.3 `--json` 输出契约

- 顶层固定字段：`schemaVersion` / `command` / `outcome` / `exitCode` / `result` / `error` / `diagnostics`；`result` 只放**稳定字段**：同输入跑两次**逐字节一致**（golden 断言保证）；时间戳、耗时、计划文件绝对路径这类易变内容一律进 `diagnostics`（golden 断言忽略）；枚举写字符串，字段名 camelCase，中文不转义。

### 26.4 排除规则：只拒绝，不静默记录（监督者裁决）

- `task add --exclude` 直接返回**退出码 2**，提示「排除规则过滤尚未实现，见 T4.5」；`TaskDefinition.Exclude` 字段保留（配合 `schemaVersion` 好扩展），但 **CLI 不接受写入**；读到非空 Exclude 的任务一律按配置校验失败（3）拒绝运行。
- 理由（项目硬约束「任何无实测支撑的能力按最保守处理」）：静默存下一条不生效的 exclude，用户会以为 `node_modules` 已经被排掉、实际全量同步 —— 这是数据事故级的坑；**遗留债**：排除规则过滤待 **T4.5**（设置与排除规则）。

### 26.5 实施中发现的一个引擎健壮性缺口（已在 §27 修复）

- 用 ACL 拒绝访问某个子目录时，**启动清理**（`TemporaryFileCleaner.WalkAsync`）枚举到该目录会抛 `EndpointException(AccessDenied)`，而它没有兜底 → 整轮同步被带崩（CLI 侧表现为退出码 6）；对比之下，**扫描器**是有兜底的：子目录读不到会记 `OnDirectoryFailure` → 整轮扫描标记为 `IsComplete=false`（`ScannerTests.Scan_Marks_Incomplete_When_Subdirectory_Fails` 已钉住这个契约）。也就是说：**扫描器按契约降级，清理器没有**，两边不一致。
- 修它要动 `src/FileSync.Engine/Cleanup/TemporaryFileCleaner.cs`（引擎层），超出 T1.13 的范围（§25.2 明确「不改引擎」），所以当时连同现象一起报给监督者，留作单独的缺陷修复；**已在 §27 修掉并补了用例**（子目录降级 + 根目录仍按端点不可用抛出，与扫描器同口径）。

### 26.6 门禁数字

- Build 0 warning / 0 error；Test **522 项 = 515 通过 / 7 SMB 跳过 / 0 失败**（上一轮 501 项 + 21 项新增 `HostCliTests`）；新增 `tests/FileSync.Tests/HostCliTests.cs` 21 项：退出码 0/2/3/4/5/6 每个码都有断言（4 由纯函数 `SyncExitPolicy` 的组合断言覆盖 —— 真实跑出「扫描不完整」要造现场，代价大且脆弱；0/2/3/5/6 都是端到端跑出来的）。
- 随机模型 40 种子全绿；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。

## 27. 2026-12-13：引擎健壮性缺陷 —— 清理器把「枚举失败」当致命错误（缺陷修复，非新任务）

> 发现渠道：T1.13 想让退出码 4 有真端到端用例（造「扫描不完整」的现场）时撞出来的。定性：**缺陷修复**（与 `7fa7dbd` 清 §21.3 遗留债同类），不是改产品决策，也不新增任务卡。

### 27.1 现象与根因

- 现象：用 ACL 拒绝某个子目录的读取权限后，**整轮同步直接失败**（CLI 退出码 6），而不是「降级为部分观察」；根因 在 `TemporaryFileCleaner.WalkAsync`：`endpoint.EnumerateAsync` 没有任何兜底，子目录枚举抛出的 `EndpointException`（AccessDenied / NotFound / 端点抖动）一路冒到启动序列，把恢复之后的清理阶段整段带崩。
- **同一件事在扫描器里有完全不同的处理**：`Scanner` 对目录枚举失败是逐目录降级（`RunState.OnDirectoryFailure` → `IsComplete = false`），并且有 `Scan_Marks_Incomplete_When_Subdirectory_Fails` 钉着。也就是说两个递归消费者对同一个端点错误的语义**不一致**，而清理器那一边是错误的。

### 27.2 修法（口径与扫描器对齐）

- **根目录**枚举失败 → 原样抛出 = 端点不可用（与扫描器同口径，不许降级成「部分观察」继续跑）；**子目录**枚举失败 → 只放弃这棵子树、记一笔，其余目录照常扫完（整轮清理照常返回报告）；保守语义（与规范 §6 五条件同源）：**看不见的子树一律不动** —— 既不可能被删除，也不可能被隔离；「看不见」不等于「已消失」，更不等于「不归属」。
- 可观测性（不允许静默跳过）：报告新增三个字段 —— `UnreadableDirectoryCount`（未能枚举的子目录数）、`UnreadableDirectories`（路径列表，有界 256 条，`a:` / `b:` 标明端点）、`IsScanComplete`（派生的整体判定）；`Diagnostics` 里另有一条汇总（含失败类别分布）。

### 27.3 实现上的坑

- ①**C# 不允许在带 catch 的 try 里 `yield`**（CS1631）：不能简单包一层 try/catch 了事，必须显式持有枚举器，把 `GetAsyncEnumerator` / `MoveNextAsync` 这两次可能抛的调用单独圈出来，catch 里只记账，`yield break` 放在 catch 外面，`finally` 里 `DisposeAsync` 仍然合法。②**根目录失败不能在记账函数里 `throw ex`**（会丢栈），要用 `ExceptionDispatchInfo.Capture(ex).Throw()`。

### 27.4 用例（先红后绿）

- `子目录枚举失败_只降级_其余目录照常清理_子树内一个都不动` → 能看到的孤儿照常删；报告标 `IsScanComplete=false`、`UnreadableDirectories` 含 `b:blocked`；**看不见的子树里文件一个不动**。`根目录枚举失败_按端点不可用抛出_不降级成部分观察` → 直接抛 `EndpointException(EndpointUnavailable)`。`全部可读_报告标记扫描完整` → 正常路径不被新逻辑误伤。
- `HostCliTests.扫描不完整_返回4_且零破坏性动作_基线未推进` → **真实 ACL 现场**：`--run` 返回 **4**（不是 6）、`destructiveAllowed=false`、`baseAdvanced=false`、`deleteCount=0`；后两条顺带把 §26.6 留的「退出码 4 只有纯函数断言」这个短板补掉了：4 现在有真端到端用例，纯函数 `SyncExitPolicy` 的断言保留（契约层仍然要逐组合钉死）；**先红后绿的证据**：把 `TemporaryFileCleaner.cs` 暂存回旧版本后，`子目录枚举失败…` 与 `扫描不完整_返回4…` 两条用例都是红的（旧实现直接把异常抛出来），换回修复后两条都绿。

### 27.5 门禁

- Build 0 warning / 0 error；Test **527 项 = 520 通过 / 7 SMB 跳过 / 0 失败**（522 + 5 项新增：3 项清理降级 + 1 项 CLI 端到端 + 1 项 §5 不变量）；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。

## 28. 2026-12-13：G1 收口 —— 数据安全不变量（测试策略 §5 六条）的自动化核对

### 28.1 做法
- **判定标准**：只认「真的断言了这条」的用例 —— 逐条读用例体，确认断言的正是这条不变量；只有间接覆盖的如实标注。
- **1 源文件内容未被意外修改**：本次新增 `SyncEngineEndToEndTests.数据安全不变量_源端内容逐字节未变_被删除版本可从回收区取回`（真 NTFS：复制+冲突副本+删除同一轮，A 端每个仍存在的文件 SHA-256 逐字节相同）；`SyncRandomModelTests` 性质 6（`_mustSurvive` 内容不丢）、性质 4（无改动轮两侧内容快照完全一致）；`ExecuteCopy_RejectsSourceWhoseContentChangedAfterPlanning`（源在计划后变化 → 拒绝而不是照抄）；`Fault_F01`（任意时刻杀进程，正式目标无半成品）。
- **2 正式目标内容等于源文件或已确认的冲突版本**：`First_Sync_Preview_Then_Execute_Then_Second_Sync_Is_Zero_Diff`、`Both_Sides_Modify_Same_File_Keeps_Both_Versions`、`ExecuteCopy_WritesJournalInTransactionOrderAndCommitsVerifiedContent`、`Commit_Rejects_Digest_Mismatch_And_Leaves_Target_Untouched`、随机模型性质 1（差异必须被报出）/ 性质 2。
- **3 被覆盖/删除版本存在于回收区或版本区**：`ExecuteDelete_MovesToRecycleThenJournalsRecycledThenTombstones`、`Commit_Replaces_Target_And_Keeps_Old_Version_In_Recycle`、`ExecuteCopy_RestoresOldTargetWhenCommitMoveFails`、`ExecuteDelete_WhenJournalFailsAfterRecycle_KeepsContentRecoverable`、`Directory_Tree_Delete_Propagates_Files_Via_Recycle_…`、`KeepBoth_崩溃后旧版本在冲突副本_回滚旧版本不留空目标`、本次新增 §5-1 用例的后半段（删除版本可从回收区按原文取回）。
- **4 Base 仅指向已完成并校验的状态**：`ExecuteCopy_AdvancesBaseOnlyAfterVerifiedTargetCommit`、`Incomplete_Scan_Never_Advances_Base_Or_Deletes`、`ExecuteCreateDirectory_WhenBaselineJournalAppendFails_DoesNotAdvanceBase`、`Manifest_Is_Replaced_Atomically_And_Only_After_Content_Verification`、本次新增 CLI 端到端（扫描不完整 → `baseAdvanced=false`）。
- **5 没有把端点错误解释为文件缺失**：`BadNetPath_Is_Never_Reported_As_NotFound`（53 → 不可用，不是 NotFound）、`Unavailable_Side_Never_Produces_A_Delete`、`ExecuteCopy_ClassifiesUnavailableTargetAndDoesNotCreatePartialTarget`、`Planner_DoesNotPlanDeleteWhenEitherObservationIsIncomplete`、`Scan_Marks_Incomplete_When_Subdirectory_Fails`、`Random_Sequences_Never_Delete_From_Incomplete_Observations`、§27 修复后新增清理降级用例（看不见 ≠ 已消失）。
- **6 每个破坏性操作可通过 OperationId 找到日志与恢复证据**：`RecoveryTests` 行 1–行 7 **逐行一个用例**（证据充分才动文件系统，证据不足一律停手）、`ExecuteDelete_MovesToRecycleThenJournalsRecycledThenTombstones`、`CreateNewTemporary_Uses_Shared_Naming_Contract`（OperationId 进临时文件名）、`Decode_RejectsMissingOperationId`（缺 OperationId 的 journal 记录被拒）、`Fault_F01`（杀进程后重启恢复）。

### 28.2 审计发现的唯一缺口
- **缺口**：第 1 条此前**只有间接覆盖** —— 性质 6 证「内容没丢」、性质 4 证「无改动轮不写盘」，但没有一条用例直接断言「一轮真同步之后，源端每个文件的字节没变」；名字最像的 `ExecuteCopy_RejectsSourceWhoseContentChangedAfterPlanning` 验的是**拒绝条件**，不是「源端未被写坏」。
- **处置**：已补 1 条真 NTFS 端到端用例（见 28.1 第 1 行），其余五条无需新增；补完后 G1 六条全部有自动化核对，勾选 `docs/任务计划.md` 的 G1 最后一项，G1 门禁通过。

### 28.3 门禁
- Test **527 项 = 520 通过 / 7 SMB 跳过 / 0 失败**；Build 0 warning / 0 error；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。

## 29. 2026-12-13：T2.1 端点能力 → 行为判定表（阶段 2 开工）

### 29.1 为什么要这一层
- **排期理由**：阶段 2 的其余任务都卡硬件（X2 真实 NAS 探测、T2.2 实机集成），但 T2.1「能力分支与降级策略表」是纯本地的，先做。
- **必要性**：能力分支原来是散在调用点的 `HasFlag` 判断（执行器判目录删除、回收区判目录语义、端点原语判原子替换），后果有两个：① 同一个能力缺失，不同地方可能给出不同结论（§27 那个清理器缺陷就是同类问题的一个实例）；② 没人能回答「**这台 NAS 上到底哪些动作会被降级、哪些会被拒绝**」—— 而这正是阶段 2 要交付给用户的东西。

### 29.2 判定表（`src/FileSync.Abstractions/Endpoints/CapabilityPolicy.cs`）
- **三档**：`Allowed`（按最强语义做）/ `Degraded`（只能弱语义，且**不得对外宣称强语义**）/ `Refused`（不做）。**判定表**：`Write` 端点是只读 → **Refused**；`CreateFile` 缺 `AtomicCreate` → Degraded（临时文件 + 不覆盖重命名，提交前复核目标不存在）；`OverwriteExistingFile` 缺 `AtomicReplace` → Degraded（旧版先进回收区再提交）；`OverwriteExistingFile` 缺 `AtomicReplace` **且**无回收区 → **Refused**（旧版本无处可去 = 不可恢复的覆盖）；`RecycleFile` 没有回收区（无任务数据目录）→ **Refused**（不得直接 delete 冒充可恢复删除）；`RecycleEmptyDirectory` 缺 `EmptyDirectoryRecycle` → **Refused**（明确禁止用递归删除降级）；`ClaimDurability` 缺 `DurableFlush` → Degraded（仍然 Flush，但不宣称已落盘）；`TrustFileIdentity` 缺 `StableFileId` → Degraded（退回完整指纹比较）；`TrustFileIdentityAcrossRestart` 缺 `PersistentFileId` → Degraded（重启后不得用 ID 判重命名）；`IncrementalScan` 缺 `UsnJournal` → Degraded（只能全量扫描）；`TrustChangeNotifications` 缺 `ChangeNotification` → Degraded（只能靠周期对账）；`MultiClientLease` 缺 `ReliableLease` → **Refused**（强制单客户端并告知用户）。
- **能力全无**（`EndpointCapabilities.None`，即未探测/探测失败）时结论等于「最保守的实机」：写允许、单步全部降级、**所有破坏性动作与多客户端全部拒绝** —— 有用例钉住这一整组。

### 29.3 接线（只改判定来源，不改行为）
- **接线点**：`Executor.ExecuteDeleteDirectoryAsync` 由 `HasFlag(EmptyDirectoryRecycle)` → `policy.Evaluate(RecycleEmptyDirectory)`，拒绝时消息带上具体原因；`RecycleArea.SupportsEmptyDirectoryRecycle` 同上；`doctor --probe <目录>` 新增（探测 + 打印整张表，文本与 `--json` 两种，`result.capabilities` 每条含 `behavior / verdict / missing / reason`）。
- **故意没有接的一处**：`WindowsFileSystemEndpoint.MoveAsync` 仍然自己读 `AtomicReplace` —— 那是**原语层**选择「调不调 ReplaceFile」，不是策略决策；让它去问策略层等于把策略塞进原语，反而会让「端点能力」和「sink 实现」互相依赖。`doctor --probe` 需要在该路径下写临时文件（现有探针契约：写完删掉），所以它是**显式选项**；任务数据目录取 `<data-root>/probe`，否则「回收区是否存在」会被误判成全部拒绝。

### 29.4 本机实测（`doctor --probe`）
- 本机结果：`Write Allowed / CreateFile Allowed / OverwriteExistingFile Allowed / RecycleFile Allowed / RecycleEmptyDirectory Allowed / ClaimDurability Degraded / TrustFileIdentity Allowed / TrustFileIdentityAcrossRestart Degraded / IncrementalScan Degraded / TrustChangeNotifications Degraded / MultiClientLease Allowed`。
- 与阶段 0 实验一致：本机 NTFS **没有持久化刷盘证据**（`DurableFlush` 未获证）、**USN 需要管理员**（`IncrementalScan` 降级）、文件 ID 稳定但不保证重启后有效；这三条正是 X1（管理员复跑）要消掉的降级项。

### 29.5 门禁
- Build 0 warning / 0 error；Test **543 项 = 536 通过 / 7 SMB 跳过 / 0 失败**（527 + 16 项新增：13 项 `CapabilityPolicyTests` + 3 项 `doctor` 用例）；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过（新增类型落在 Abstractions，未引入反向依赖）。
- **坑**：新文件是 LF，被格式门禁抓到并转成 CRLF —— 编辑器/工具写文件时要注意行尾，否则 `format --verify-no-changes` 会红。

## 30. 2026-12-13：T2.3 第一刀 —— 退避策略与端点可用性状态机（纯逻辑，尚未接入引擎）

### 30.1 现在的断线保护只有一个兜底
- **排期理由**：阶段 2 其余任务卡真实 NAS，但**断线语义**是剩下唯一「数据丢失级」的未实现风险，而且它是 T2.4 租约接管、T2.6 周期对账的前置；本刀只落纯逻辑，**不改任何现有行为**。
- **缺口**：「扫描不完整 → 不许删」挡不住真正的危险形态：**重连后的下一轮** —— 链路恢复了、扫描「完整」了，删除判定于是被放行；如果恢复只是链路层面恢复、服务端数据还没回来，这一轮就会把「读到的空目录」当成「用户删光了」。规范（NAS 适配层 §10）要求的三件事现在一行代码都没有：退避 + 抖动 + 预算、不可达期间暂停判定与删除、恢复必须实际读写确认。

### 30.2 落了两块纯逻辑
- **`RetryBackoff`（Abstractions/Endpoints）**：`DelayFor(attempt, options, jitterSample)` = 指数增长 + 上限封顶 + ±抖动（采样 0.5 等于不加抖动，所以「裸退避曲线」本身可断言，抖动只验边界）；`NextAttempt(kind, completedAttempts, elapsed, options, jitterSample)` 返回 `Retry` / `StopPermanent`（永久失败直接停手）/ `BudgetExhausted`（预算用尽，转而要求实际探测）；`IsRetryable` 成为**单一事实来源**（`EndpointException.IsRetryable` 改为委托它，免得「异常上说的」和「调度器做的」两处结论漂移）。默认常量按**实验五实测标定**：断线后恢复可用需要 58 次 / 29.5 s，预算给到 60 s（约 2 倍余量），累计等待 0.25 / 0.5 / 1 / 2 / 4 / 8 / 8 … 秒；有一条用例专门守这个标定（累计等待必须能越过 29.5 s，且次数预算不得先于时间预算耗尽）。真机遇到更长期断线时**加大 `MaxElapsed` 而不是缩短间隔**（缩短间隔只会惊群）。
- **`EndpointAvailabilityTracker`（Engine/Availability）**：三态 `Healthy / Degraded / Unavailable`，而不是布尔；只有 `Healthy` 才 `DestructiveAllowed`（不可达期间的「远端缺失」不能当删除依据，实验五：断线报 53，不是 2/3）；只有**可用性丢失**类错误才改变状态（`AccessDenied / NotFound / Locked / InvalidName` 是路径局部错误，一个用户锁着的文件不该让整轮删除停摆）；预算用尽 → `Unavailable`，必须 `TryConfirmRecovery`（规范：恢复判定必须实际做一次读写）；`TryConfirmRecovery(actualIoPerformed: false, …)` → **拒绝**并计数（不接受「连上了 / 句柄能打开」当证据 —— 伪删除就是从这种"看起来恢复了"开始的）。时钟与抖动都外部注入，所以时间语义全是精确断言，不靠 sleep。

### 30.3 本刀**没有**做的事（下一步）
1. 引擎还没消费这个状态机：扫描/计划还没有「不可达期间暂停破坏性判定」的接线；
2. 没有调度器（谁在什么时候 `NextRetry` 并真的等待/重试）；
3. 没有恢复后的补偿对账（F04/F05）。

（这三件是第二刀，会改引擎行为，需要单独的用例与门禁。）

### 30.4 门禁
- Build 0 warning / 0 error；Test **573 项 = 566 通过 / 7 SMB 跳过 / 0 失败**（543 + 30 项新增 `RetryBackoffTests`）；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。
- **坑**：新文件再次踩到 LF/CRLF（写文件后要统一转 CRLF，见 §29.5）。

## 31. 2026-12-13：T2.3 第二刀 —— 把可用性接进引擎（外层退避重试 + 零破坏性保证）

### 31.1 改了什么
- `SyncEngine.RunAsync` 拆成两层：外层是**可用性重试循环**，内层是一次完整的编排（原逻辑）。
- **规则**：可用性丢失（`EndpointUnavailable` / `Timeout` / `TransientIo`）→ 整轮作废 → 退避 → 重跑一轮，失败次数记到**具体哪一侧**的账上；路径局部错误（`AccessDenied` / `NotFound` / `Locked` / `InvalidName` / …）→ **不重试**，直接抛（重试它只等于把一个被占用文件放大成整轮卡住）；预算用尽 → 直接抛原始 `EndpointException`（CLI 仍是退出码 6），**不做任何删除**；一轮真的跑完 → 两侧 tracker `OnIOSuccess()` → `Healthy`（整轮跑完是唯一「实际 IO 成功」的强证据）。侧别归属：`EndpointException` 不知道自己是哪一侧，所以扫描按侧包一层 `EndpointSideFailureException`（引擎内部类型，对外抛时一律解包回原始端点异常，调用方语义不变）；执行阶段整体抛错时归不到具体侧 → 两侧**都**记一笔（保守：宁可都当可疑，也不漏判）。

### 31.2 为什么重试放在整轮外层（而不是扫描器内部）
- 断线是**端点级**事件，而扫描器已经保证「抛错就封存 checkpoint、不发布完成索引」（`Scanner.cs` 的枚举失败分支）；所以「整轮作废 → 退避 → 重跑」不存在「半个观察被当成结论」的可能，正确性最好论证。
- 反过来在目录枚举深处做局部重试，就要和续扫/checkpoint 语义纠缠 —— 那是 bug 温床。

### 31.3 可观测（`sync --json` 的 `result`）
- `result.availability.a` / `result.availability.b` 各含 `state / destructiveAllowed / requiresExplicitProbe / consecutiveFailures / lastFailure / rejectedProbes`，另有 `retryAttempts`；放在 `result` 而不是 `diagnostics`：它是**判定依据**（这一轮能不能删），不是耗时噪声；只有「距首次失败多久」随轮次变化，刻意不导出（那才是 diagnostics 该管的东西）。

### 31.4 用例（真 NTFS + 真端点，等待策略注入成空操作）
- `断线两次后恢复_整轮重试并收敛`：`RetryAttempts == 2`、文件真的复制过去、基线推进、两侧回到 `Healthy`；`重试预算用尽_直接抛端点错误_不留半个结果`：抛 `EndpointUnavailable`，**B 侧什么都没有、基线文件不存在**；`权限拒绝不重试_只试一次就停手`：抛 `AccessDenied`，根枚举只被调用 1 次（`AccessDenied` 不消耗退避预算）；`sync的json带可用性快照与重试次数`（Host CLI）：正常轮次 `state=Healthy`、`destructiveAllowed=true`、`retryAttempts=0`。
- **坑**：加了重试之后 `SyncEngineEndToEndTests` 从 5 s 涨到 **67 s** —— 旧用例注入的是「端点一直不可达」，于是它把生产的 60 秒预算真的睡完了。修法：`TaskWorkspace.BuildEngineOptions` 增加 `retry` 参数，该用例显式传 `MaxAttempts = 1`。教训：**重试预算一类的时间常量进入生产默认值后，任何「期望它失败」的旧用例都要显式缩短预算**，否则测试会悄悄变慢而不是变红。

### 31.5 还没做（T2.3 剩「恢复后补偿对账」）
- 跨轮证据还没落盘：进程内 tracker 只护住「这一轮」。真正的危险形态是**下一轮** —— 链路恢复了、扫描「完整」了，于是删除被放行。要做：把「发生过可用性丢失」写进 journal，下一轮读到就**强制全量扫描 + 继续禁止删除**，直到一轮健康扫描完成（对应 F04/F05 的补偿对账）。

### 31.6 门禁
- Build 0 warning / 0 error；Test **577 项 = 570 通过 / 7 SMB 跳过 / 0 失败**（573 + 4 项新增；套件耗时回到 15 s）；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。

## 32. 2026-12-13：T2.3 收口 —— 恢复后补偿对账（跨轮证据 + 强制全量 + 再下一轮才恢复删除）

### 32.1 补的是什么缺口
- 进程内的可用性 tracker 只护住「这一轮」。真正的危险形态是**下一轮**：链路恢复了、扫描「完整」了，于是删除判定被放行，而服务端数据可能还没回来（实验五：恢复瞬间错误码仍是 53）。所以断线这件事必须跨轮可见。

### 32.2 做法
- **新记录类型**（追加在枚举末尾，数值不变）：`AvailabilityLost` / `AvailabilityRecovered`；两者都**不带 OperationId** —— `RecoveryJournalIndex` 按「非操作记录」跳过，不影响规范 §5 的七行恢复判定（实现前先确认过这一点）。
- **时机**：本轮因不可达而放弃（预算用尽）→ 先记 `AvailabilityLost` 再抛端点错误；下一轮起始读到待收口标记 → **强制全量扫描**（`ResumeEnabled=false`：断线前的 checkpoint 不可信）+ 继续禁止删除；该轮健康跑完 → 记 `AvailabilityRecovered` 收口，但**这一轮仍然不删**（口径 B）；再下一轮 → 删除权限恢复正常。
- **口径**：用户 2026-12-13 选定 **B** —— 健康轮次自己仍然禁止删除，**再下一轮**才恢复删除权限。`SyncRunResult` 新增 `DestructiveAllowed`（从派生属性改成引擎判定）、`ForcedFullScan`、`CompensationPending`、`CompensationCleared`，Host 侧可观测。

### 32.3 关键坑：`DestructiveAllowed=false` 并不会阻止删除
- **现象**：第一版只把 `baseStoreForRun` 置空，结果补偿轮**照样删了**（新用例当场红）。
- **根因**：删除能不能发生，真正的门禁在 **`Reconciler.CanDelete`（两侧 `IsComplete`）+ Planner 的删除确认**，`baseStore` 只控制「基线能不能推进」；也就是说 **「不推进基线」和「不做破坏性动作」是两件事，必须分别关掉**。
- **对策**：`PlannerOptions.SuppressDeletions`（补偿窗口内为 true）—— 删除类判定不进计划，并**列入 `AttentionPaths`**（不许静默丢弃：「没删」和「不需要删」在报告里必须能区分）。

### 32.4 用例（真 NTFS + 真 journal，跨引擎实例）
- `断线后下一轮_强制全量且仍禁止删除_再下一轮才恢复删除`：① 基线轮两端各自补齐；② 断线轮 A 一直不可达 → 抛 `EndpointUnavailable`，journal 落 `AvailabilityLost`；③ 恢复轮用户在 A 删掉 `b-only.txt` → 该轮 `CompensationPending/ForcedFullScan/CompensationCleared` 全为真、`DestructiveAllowed=false`，**B 端那份文件必须还在**（伪删除防线）；④ 再下一轮标记已收口 → 删除才真正传播。另一条 `健康轮次_不需要补偿_也不强制全量` 守住「没断过线时这套机制零副作用」。

### 32.5 已知债务
- 每轮起始重放一次整本 journal 找标记。恢复器本来每轮也整本重放，所以**不引入新的数量级**；但 journal 压缩/快照落地后，这里要改成读快照（已记入 §6 债务）。

### 32.6 门禁
- Build 0 warning / 0 error；Test **579 项 = 572 通过 / 7 SMB 跳过 / 0 失败**（577 + 2 项新增）；`dotnet format --verify-no-changes` 干净；Architecture Gate 全通过。**T2.3 至此三项全部落地**：退避+抖动+预算（§30/§31）、不可达期间暂停判定与删除（§31/§32）、恢复需实际读写确认 + 恢复后补偿对账（§32）；剩下的是**真机标定**（X2 接上 NAS 后复跑常数）。

## 33. 2026-12-13：逐侧删除策略 —— 修掉「`--no-recycle` 存了不用」，permanent 变成显式且可审计

### 33.1 触发：一个真 bug
- **现象**：用户提出「NAS 侧回收区能否默认永久删除」，查代码时先撞到另一个问题 —— `task add --no-recycle` **能存下来，但引擎一个字都没读过它**。实测：加了 `--no-recycle` 建任务，删文件照样进回收区（`recycle/20261213/op-…/f.txt`）；全仓 grep，`UseRecycleBin` 只出现在 `SyncTask` 模型、`TaskDefinition`、CLI 的 JSON 输出和 `TaskLoader` —— **引擎侧零引用**。
- **危害**：这跟 `--exclude` 的处理哲学正好相反 —— exclude 是「没实现就拒绝」，no-recycle 是「没实现但静默接受」。后者更危险：用户以为删了就没了（或以为有回收区能救），实际行为与配置不一致，属于事故级。

### 33.2 做法
- **废弃 `--no-recycle`**：传了就是用法错误（退出码 2），并提示改用逐侧选项。**逐侧显式策略**：`--recycle-a` / `--recycle-b` 取 `recycle|permanent`，默认都是 `recycle`。**permanent 必须显式承认**：任一侧 permanent 而没有 `--i-accept-unrecoverable-deletes` → 配置校验失败（退出码 3），任务不落库。**旧任务文件兼容**：读到 `useRecycleBin: true` 视为默认值照常加载；读到 `false` 一律拒绝（退出码 3）—— 那个 false 从来没生效过，不能假装它生效了。**熔断照常生效**：permanent 只解除回收区这一道，比例 + 绝对数熔断不动（`MeasurePlanAsync` 把两种删除一起计数）。
- **审计先行**：`StateRecordType.PermanentDeleteRecorded`，在真正删除**之前**写入路径 / 大小 / 最后写入时间 / OperationId / 侧别（删完之后没有任何东西能说明这里原来有什么，所以证据必须写在删除前面）；不读文件内容（读一遍等于给每条永久删除加一次全量 IO，而审计要回答的是「删了什么、多大」）。**报告必须点名**：`PlanSummary.PermanentDeleteCount` 单独计数，`sync` 文本输出「⚠ 其中 N 项为**永久删除**（该侧策略为 permanent，不可恢复）」，`--json` 里 `result.plan.permanentDeleteCount`。

### 33.3 实现上的两个坑
- **坑 1（现象→根因）**：`SyncAction.DeletePermanent` 早就存在，但从没人产生它；只把 `Map` 的结果改掉还不够 —— `BuildItem` 里那层 `switch (action)` 只写了 `case DeleteToRecycle`，新动作掉到默认分支直接 `return null`，表现为「计划 0 项，什么都不报」（新用例当场红，才发现是构造段漏 case）。
- **坑 2（对策）**：两道删除门禁必须一起覆盖新动作 —— 计划层的 `IsDeleteAction`（含「观察不完整不得删」「补偿窗口不得删」）和熔断的删除计数；漏一个就会出现「permanent 能绕过补偿对账」这种洞，已用 `Planner_PermanentDeleteMode_SurvivesSuppressDeletions` 守住。

### 33.4 真 NAS 验证（`\192.168.1.101\filesync\perm-demo`）
- `task add --recycle-b permanent --i-accept-unrecoverable-deletes` → `sync --run`（A 有 gone.txt）→ 复制 1，NAS 侧出现该文件；删除 A 侧 gone.txt → `sync --run` 计划 1 项（删除 1），输出「⚠ 其中 1 项为**永久删除**（不可恢复）」；NAS 侧剩余 `[]`，本地回收区空，journal 30 处 gone.txt 记录（含 `PermanentDeleteRecorded` 审计）。
- **顺带解决了一个跨卷问题**：permanent 不需要回收区，也就不存在「NAS 文件被复制回本地再删原件」—— 上一轮在 `nas-e2e` 里观察到的非原子删除，在 permanent 模式下不成立；`recycle` 模式的同卷问题仍然存在（见 §34 待办）。

### 33.5 门禁
- Build 0 warning / 0 error；Test **589 项 = 582 通过 / 7 SMB 跳过 / 0 失败**（+10：Planner 4、Executor 2、CLI 4）；`dotnet format --verify-no-changes` 干净。

## 34. 2026-12-13：真实 NAS 接入 —— 能力矩阵、7 个 SMB 用例首跑，并抓到一个数据破坏 bug

### 34.1 真机能力矩阵（规范 §10 要的那一环）
- **真机**：用户提供了 `\192.168.1.101\filesync`（UNC，凭据走 Windows 凭据管理器，不用盘符）；完整数据见 `docs/experiments/10-真实NAS实测-能力矩阵与空侧数据破坏.md`。
- **能力矩阵**：原子替换（`SetFileInformationByHandle`）**不支持，Win32 87**（与实验四在 Samba/Windows SMB 上一致）；原子创建 `CREATE_NEW` 支持（并发抢建 1 成功 1 失败 `0x80070050`）；同目录重命名 + 文件 ID 稳定支持（改名前后 ID 一致）；仅空目录回收（非递归）支持（非空被拒、内容未受影响）；文件锁 / 独占共享支持（`0x80070020`）；长路径托管 API 可、**原生必须 `\?\UNC\`**；大小写 / ADS / USN = 不敏感 / 支持 / **无 USN**。7 个长期跳过的 SMB 集成用例**首次真机全绿**（`FILESYNC_PROBE_SMB_ROOT` 指向该 UNC）。

### 34.2 抓到数据破坏 bug：远端「完整但为空」= 用户删光了？
- **现象（真机，非推测）**：A 侧两个文件已同步到 `\192.168.1.101\filesync\vanish-demo` → 在 NAS 上把该目录改名（模拟目标目录消失/共享没挂上）→ `sync --run` 计划 2 项（删除 2）、执行成功 2 → A 侧剩余（空），**引擎把本地两个文件删了**；数据已从 NAS 改名目录完整恢复（内容逐字节核对）。**根因**：改名后的配置路径枚举**成功返回空**（共享未挂载、子目录被移走、权限配错、客户端缓存都是这个形态）→ 扫描「完整且 0 条目」→ 判定「B 侧删除了这些文件」→ 删除传到 A。
- **修复**：新增「一侧完整但为空」保护 —— 当一侧是**远端**（`SmbUnc`）且扫描完整却 0 条目、另一侧仍有内容时，整轮拒绝（退出码 5，`EmptySideGuardException`），被拦下的删除计入 `PlanSummary.SuspendedDeleteCount` 并进需人工处理清单；确认是真实意图时传 `--confirm-empty-side`。**为什么只保护远端**：本地卷看不见数据时枚举会**失败**（抛端点错误），不会伪装成空目录；远端才会「成功但为空」；该边界有专门用例 `正常删除_不受空侧保护影响` 守住，否则「用户把某侧删光」这种合法操作会被误拦 —— 第一版不做这个区分时 3 条既有 e2e 用例当场变红，正好证明了这个边界的存在。**真机复验**：改名后 `sync --run` → 退出码 5、A 侧两文件都在；加 `--confirm-empty-side` → 才删除，且进回收区。

### 34.3 断联模拟：方案 A 实测无效（如实记录）
- **现象与根因**：用户无法对 NAS 断联，选择「客户端侧断会话」方案：`net use \192.168.1.101\filesync /delete` → **2250**（凭据管理器模式下没有映射会话）；断会话后即时探测 → 读/建/枚举全部 ok，**0.07 s 内恢复**。凭据缓存让重定向器立刻重连，**「删会话」不等于「端点不可达」**，测不出恢复窗口。
- **仍缺的证据**：能量到的真实证据只有两条 —— 配置指向不存在的共享 → 退出码 6、零删除、**2.1 s** 快速失败；远端目录被改名 → 退出码 5、零删除。**仍未证明**：真实断线（53/59）下的退避重试与恢复窗口常数 —— 实验五的 58 次 / 29.5 s 是客户端侧行为，理论对这台 NAS 同样成立，但本机权限下无法复测，需要一次管理员会话（出站防火墙阻断 445）或能物理断开。

### 34.4 顺带确认的一处设计缺口（未在本节修）
- `recycle` 模式下，NAS 侧删除的回收副本落在**本地**任务数据目录 —— 跨卷「复制 + 删除」，而 `File.Move` 的契约要求同卷。需要端点级数据目录（`--state-root-a/--state-root-b`），已列入 `docs/experiments/10-*.md` §9 待办；`permanent` 模式不存在这个问题。

### 34.5 门禁
- Build 0 warning / 0 error；Test **592 项 = 585 通过 / 7 SMB 跳过 / 0 失败**（+3：空侧保护 3 条 e2e）；SMB 7 项在真机真跑；`dotnet format --verify-no-changes` 干净。

## 35. 2026-12-13：端点级数据目录 —— 让回收区与它服务的 root 同卷

### 35.1 为什么
- §34 在真 NAS 上观察到：配置只有一份本地任务数据目录时，NAS 侧删除的回收副本落在**本机盘**上。而 `File.Move` 的契约写得很清楚：「同卷时这是一次改名；跨卷会退化成复制 + 删除」。也就是说那条删除**不是可恢复的事务动作** —— 中途崩溃可能两头都不完整。

### 35.2 做法
- **新配置**：`--state-root-a` / `--state-root-b`，为空时回落到任务数据目录。**配置期硬校验（退出码 3）**：该侧数据目录不得与同步 root 重叠（F15）；**该侧删除走回收区时，必须与同步 root 同卷**，跨卷直接拒绝，并明确给出「用 `--state-root-b` 放到同一共享 / 或改成 permanent」两条出路；侧别语义：`--recycle-b permanent` 时不再要求同卷（不产生回收对象）。
- **同卷判定**：`VolumeIdentity`（Storage/Layout）—— UNC 按 `\server\share` 判同卷，本地按卷根判，UNC 与本地一律不同卷；判错方向的代价不对称（多要一次配置 vs 非原子删除），所以口径取保守。数据目录只在**真正跑任务**时创建（`task add` 不写用户目录，与能力探测同一原则）。

### 35.3 真 NAS 验证（`\192.168.1.101\filesync`）
- `task add --root-b \…\filesync\statedemo --state-root-b \…\filesync\.filesync-state` → `sync --run`（复制）→ `sync --run`（删除 A 侧 old.txt）。
- **结果**：NAS 侧 `.filesync-state\recycle\<日期>\<op>\old.txt` 存在、内容逐字节一致；NAS 同步 root 已清空；本地任务数据目录的 `recycle` **空**（不再跨卷搬运）；不配 `--state-root-b` 直接建任务 → 退出码 3，明确指出两个卷并给出两条出路。

### 35.4 用例（+16）
- `VolumeIdentityTests`（10）：UNC 同共享/不同共享/不同主机/大小写/本地/混合/尾斜杠/Describe/IsUnc；`PerEndpointStateRootTests`（3）：回收区根目录落在该侧数据目录，真实 `MoveToRecycleAsync` 的副本落在该侧、任务数据目录里不出现；`HostCliTests`（3）：远端 + 默认回收区 → 退出码 3 且指出 `--state-root-b`，配置同共享数据目录 → 建成且 `status` 可见，远端 + permanent → 不要求同卷，该侧数据目录与同步 root 重叠 → 退出码 3（F15）。

### 35.5 观察到的偶发失败（已记录，未改断言）
- **现象**：全量跑时 `ScanCheckpointTests.Checkpoint_Size_Is_Bounded_And_Sublinear_In_Directory_Count` 偶发红一次（单独跑连跑两次全绿，随后全量再跑也绿）；该用例比较 checkpoint 字节数（`large <= small * 2 + 1024`），在整机负载高时可能受影响。
- **对策**：**没有放宽断言**，先记成待查项（§6 债务）：若再复现，要查的是 checkpoint 落盘时机是否受 `checkpointEvery` 之外的时序影响。

#### 35.5.1 诊断结论（2026-12-14 夜，夜间执行计划 Card B）
- **结论：不是 checkpoint 尺寸语义的问题，是扫描被一个瞬时文件锁打断。** 40 轮复跑（20 轮空载 + 20 轮 4 个 CPU 忙循环压测）**全部绿**，但每一轮的字节数都在变：`small` ∈ [2270, 4949]、`large` ∈ [2270, 5887]、比值 ∈ [0.61, 1.76]。
- **抓到的现场**：临时插桩（诊断后已回退）抓到了中断现场 —— 绝大多数轮次扫描**不是**被用例注入的「模拟远端断线」打断，而是被 `UnauthorizedAccessException: Access to the path is denied` 打断，栈顶是 `ScanCheckpoint.WriteAsync` 的 `File.Move(tempPath, path, overwrite: true)`（Win32 5）；也就是说 **checkpoint 的原子替换撞上了瞬时文件锁**（目标文件当时被某个外部进程短暂打开；Windows 上「覆盖替换一个正被占用的目标文件」会报 ACCESS_DENIED —— 具体是哪个进程未取证）。扫描因此在随机位置（已完成 238~499 个目录）提前退出，留在盘上的 checkpoint 是**半截的**，两条测量于是都是噪声 —— 比值偶尔越过 `large <= small * 2 + 1024` 就红了。
- **反证（决定性）**：临时给 `File.Move` 加 20 次 × 20 ms 重试后，扫描每次都跑到**用例设计的那个中断点**（枚举 500 / 2000 次），字节数变成**完全确定**：`small = 4949`、`large = 9155`（比值 1.85 ≤ 2），20 轮一模一样，全绿 ⇒ checkpoint 的尺寸语义没问题（`CompletedDirectoryPrefix` 上限 1024 条，目录数 4 倍时尺寸只涨到 1.85 倍，亚线性 ✓）。**由此暴露的是一个产品健壮性缺陷（不是本用例的缺陷）**：checkpoint 的原子替换遇到瞬时文件锁时，异常会一路冒出扫描循环，**整轮扫描失败**（CLI 表现为退出码 4/6）；同一套「写临时文件 + 原子替换」的模式在别处也有（快照 manifest、journal），需要一并评估 —— **本轮只诊断、不实施**（等拍板）。诊断期间对生产代码与用例都做过临时插桩，**已全部回退**（`git status` 干净，只有本节的结论进了版本库）。

### 35.6 门禁
- Build 0 warning / 0 error；Test **609 项 = 602 通过 / 7 SMB 跳过 / 0 失败**（+16）；`dotnet format --verify-no-changes` 干净。

## 36. 2026-12-13 夜：T2.2 SMB 实机集成的三条语义（不可写诊断 / 映射盘等价 / 退出码矩阵）

### 36.1 背景
- **卡归属与背景**：执行者 t37（夜间执行计划 `work-night-exec/PLAN.md` Card A），监督者 t34；实测数据全文见 `docs/experiments/11-smb-异常诊断矩阵.md`。阶段 2 的 T2.2 是「SMB 端点实机集成」；§34/§35 已经在真 NAS 上把**跑通**的部分做完了（能力矩阵、7 个 SMB 用例、端点级数据目录），剩下的是**异常路径的正确诊断** —— 配置看起来对、实际不可用时，退出码与提示必须准确，不能把「环境/凭据问题」报成「配置写错」，也不能反过来。本卡定了三条语义：① **不可写目录 → 退出码 6**（端点或环境不可用），提示点明「不可写/权限」；② **映射盘与 UNC 等价**（`net use Z:` 建映射后，`Z:\` 与 `\nas\share` 的行为必须一致）；③ **端点不可达时的退出码矩阵**：不存在的共享 / 不存在的主机 / 不存在的子目录，各自记录原始 Win32 错误码与 CLI 退出码。

### 36.2 做法
- **（1）端点诊断精确化（新增 `EndpointDiagnostics`）**：`EndpointFactory.Create` 原来只回一句「端点不可用：<root>（<英文原话>）」，现在按 `WindowsErrorClassifier` 的分类给出中文原因 + **原始 Win32 错误码** —— 权限不足（**5**）→「目录不可写或权限不足（凭据/ACL 问题，不是配置写错）」；共享/主机不可达（**53/59/64/67**）→「共享或主机不可达」；路径不存在（**2/3**）→ 再探一次**共享根**（共享根也访问不到 → 判「共享不可达」，共享根可达 → 判「路径不存在（共享可达，但该目录没有建）」）；不是目录（**50/267**）→「同步 root 必须是一个目录，请修正配置」。**退出码一律 6**：端点层面的失败都属于「端点或环境不可用」，这与 `ExitCodes.cs` 既有契约一致（「码的语义只增不改」，不拿 3 覆盖探测失败）。
- **（2）探测层不再替用户建目录**：旧实现 `EndpointCapabilityProbe.Probe()` 第一步就是 `Directory.CreateDirectory(probeRoot)`；在这台 NAS 上「枚举一个不存在的子目录会**成功返回空**」（§34.2 那个数据破坏 bug 的根因；服务端实现未取得，不对厂商/软件作推断），于是「路径写错」被悄悄变成「在 NAS 上建了个新目录」并把文件复制进去，**退出码 0**。现在探测先确认端点存在（枚举一个条目 → 拿原始错误码；再问一次 `Directory.Exists`），不存在就报「路径不存在」，**不建目录**。
- **（3）映射盘 ≡ UNC（新增 `WindowsPathIdentity`）**：旧判定只认 `\server\share`，`Z:\…` 被当成**本地卷**，实测三处不一致 —— 端点类型（`LocalNtfs` 而非 `SmbUnc`）、共享身份、**「远端完整但为空」保护失效**（远端被清空时本地文件被删 —— §34.2 的数据破坏 bug 从映射盘绕回来）。现在：`WindowsPathIdentity.IsRemote` = UNC **或**网络映射盘（`DriveInfo.DriveType == Network`）；`TryResolveUnc` 用 `WNetGetConnection("Z:")` 把映射盘还原成 `\server\share…`；探测层据此给出 `Kind = SmbUnc` 与正确的 `VolumeName`；卷身份比较前先把映射盘规范化成 UNC（`TaskValidation`），于是「root 用 `Z:\`、状态目录用同一个共享的 UNC」不再被误判成跨卷（原先误报退出码 3）。`INetworkDriveResolver` 是接口不是测试钩子：生产实现走真实系统状态，测试注入假解析器，让判定逻辑本身可以确定性验证。

### 36.3 坑
1. **网络盘判定**：`DriveInfo.Name` 带尾部反斜杠（`"Z:\"`），盘符根是 `"Z:"` —— 直接比字符串 → 映射盘永远判不出是网络盘（第一版就踩了，症状是「修了但没生效」）；且 `WNetGetConnection` 只认 `"Z:"`，不认 `"Z:\"`，带尾斜杠返回 ERROR_NOT_SUPPORTED（**1200**）；`WNetGetUniversalName` 在本机直接返回 **124**，用不上。
2. **PowerShell 两个坑**：(a) 脚本编码 —— PowerShell 5.1 把无 BOM 的 UTF-8 脚本按 ANSI 读，脚本里的中文会把引号吃掉、整段解析失败 → 临时脚本必须存成 **UTF-8 with BOM**；命令行里传 UNC 也要小心反斜杠被转义层吃掉（本轮用 `[char]92` 拼路径才稳）。(b) 数组字面量不拼接 —— `@('a', 'b' + $c)` 得到三个元素而不是两个，任务 id 被拆成 `'unc-'` 和 `'002247'` → CLI 报「无法识别的参数」；要写括号 `('b' + $c)`。
3. **NAS 侧造不出「不可写目录」**：`icacls` 对这台 Samba 共享**改成功但完全无效**（它用 POSIX 权限判定，`acl_xattr` 没开）；「不可写」这条改用本地 NTFS 的真实 ACL 复现，判定代码路径是同一条。
4. **探测层曾经会顺手把用户的远端目录建出来**（旧实现的 `CreateDirectory`）—— 这不是「无害的便利」，是「路径写错 → 在 NAS 上乱建目录 → 文件复制进去 → 退出码 0」。

### 36.4 结论：配置期存在性校验的分工是否仍然正确
- **仍然正确，但要补一句「远端 = UNC 或映射盘」**：`task add` 只管配置，**不探测、不写用户目录**（与 §35.2 数据目录同一原则）；**本地** root 的存在性在配置期判（不存在 → 退出码 3「不存在或不是目录」，本地路径的存在与否没有歧义）；**远端**（UNC 或映射盘）root 的存在性**不在配置期判**（共享掉线与共享名写错在文件系统层分不开），交给探测层判定，失败按「端点不可用」（退出码 6）报；断开的映射盘也归远端（环境问题 → 6），不能因为它长得像本地路径就报「目录不存在」（3）。

### 36.5 用例（+26）
- `WindowsPathIdentityTests` + `EndpointKindClassificationTests`（13）：UNC/映射盘/本地/未映射盘符的远端判定；映射盘规范化；共享根提取；探测把映射盘判成 SmbUnc。`HostCliEndpointFailureTests`（4）：不可写 → 6 + 「权限」+ Win32 5；不可达 → 6 + 「不可达」；本地缺失 → 仍是 3；不可写不得报成配置错。`TaskValidationRemotePathTests`（4）：映射盘与背后 UNC 同卷；不同共享仍判跨卷；远端缺失不在配置期报错；本地缺失仍报错。`MappedDriveEquivalenceTests`（SMB 门禁，3）：真机映射盘能力档案一致；远端被清空不得删本地文件；删除落点一致。`SmbRemoteDiagnosticsTests`（SMB 门禁，2）：真机共享可达但目录不存在 → 6 + 「路径不存在」+ **不得偷偷建目录**；共享不存在 → 6 + 「不可达」。
- **红→绿证据**（故意改坏一行）：把 `SystemNetworkDriveResolver.IsNetworkDrive` 改成 `return false;`（模拟旧判定）→ `映射盘_远端被清空时不得据此删除本地文件` 红（`Expected: 5, Actual: 0`，**本地文件被删掉 = 数据破坏**）、`映射盘与UNC_能力档案一致` 红（`Expected: SmbUnc, Actual: LocalNtfs`），改回后 3/3 绿；探测层恢复 `CreateDirectory` → `共享可达但目录不存在` 用例红（退出码 0 + 目录被建出来）。

### 36.6 门禁
- Build 0 warning / 0 error；Test **635 项 = 623 通过 / 12 SMB 跳过 / 0 失败**（+26；SMB 门禁开着时 **635/635 全绿**）；随机模型 40 种子（`FILESYNC_MODEL_SEEDS=1..40`）**40/40 绿**；`dotnet format --verify-no-changes` 干净。

### 36.5 监督者验收（t34 独立复核，未采信报告）
- **门禁复核 + 变异检验 + 独立复测**：build / test / format 0 错 0 警，**635 项 = 623 通过 / 12 跳过 / 0 失败**，format 干净；真机条件重跑（`FILESYNC_PROBE_SMB_ROOT`）**635/635 通过 / 0 跳过**（12 个 SMB 门禁用例全部真跑）；40 种子随机模型 40/40 通过。把 `WindowsPathIdentity.IsRemote` 退化成「只认 UNC」→ 3 条用例变红（`映射盘_判定为远端`、`映射盘与UNC_能力档案一致`、`映射盘_远端被清空时不得据此删除本地文件`），还原后全绿 —— 用例真能抓错；独立复测错误码（任务与脚本都新起）：`nosuchshare` → 6 + **67**；`nosuchhost.invalid` → 6 + **53**；缺失子目录 → 6 + **3**，且**目录没被建出来**。与既有约束冲突：无（只新增文件；未改 `docs/` 规范与任务计划；未放宽既有断言；映射盘与临时目录清理干净，无野盘符、NAS 只剩 `.filesync-state`）。
- **可信度问题与裁定**：`docs/experiments/11` 把服务端写成「Samba TRIM」—— **无证据**，已改为「实现未取得，不作推断」；报告里「轮次 2」是悬空引用（Card B 未开始就撞 429），属草稿瑕疵，已由监督者核对并丢弃其 `TEMP-DIAG` 残骸。**结论：Card A 通过验收**（三条语义都有真机证据与能抓错的用例）；执行者自评三处风险，监督者裁定：① 远端探测失败给 6 不给 3 —— 维持（配置已被接受，失败属环境/凭据/远端状态）；② 探测层不再替用户建目录 —— 保留（原行为是缺陷：路径写错 → 静默建目录 → 退出码 0）；③ `INetworkDriveResolver` 注入 —— 保留（判定可确定性测试，生产默认走系统状态）。

## 37. 2026-12-14：Card D —— 状态文件原子替换的瞬时锁健壮性

### 37.1 背景
- **卡归属与机制**：夜间执行计划 `work-night-exec/PLAN.md` Card D（监督者 t34 立卡，基于 §35.5.1 的诊断）。§35.5.1 定位到 —— 扫描 checkpoint 的原子替换（`File.Move(temp, target, overwrite: true)`）撞上**瞬时文件锁**时抛 `UnauthorizedAccessException`（Win32 5），异常一路冒出扫描循环 → **整轮扫描失败**（CLI 退出码 4/6）；监督者独立复现了同一机制：目标文件被另一句柄以 `FileShare.Read` 打开时，覆盖替换必然失败；句柄释放后立刻再试即成功。这类锁的持有者不是我们（索引器 / IDE / 备份代理都可能是），而且只持有几十毫秒 —— 「等一下再试」是对的，「一撞上就让整轮同步失败」是错的。

### 37.2 做法
- **新增 `FileSync.Storage.AtomicFileReplace`**（内部状态文件的原子替换助手）：只在**瞬时**故障上重试（`UnauthorizedAccessException`、带 Win32 **5 / 32 / 33** 的 `IOException`），其它失败（磁盘满、路径非法）**不重试**，免得掩盖真因；**有界**：最多 **6 次**尝试，退避 **10/20/40/80/160 ms**，总等待 **310 ms**（≤ 400 ms 预算）；耗尽后抛**有类型的** `AtomicFileReplaceException`（继承 `IOException`，带目标路径 / 尝试次数 / 耗时 / 原始 Win32 码），上层能区分「瞬时锁没等到」与「真失败」；XML 注释写明**只给内部状态文件用** —— 端点与用户数据的替换语义由**端点能力**决定（SMB 上原子替换不可用 → Win32 **87** → 降级提交协议），在那里重试等于把能力结论糊成瞬时错误。
- **替换点**（全仓内部 `File.Move(..., overwrite: true)`，共 **11 处**）：`ScanCheckpoint`、`ScanIndexWriter`（2）、`ScanIndexSegmentMerger`、`Scanner`（索引发布）、`ScanStreamMerge`、`PlanStore`、`SnapshotStore`（2）、`PermanentFailureLedger`、`TaskStore`；**端点层（`WindowsFileSystemEndpoint`）与 `EndpointCapabilityProbe` 的两处没有动** —— 前者是数据语义，后者是能力探测（探测失败本身就是结论）。
- **加固 Card B 那条用例**（`Checkpoint_Size_Is_Bounded_And_Sublinear_In_Directory_Count`）：现在除了比字节数，还要断言这份 checkpoint **来自用例注入的那个中断点** —— 中断原因是注入的「模拟远端断线」（不是 `UnauthorizedAccessException`）、已完成目录数 **499 / 1999**、前缀长度 **499 / 1024**（上限）；于是「扫描被外部原因提前打断」会**变红**，而不是变成噪声；原有断言一条没删、没放宽。

### 37.3 坑
1. **重名**：`FileSync.Platform.Windows.Endpoints.AtomicReplace` 已经存在（NTFS/SMB 的 `FileRenameInfoEx` 原子替换**原语**）；新助手另起名 `AtomicFileReplace`，两个文件都 `using FileSync.Storage` + `using FileSync.Platform.Windows.Endpoints` 时 `AtomicReplace` 会歧义 —— **别把「原语」和「发布助手」混成一个名字**。
2. **别覆盖同名文件**：第一版把新用例写进了已有的 `tests/FileSync.Tests/AtomicReplaceTests.cs`（那是端点原语的回归门禁），**5 条既有用例被冲掉了** —— 测试数当场少了 5 条才发现；已恢复原文件，新用例另起 `AtomicFileReplaceTests.cs`。
3. **临时插桩与脚本编码的代价**：跑 20 轮证据时把字节数落盘（环境变量开关），**跑完必须回退**；本轮回退后 `git status` 里没有任何 `TEMP-DIAG`；另外 PowerShell 脚本要存成 UTF-8 with BOM —— 无 BOM 时 PowerShell 5.1 按 ANSI 读，中文注释里的字节被误解后会把后面的 `$bs = [string][char]92` 吃掉，于是 UNC 路径变成 `192.168.1.101filesync`（表现为「NAS 明明在却全红」）。
4. **那 25 秒不是重试花的**：把退避改成 0 ms 后那条用例仍是 **25 s** —— 成本是 **2500 次持久化** checkpoint 写（每目录一次，`Flush(flushToDisk)` 约 **10 ms**）；旧实现只跑 **5 s** 是因为它**提前崩了**（扫描被打断在几百个目录处）；生产默认 `checkpointEvery = 64`，代价可忽略。

### 37.4 用例（+12）
- `AtomicFileReplaceTests`（10）：目标被短暂占用 → 最终替换成功；目标一直被占用 → **在预算内**抛 `AtomicFileReplaceException`（证明有界，不是挂死）；非瞬时错误不重试（源文件不存在 → 立刻抛）；预算常量有界（6 次 / 310 ms / ≤ 400 ms）；瞬时故障判定按 Win32 码（**5/32/33 瞬时，112/2 不瞬时**）。
- `ScanCheckpointAtomicReplaceTests`（2）：checkpoint 在目标被短暂占用时仍能发布成功；一直被占用时抛的是**有类型**异常，且旧内容仍在（替换失败 ≠ 丢数据）。加固 1 条（`Checkpoint_Size_Is_Bounded_And_Sublinear_In_Directory_Count`）见 §37.2.3。

### 37.5 门禁
- Build 0 warning / 0 error；Test **647 项 = 635 通过 / 12 SMB 跳过 / 0 失败**（基线 635 → 647，只增不减）；真机条件（`FILESYNC_PROBE_SMB_ROOT` 指向真 NAS）**647/647 通过 / 0 跳过**；随机模型 40 种子（`FILESYNC_MODEL_SEEDS=1..40`）**40/40 绿**；`dotnet format --verify-no-changes` 干净；那条 checkpoint 用例**连跑 20 轮**：20/20 绿，且字节数**完全确定**（small **4948~4949**、large **9154~9155**、比值 **1.8497~1.8502**；旧实现是 **2270~5887 / 0.61~1.76** 的噪声）。

### 37.6 监督者验收（t34；本轮执行者被 429 打断，工作由监督者接手收尾）
- **门禁复核 + 变异检验 + 边界核对**：build / test / format 0 错 0 警，**647 项 = 635 通过 / 12 跳过 / 0 失败**（+12），format 干净；真机条件（`FILESYNC_PROBE_SMB_ROOT`）**647/647 通过 / 0 跳过**；那条 flake 用例**连跑 20 轮全绿**（旧行为下它是噪声源）；把 `MaxAttempts` 改成 1（等于不重试）→ 3 条用例变红（`目标被短暂占用_最终替换成功`、`重试预算有界`、`checkpoint 仍能发布`），还原后全绿；`WindowsFileSystemEndpoint` 与 `EndpointCapabilityProbe` 的两处 `File.Move` **未被改动**，`AtomicReplace`（端点原语）与 `AtomicFileReplace`（发布助手）名字分开；加固没有越界 —— 只**新增**断言（中断原因、已完成目录数 499/1999、前缀 499/1024），原有字节数断言一条没删。
- **唯一实质风险动作**：执行者第一版**误覆盖**既有的 `tests/FileSync.Tests/AtomicReplaceTests.cs`（端点原语的回归门禁），发现测试数少了 5 条后自行恢复；监督者复核确认原文件已完整恢复、5 条用例仍在。

## 38. 2026-12-14：Card E —— T2.6 第一刀：周期对账的「何时该审计」骨架

### 38.1 背景

- **目标与理由**：`docs/任务计划.md` T2.6「NAS 周期对账与内容审计」共 3 人日，一晚做不完；本卡只做**能独立验收的最小切片**——判定「这一轮该不该做强制全量对账」并把结论接进结果（夜间执行计划 `work-night-exec/PLAN.md` Card E，监督者 06:15 立卡）；**不做后台定时器**（Host/服务层的事，另一张卡）。要单独做判定的原因是：增量扫描对「变化」的判断依赖上一轮的观察，一旦上一轮观察不完整或不可信，错误会一路传下去；周期对账就是**定期把「整棵树重新看一遍」当作兜底**——到期时强制全量，不复用 checkpoint；判定逻辑必须能被单独穷举测试，不能混在同步流程里靠跑真实同步才能验证。

### 38.2 做法

- **模块与判定顺序**：`src/FileSync.Engine/Audit/AuditSchedule.cs`（纯逻辑，无 IO、无定时器、不读时钟）；`AuditScheduleOptions`：`Interval`（默认 24h）、`MinimumGapBetweenAudits`（默认 1h）、`MaxRunsBetweenAudits`（默认 24）、`Clock`（注入）；`AuditState`：`LastAuditUtc` + `RunsSinceLastAudit`；`AuditDecision`：`Due` + `Reason` + 原因说明。`Decide(AuditState last, DateTimeOffset now)` 的顺序：**从未审计过** → 该审计（首轮必须审计）；**时钟回拨**（now < 上次审计时间）→ 该审计（回拨后「距上次审计」是负数，按时间条件**永远等不到到期** = 永远不审计）；**轮数超限**（距上次审计已跑满 N 轮）→ 该审计（与时间无关的兜底）；**满间隔** → 该审计（计划内）；否则不审计。
- **为什么最小间隔只约束「计划内」审计**：前三条是「不能让审计被无限推迟」的硬触发，宁可提前审计也不推迟；最小间隔只用来防「间隔被配得极短 → 每轮都查」。因此默认参数（24h / 1h / 24 轮）下最小间隔是**不起作用**的——这一点写在了 XML 注释里，别把它当成「所有审计都要隔 1 小时」的承诺。
- **状态落库：选 journal，不选任务 metadata**（理由写进了代码注释）：①这是**引擎级运行事实**，不是用户配置——放进任务定义会让「任务」与「运行历史」混在一起；②引擎每轮本来就要重放 journal 读补偿对账状态（T2.3），审计状态走同一条路，不引入新的数量级、不新增存储概念；③journal 是追加式的：崩溃最多丢「最后一轮没记上」→ 代价是「下轮再审计一次」，不是「状态写坏」。新记录类型**追加在枚举末尾**（既有数值不变）：`FullAuditPerformed` / `AuditDeferred`；不带 OperationId，恢复器按「非操作记录」跳过。
- **接线 `SyncEngine`**：`SyncEngineOptions.Audit`（**默认 null = 不启用**）——这一刀只交判定骨架，在 Host 决定「多久跑一轮」之前，默认打开会悄悄改变每一轮同步的行为；到期 → **强制全量扫描**，走**与 T2.3 补偿对账同一条通路**（扫描器切成 `ResumeEnabled = false`，不复用 checkpoint / 已完成子树）；`SyncRunResult` 暴露 `AuditDue`（判定到期）与 `AuditForced`（本轮确实因审计而强制全量）；审计状态在**跑完一轮**后落库；**预览不算一轮**（预览什么都没做，不该消耗审计间隔）。

### 38.3 坑

- **坑1 「间隔」与「最小间隔」的关系容易写反**：现象=两者都是「时间」但作用面不同；根因=间隔是「目标周期」、最小间隔是「计划内审计不许更密」，写反了就变成「间隔决定上限、最小间隔决定下限」，与设计意图不符；对策=分清两者语义，别混。
- **坑2 轮数计数的 off-by-one**：`MaxRunsBetweenAudits = 2` 的含义是「两次审计之间最多夹 2 轮」，所以第 3 轮之后的那一轮才到期（审计后轮数 0 → 记 1 → 记 2 → 第 3 轮判定时 2 >= 2 → 审计）；用例里把这条钉死了。
- **坑3 时钟注入要同时喂给引擎和调度器**：`SyncEngineOptions.Clock`（端点可用性重试用）与 `AuditScheduleOptions.Clock`（审计判定用）是两个时钟，测试里都得注入，否则审计判定用的是真实时间。
- **坑4 `null` 不能当「默认值」传**：测试辅助方法里 `audit ?? AuditOptions()` 会把「显式关闭」也变成「用默认参数打开」——差点写出一条永远绿的假用例；对策=关闭要走独立参数。
- **坑5 F09 正面用例的前提要自己断言**：用例里必须先断言「目录 mtime 与条目数确实没变」，否则它测的可能根本不是 F09（目录 mtime 没变只是 NTFS 上覆盖写内容的**副作用**，显式 `SetLastWriteTimeUtc` 才是把前提钉死）。

### 38.4 用例（+19）

- **纯逻辑 `AuditScheduleTests`（12）**：从未审计 / 刚好到期 / 差一秒没到期 / 时钟回拨 / 轮数超限 / 轮数没超限 / 最小间隔抬高计划内周期 / 安全触发不受最小间隔约束 / 下次到期时刻 / 有效间隔取大者 / 时钟注入 / 默认参数。
- **真实 NTFS + 真实端点 `AuditScheduleEngineTests`（7）**：首轮到期并强制全量 / 未到期不强制 / 满间隔再次到期 / 轮数超限即使没到时间也到期 / 未启用不改变任何行为 / 审计状态落进 journal（`FullAuditPerformed` + `AuditDeferred`）/ **F09 正面用例**（同尺寸覆盖写 + 恢复目录时间戳 → 到期强制全量时必须发现差异并推给对侧）。

### 38.5 门禁

- **结果**：Build 0 warning / 0 error；Test **666 项 = 654 通过 / 12 SMB 跳过 / 0 失败**（基线 647 → 666，只增不减）；`dotnet format --verify-no-changes` 干净；随机模型 40 种子（`FILESYNC_MODEL_SEEDS=1..40`）见 §38.6。**真机条件（`FILESYNC_PROBE_SMB_ROOT`）**：见 §38.6 —— Card D 验收时同一套代码跑过 647/647，本轮跑到一半 **NAS 掉线**（ping 100% 丢包，`\192.168.1.101\filesync` 报「找不到网络路径」），与本卡改动无关（本卡只动引擎层判定，不碰端点 / SMB 路径）。

### 38.6 真机条件的补跑结果（监督者 t34 补记）

- **没跑成，原因是 NAS 真的离线了（与代码无关）**：`2026-12-14 06:5x ping 192.168.1.101 → 2 包 2 丢（100% 丢包）`、`\192.168.1.101\filesync → 不可达`；执行者写着「跑到一半 NAS 掉线」，监督者复核**属实**：这不是它为自己的失败找借口。因此本轮**不做**真机条件复跑（12 个 SMB 门禁用例仍是「未设置环境变量 → 跳过」）；这套代码在真机上的最近一次全绿证据是 **Card D 验收的 647/647、0 跳过**（同一套端点/SMB 路径）；本轮改动只在引擎层（判定 + journal 记录 + 结果字段），**不碰端点与本机 SMB 路径**；**待办**：NAS 恢复后补跑 `FILESYNC_PROBE_SMB_ROOT='\192.168.1.101\filesync' dotnet test`，期望 666/666、0 跳过，补跑结果在下一节或下一次提交里更新。
- **监督者补跑的其余门禁（NAS 之外）**：build / test / format = 0 错 0 警、**666 项 = 654 通过 / 12 跳过 / 0 失败**、format 干净；40 种子随机模型 **40/40 通过**（本轮动了引擎编排，按规矩必须跑）；**变异检验**：把「轮数超限」的 `>=` 改成 `>` → 3 条用例变红（`轮数超限_必须审计_哪怕时间还没到`、`轮数超限_即使没到时间也到期` 等），还原后全绿。

## 39. 2026-12-14：Card F —— 周期对账结论变成用户看得见的东西（+ 清 D2 弱口令）

### 39.1 做法

- **背景**：§38 做完了「何时该审计」的判定与接线，但 `SyncCommand.cs` / `StatusCommand.cs` 里 `Audit` 出现次数是 **0** —— 判定做了却不报，等于没做；用户既看不到「这轮为什么强制全量」，也查不到「上次审计是什么时候」。（执行者 t37 本轮被服务端 **529 过载**挡住，0 次工具调用；由监督者 t34 直接实现。）
- **`sync --json`**：`result.audit = { due, forced }`；文本输出在 `forced` 为真时加一行「本轮为周期对账强制全量扫描」——用户看到「这轮慢了很多」必须能解释。
- **`status`**：`result.audit = { lastAuditUtc, runsSinceLastAudit }` + 文本「上次审计 …，之后已跑 N 轮」；实现上只读 journal（复用 `AuditMarker.ReadStateAsync`），**不新增存储**；journal 不存在时返回 `null`（任务从没跑过），且**不创建** journal —— status 的契约是「只读、不碰端点」，读一个不存在的文件不该留下痕迹。
- **CLI 与清 D2**：`sync --audit-interval <时长> [--audit-max-runs <n>]`，只给显式参数才启用（引擎默认仍是关）；时长支持 `24h` / `90m` / `7d`（也接受 `30s`，主要给测试），非法值 → 退出码 2；**只给 `--audit-max-runs` 不给间隔是用法错误**——没有周期就没有「审计」这件事，静默忽略一个选项比报错更容易骗人。清 D2：`tools/FileSync.Experiments/SmbFaultCommand.cs` 去掉内置口令 `probe-pass-123`，改为 `--smb-password` 或环境变量 `FILESYNC_SMB_PASSWORD`，两者都没有 → 明确报错（退出码 2）；理由：实验工具也不许内置可用的弱口令，否则「跑通实验」与「用默认口令连生产共享」只差一次复制粘贴。另：`AuditMarker` 由 internal 改为 public（Host 的 status 要读审计状态；payload 格式本来就是 journal 契约）。

### 39.2 用例（+7，全部在 HostCliTests）

- **行为**：首轮启用审计 → `audit.due/forced` 均为 true；同一任务第二次跑 → 文本里**不再**出现强制全量提示（正反两面都钉）；未启用审计 → 两个字段都是 false（默认行为零变化）。
- **状态与错误**：`status` 能看到 `lastAuditUtc` 与 `runsSinceLastAudit: 0`，文本有「上次审计」；三个非法时长（`garbage` / `0h` / `24x`）→ 退出码 2 且提示点名 `--audit-interval`；只给 `--audit-max-runs` → 退出码 2（不许静默忽略）。

### 39.3 门禁

- **结果**：Build 0 warning / 0 error；Test **673 项 = 661 通过 / 12 跳过 / 0 失败**（基线 666 → 673）；`dotnet format --verify-no-changes` 干净。**真机 / D2 人工验证**：真机条件未跑（NAS 自 06:5x 起离线，§38.6 已记待办），本卡改动不碰端点/SMB 路径；D2 缺口令 → 退出码 2 + 明确提示；给口令 → 通过参数检查（随后因 NAS 离线报 53，属预期）。

## 40. 2026-12-14：Card H —— T2.6 第二刀：周期对账落地到 Host（配置持久化 / 可复核报告 / status 下次到期）

### 40.1 做法

- **背景与配置持久化**：§38 做完「何时该审计」的判定、§39 把结论报了出来，但 `--audit-interval` 只能**每次命令行给**，没人会记得；到期强制全量的那一轮除了一行提示什么都没留下，事后无法复核；`status` 只说「上次审计」，不说「下次什么时候」。本卡补齐这三块，全程只动 `src/FileSync.Host/**` 与 `tests/**`，引擎判定语义零改动（`AuditSchedule` / `AuditMarker` / `SyncEngine` 一行没碰）。`TaskDefinition` 新增三个字段：`AuditIntervalTicks`（`long?`，null = 不启用）、`AuditMaxRuns`（`int?`，null = 用默认 24）、`AuditIntervalText`（`string?`，**只用于展示与回显**）；Ticks 与 Text 都存是因为只存文本要再解析一次（「`24h` 存下来、读出来解析失败」会让配置**静默失效**），只存 Ticks 则 `task list` 里看到的是 `864000000000`；`AuditMaxRuns` 在定义里**刻意不写默认值 24**（写回了就分不清「用户明确要 24」与「沿用默认」，以后改默认值时老任务的行为会被静默钉在旧值上），回显时补 24（`EffectiveAuditMaxRuns`）。
- **共享解析/合并**：新增 `src/FileSync.Host/AuditOptions.cs`，把原来只在 `SyncCommand` 里的时长解析与服务端规则搬出来，`task add` 与 `sync` 共用一份——复制逻辑必然分叉成「一处认识 `7d`、另一处不认识」，那种不一致最难排查；`SyncCommand.TryParseDuration`（internal）随之删除，避免两套实现并存。
- **优先级 = 命令行显式给 > 任务定义 > 不启用**：`AuditOptions.Resolve` 统一实现；两边都给且不同**不报错**（命令行就是覆盖），但 `result.audit.overridden = true`，文本输出加一行「本轮周期对账按命令行参数覆盖任务定义（任务定义本身未改变）」；`result.audit.source` 取 `cli` / `task` / `none`，脚本据此判断这一轮是谁说了算；**命令行绝不改写任务定义**——跑一次带参数的 sync 不该等于偷偷改了配置（有用例钉住）。
- **配置校验三道闸**（同一份逻辑，`TaskValidation` 与 `status` 共用 `AuditOptions.TryValidateDefinition`）：`task add` 只给 `--audit-max-runs` 不给 `--audit-interval` → 退出码 2（与 `sync` 一致）；手改 `tasks.json` 造出「有轮数没间隔」/ 间隔 ≤ 0 / 轮数 < 1 → 退出码 3；`status` 也走这份校验——status 的契约是「端点挂了也能用」，跑不了整体 `TaskValidation`（那会查 root 存在性与卷身份），但审计配置是纯数字，与端点无关，必须同样挡住。
- **内容审计报告**：新增 `src/FileSync.Host/AuditReportWriter.cs`，落点 `<stateRoot>/reports/audit-<yyyyMMddHHmmssZ>.md`（`stateRoot` 仍用 `context.TaskStateRoot(taskId)`，分端点 state root 的既有逻辑没动）；内容含任务 id/名、开始/结束 UTC、耗时、是否到期强制全量、审计配置来源与周期、两侧扫描条目（完整性/条目/文件/目录/字节/失败目录）、计划摘要（合计/复制/删除/永久删除/被抑制的删除/跳过 + 需人工路径）、执行结果（合计/成功/失败/跳过/基线/熔断 + 失败路径）、结论（允许删除/基线推进/退出类别/计划文件路径）。
- **报告的三条纪律**：①**只写「因审计到期而强制全量」且 `--run` 的那一轮**（未到期不写——每天几十份会把要复核的那份埋掉；预览不写——预览契约是零写操作，报告也是写）；②`--json` 新增 `result.auditReportPath`，未产生时为 `null`，文本输出打印路径；写失败（IO/权限）**不改退出码**（报告是附加品，不能让「报告写不出去」把成功同步变成失败），但走 stderr 告警，不静默；先写 `.tmp` 再 `AtomicFileReplace.Move(overwrite: false)`——写到一半断电留下「看起来存在、内容截断」的审计证据比没有报告更坏（有人会据此下结论）；③**不含任何凭据/带口令 URL/原始 SMB 报文**：报告落在任务目录里、会被整体备份出去，写进凭据等于换个地方泄露；只用任务定义里的路径与引擎返回的计数，不做端点交互。
- **status 的「下次审计」**：`result.audit` 新增 `nextDueUtc`（可为 null）/ `due` / `reason`；文本按「每 24h 一次 / 最多 24 轮一次 / 上次审计 … / 预计下次 …（或已到期 + 原因）」分行；判定**一律走 `AuditSchedule.Decide`**，Host 里没有一行时间比较——否则会出现「status 说没到期、sync 却强制全量」这种没法解释的状态。

### 40.2 坑（写下来免得下次再踩）

- **坑1 「没 journal」不等于「没启用」**：现象=原实现里 `audit == null`（journal 不存在）直接把 `result.audit` 整个置 null；根因=于是**配了 24h 但还没跑过的任务**恰恰看不到最该知道的那句「下次运行会强制全量」；对策=改为：是否输出 `audit` 对象只看**有没有配周期**，`lastAuditUtc` 单独为 null。
- **坑2 `--audit-max-runs n` 不是「每 n 轮审计一次」的直觉公式**：现象=第一版用例按「连续两轮都到期」写直接红了；根因=审计后 `runsSinceLastAudit` 归零，所以 `--audit-max-runs 1` 的实际节奏是「审计 → 跑 1 轮 → 审计 → 跑 1 轮」，第 1/3/5 轮到期，第 2/4 轮不到期——红的是我的理解，不是代码；对策=用例改成跑 5 轮、断言**报告份数 == 到期轮数**。
- **坑3 同秒撞名会静默丢掉一份报告**：现象=文件名精度是秒，`--audit-max-runs 1` 连跑很容易同秒到期，`overwrite: false` 的原子替换会抛、被 catch 成「警告 + 返回 null」；根因=结果是审计证据**少了一份而退出码仍是 0**；对策=改成 `PickAvailablePath` 递增后缀（`-2`、`-3`…），与 KeepBoth 冲突副本同一原则——落点被占就找空位，绝不覆盖；上限 64，超出抛出（由调用方告警）。
- **坑4 `FormatDuration` 的单位顺序反了**：现象=第一版从大到小排，用户写的 `24h` 回显成 `1d`；根因=虽然等价但**对不上他手里的配置**，「我配的 24h 去哪了」本身就是噪声；对策=改为「小时 → 天 → 分钟 → 秒」，只有超过 1 天且整天才用 `d`。
- **坑5 新文件默认是 LF**：现象=本机 `core.autocrlf=true`，但用 write 工具新建的文件不会自动转；根因=`dotnet format --verify-no-changes` 只查 C# 空白不管行尾，所以**它不会红**，但仓库里会混进 LF 文件；对策=交付前必须逐个 `od -c` 确认（`grep -c $'\r'` 数不可靠，会给出假阳性）。
- **坑6 一次误编辑吃掉了换行**（`TaskCommands.cs` 里 `lines.Add(...)` 与 `}` 挤到一行），被 `dotnet format` 的 WHITESPACE 检查抓到——format 门禁确实在干活。

### 40.3 用例（+22：HostCliTests +14 / AuditReportTests +8）

- **`HostCliTests.cs`（14）**：`task add --audit-interval 90m --audit-max-runs 7` → JSON 回显、`tasks.json` 里真有这两个字段、`list`/`status` 也回显；不给审计选项 → `auditInterval`/`auditMaxRuns` 均为 null，文本说「周期对账：未启用」；只靠任务定义（命令行不给）→ `sync` 仍到期强制全量，`source = "task"`，且定义里没有写死 24；命令行覆盖 → 不报错，`source = "cli"`、`overridden = true`，**任务定义不变**，文本说明覆盖。
- **校验与到期**：`task add` 只给轮数 → 退出码 2 且不落盘；三个非法时长 → 退出码 2；轮数 0 → 退出码 2；手改 `tasks.json` 造出「有轮数没间隔」→ `status` 退出码 3（这道闸以前是缺的）；`status` 预计下次（`due=false`、`NotYetDue`、`nextDueUtc ≈ 上次+24h`、文本有「预计下次」无「已到期」）；轮数超限真实到期（`--audit-max-runs 1` 跑两轮）→ `due=true`、`reason=MaxRunsExceeded`、文本「已到期」；未启用 → `result.audit` 整体为 null；配了周期但从未跑过 → `due=true`、`reason=NeverAudited`、`lastAuditUtc=null`。
- **`AuditReportTests.cs`（8，新文件 / 新类）**：到期那轮写出报告（路径形状 `<stateRoot>/reports/audit-\d{14}Z.md`、六个章节齐全、复制/成功数字是真实值）；文本输出的报告路径**真的能打开**；未到期的一轮不写（`auditReportPath` 为 null 且目录里份数不变）；预览不写（连 `reports/` 目录都不留文件）；未启用周期不写；报告里不含 `password`/`credential` 等字样；跑 5 轮**报告份数严格等于强制全量轮数**（撞名时旧行为会少一份 → 这条会红）；`PickAvailablePath` 穷举（空 → 基名，占住 → `-2`，再占住 → `-3`，既有文件内容原封不动）。既有用例 `status能看到上次审计时间与已跑轮数` 的场景改为「任务定义里带 `--audit-interval 24h`」（原来只靠命令行给）——**断言一行没改、没有放宽**，改的是测试场景：新语义下 status 的周期对账行本来就该来自任务定义，靠命令行给完就丢的配置本来就看不到「每 24h 一次」。

### 40.4 门禁

- **结果与 NAS**：Build 0 warning / 0 error（11 projects）；Test **695 项 = 683 通过 / 12 跳过 / 0 失败**（基线 673 → 695，+22）；`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净；全部改动/新增文件确认 CRLF（逐个 `od -c` 核对过）；**NAS 离线（`\192.168.1.101` 不可达），12 项 SMB 用例跳过是预期的，本卡不构成 NAS 验收**；本卡所有用例只用本机临时目录，没有一条依赖网络共享。

### 40.5 仍然存在的风险 / 没做的事

1. **报告没有保留策略**：`reports/` 只增不删，长期跑（尤其 `--audit-max-runs` 很小）会堆积；现在没做清理是因为「删审计证据」需要用户明确授权，不能由工具自作主张；需要一张卡定策略（按份数 / 按时间 / 只在用户显式请求时清理）。**报告里没有「与上一份报告的差异」**：内容审计的下一层价值是「这次比上次多扫到/少扫到什么」，本卡只交付单轮快照，要做差异得先把报告读回来解析，属于另一张卡。
2. **`status` 的 `nextDueUtc` 是「最早可能」**，不是保证：轮数上限可能让它更早（引擎语义如此，文本里已注明）。**没有定时器**：周期对账仍然是「每次 `sync` 时判定」，不是后台定时任务；「空闲时段审计」与「按计划自动跑」是 Host 服务层的活（任务计划里还没拆卡）。
3. **同秒撞名只在命名层验证**：自动化里无法稳定造出「两轮在同一秒到期」，所以 `PickAvailablePath` 用穷举单测覆盖，端到端只用「份数 == 到期轮数」兜底。**`AuditOptions.PickAvailablePath` 是 `public`**（为了可单测），它不是测试钩子（无开关、不改行为），但确实扩大了 Host 的公开面；如果以后要收紧，得先给测试工程加 `InternalsVisibleTo`。

## 41. 2026-12-14：Card G 第一刀 —— journal 压缩（重放证据不减，体积从 220 KB 降到 0.2 KB）

### 41.1 做法

- **背景（§32.5 债务）**：`JournalWriter` 只追加，实测 **2000 个 2 KB 文件 = 9.1 MB journal（≈4.5 KB/文件）**；全仓有 **7 处 `ReplayAsync(0)`**（启动恢复、回收保护、临时清理、补偿标记、审计状态、status、store 自身），一轮同步要整本读 3–5 遍；10 万文件量级 ≈ 450 MB，100 万 ≈ 4.5 GB。设计稿 `work-night-exec/CARD-G-design.md`。
- **压缩器**：`src/FileSync.Storage/Journal/JournalCompactor.cs`，两遍流式扫描，压缩后只保留 ①头部一条 `JournalCompacted`（边界序号 / 源记录数 / 未收敛操作数）、②标记类记录的**最后一条**（`AvailabilityLost/Recovered`、`FullAuditPerformed/AuditDeferred`、`TaskMetadata`、`ScanCheckpoint`）、③**未收敛操作的全部记录**、④`NeverDrop` 集合（`OperationFailed`、`RecoveryResolved`、`RecoveryRequired`、`PermanentDeleteRecorded`、`ConflictRecorded`、`TombstoneRecorded`、临时文件清理/隔离、`RecycleEntryPurged`）；**未知记录类型一律保留**（新增类型不许被压缩静默吃掉）。
- **序号与原子替换**：序号必须重编号——`JournalReader` 用「序号连续」判完整性，保留记录原序号必然跳跃，仓库里没有消费者读绝对序号，所以压缩后从 1 重编号；`JournalStateStore.CompactAsync` 必须丢掉旧 writer（否则它继续用旧 `_nextSequence`，下一轮追加就让重放判「序号不连续」）。原子替换走 Card D 的 `AtomicFileReplace`，压缩前 `FlushToDisk`；**中间损坏的 journal 拒绝压缩**（压缩会重写文件，把诊断证据一起写掉）。
- **有界窗口与 Host**：`recentClosed` 保留最近 1024 个已收敛 OperationId 来识别「收敛后尾部记录」（见 §41.2 坑 1），窗口漏认只会「多留记录」，不会丢证据；Host 新命令 `journal --task-id X --compact`（显式触发，**不做自动阈值**——它重写恢复证据文件，什么时候做必须由使用者决定），`status --json` 新增 `journalBytes` + 文本提示。

### 41.2 抓到的两个坑

- **坑1 只认 `OperationCompleted` = 压缩永远不生效**：现象=真实 50 文件 journal **一条都压不掉**（`performed: false`），但单测却全绿；根因=实测每个操作的最后一条是 `OperationBaselineUpdated`，`Completed` 在它**之前**，第一版「见 Completed 就从集合里删」被随后那条 `BaselineUpdated` 又加回未收敛集合，而且单测里手造的记录顺序是 Completed 在最后；对策=**单测的载荷顺序必须与真实写入顺序一致，否则测的是自己的想象**。
- **坑2 压缩撞自己的写句柄**：现象=直接做原子替换必撞 Win32 5（6 次重试 357 ms 耗尽）；根因=`JournalWriter` 自己开着 journal（`FileShare.Read`），持有者是我们自己——这正是 Card D 那类错误的镜像；对策=`JournalStateStore.CompactAsync` 先 `Dispose` writer 再压缩。

### 41.3 用例（+8）

- **`JournalCompactionTests`（5）**：未收敛操作与终局记录原样保留 + 序号连续；审计/可用性结论压缩前后一致（含「先断后通」顺序不许反转）；压缩后继续追加序号仍连续；无可丢记录时不重写文件；中间损坏拒绝压缩。**`HostCliTests`（3）**：200 文件真实端到端（压缩后字节数下降 + 下一轮仍零差异 + 再压无收益）、缺 `--compact` 退出码 2、从未跑过退出码 3。

### 41.4 实测

- 50 个 500 B 文件：**450 条记录 / 219.9 KB → 1 条 / 0.2 KB**，随后 `sync --run` 计划 0 项、基线未推进（语义未受影响），再压报「无需压缩」；2000 个 2 KB 文件的 journal 增长数据见 §41 开头（本轮 `work-jg*` 临时目录已清理）。

### 41.5 门禁

- Build 0 warning / 0 error；Test **703 项 = 691 通过 / 12 跳过 / 0 失败**（Card H 后 695 → 703）；`dotnet format --verify-no-changes` 干净；NAS 仍离线，12 项 SMB 跳过为预期，本卡不构成 NAS 验收。

### 41.6 明确没做

- 不自动阈值触发（> 200 MB 之类）—— 要先在大规模数据上标定；不做快照文件（`WriteSnapshotAsync` 那套）—— 单文件压缩已能解决 90% 的增长，快照要改全部 7 个消费者的读取路径，收益不足以承担这个改动面。
- 不压缩「每端点 state root」下的多个 journal（当前每任务一份；分端点时各自压缩即可，但 CLI 只处理默认那份，多份需要 `--side a|b`，留到有真机需求时再做）。

## 42. 2026-12-14：Card I —— T2.4 第一刀：`ILeaseProvider` 的文件实现（本地互斥，真机未验收）

### 42.1 做法

- **背景**：`ILeaseProvider` 契约（`src/FileSync.Abstractions/Leases/ILeaseProvider.cs`）早就定好了，但**全仓没有一个实现**：`grep ILeaseProvider src/` 只命中接口本身与 Engine 里两个消费点；多客户端防护（NAS §8）因此完全悬空。本卡只做**实现 + 本地用例**，不接进 `SyncEngine`（接线是第二刀），不看 NAS 是否可达——真机多客户端验收留给 NAS 恢复后。
- **落点与归属**：新增 `src/FileSync.Storage/Leases/FileLeaseProvider.cs`（`FileSync.Storage`，只依赖 Abstractions，未动 Engine）；构造参数是 `<stateRoot>/lease.json` 的完整路径，**不自己拼 stateRoot**——任务数据目录可能是分端点的（`--state-root-a/b`，WORKLOG §34），「用哪一份 stateRoot」是 Host/Engine 的决定，Storage 层不该替它选；相对路径在构造时直接拒绝。
- **Acquire = CREATE_NEW 优先 + 时钟容差**：`FileMode.CreateNew` 是唯一带原子性承诺的路径；已存在 → 读 → 未过期拒绝（带持有者 + 到期时间 + 容差分钟数的中文原因）；已过期 → 二次确认 → 接管。**过期的判定带时钟容差**（`SkewTolerance`，默认 5 分钟）：`ExpiresAtUtc + SkewTolerance < now` 才算过期；刚过期但在容差内**仍视为被持有**——跨机时钟漂移与 SMB 时间截断下，宁可多等 5 分钟，也不抢一个可能还活着的持有者。**时钟一律注入**（`TimeProvider`，默认 `TimeProvider.System`）；生产代码里**没有一处 `Thread.Sleep`/`Task.Delay` 用于等过期**——过期是时间的函数。
- **Renew / Release / Query 的纪律**：**Renew**——LeaseId 不匹配 → false（**一字不改**）；已过期 → false；否则只改 `ExpiresAtUtc`，其余字段用 `with` 表达式原样保留（`AcquiredAtUtc` 不变：续租不是重新获取）。**Release**——LeaseId 不匹配 → **不删**（规范原话「仅允许删除 LeaseId 匹配的文件」）；匹配 → **删前复核一次**再删。**Query**——不存在 → null；读不懂 → 抛 `InvalidDataException`（诊断入口不静默）；Acquire/Renew/Release 遇到读不懂则**不接管、不改写、不删除**。
- **表示与身份**：`LeaseId` 的 JSON 表示用**裸字符串**——转换器只注册在本实现的 `JsonSerializerOptions` 里，没有给 `LeaseId` 加 `[JsonConverter]`（那会让契约层依赖一种具体落盘格式，契约不动）；`OwnerId = 机器名\用户名`；`ProcessInstanceId` 是**静态只读字段**（每进程一次），不是每租约一个新 GUID——否则「同一进程的第 N 个租约」与「重启后第一个租约」无法区分，失活判定失去依据。

### 42.2 坑（这张卡的实质内容，前三条都是「注释先撒谎、测出来再说」）

- **坑1 「二次确认 + 覆盖替换」的接管会四路全赢**：现象=用真线程一测，**4 个竞争者全部 `Acquired=true`**；根因=覆盖替换是无条件的——四个线程依次把自己的内容写进去，各自读回自己的 LeaseId，于是都认为持有，互斥直接失效；自测之所以没抓到，是因为一开始用 `Task.WhenAll`，本实现的 `ValueTask` 内部全是同步 IO，多个 task 被同一个线程**串行**执行，竞态根本没发生——那是个假绿；对策=把接管拆成「先抢走旧文件，再建新文件」：`File.Move(lease.json → lease.json.claim.<guid>)` 同一源文件**只能被成功移走一次**（文件系统对 rename 的原子性），这就是可用的比较并交换近似；抢到者校验 claim 内容 = 二次确认时看到的那份，再 `CreateNew` 写新租约（**不用覆盖**，若别人抢先建了就必须失败）；抢不到者直接放弃。
- **坑2 接管会「经常全输」，可用性不可接受**：现象=抢占方案正确性没问题，但实测 6 次里有 4 次是「四个全输」；根因=抢到者校验/写入之前又被别人拿走了——一个「大多数时候都拿不到租约」的实现，接进引擎就是「大多数时候都不同步」；对策=`TryAcquireAsync` 加**有界重试（4 次）**，只对「并发竞争」类失败重试（抢占失败 / 二次确认发现换人 / 抢占校验不符），对「已被持有且未过期」「已被续租」这类**确定性结论一票否决、不重试**；改完探针连跑 8 次、用例连跑 10 次都是「恰好一个赢」；「要不要重试」用私有 `TakeoverOutcome` 承载，**没有扩 `LeaseAcquireResult` 契约**（扩契约要报 t34）。
- **坑3 并发 rename 抛的是 `UnauthorizedAccessException`，不是 `IOException`**：现象=只 `catch (IOException)` 时并发用例随机红（`Access to the path is denied`）；根因=在 Windows 上同一源文件被并发 rename 时抛的是 ACCESS_DENIED，而它**不是** `IOException` 的子类；对策=两个都要抓，且都按「可重试、不降级」处理（同一条经验对 `AtomicFileReplace.IsTransient` 也成立：它把 `UnauthorizedAccessException` 单列一类，原因相同）。
- **坑4 `Barrier` 做起跑信号会让测试进程随机「中止」**：现象=表现为「跑了 9/26 项就中止」，而不是一条清楚的失败；根因=参与者线程一旦抛异常就不再到达 barrier，其余线程永远等下去（`Barrier` 不会因参与者异常自动降参）；对策=换成 `ManualResetEventSlim`（起跑信号不需要全员到齐）+ `CountdownEvent` 等就位，并在主线程 join 后**重新抛出**线程里收集到的异常；线程设为 `IsBackground = true` 作为兜底，避免残留线程挂住测试进程。
- **坑5 `FileStream.Flush(bool)` 只有 `FileStream` 有**：现象=写成 `Stream` 参数编译不过；根因=API 形状只在这一具体类型上；对策=按具体类型调用，并确认写租约要 `Flush(flushToDisk: true)`——租约是互斥的唯一依据，「写进 OS 缓存就报成功」而进程随后崩溃，会让持有者以为自己拿到了。
- **坑6 `LeaseId` 默认序列化成 `{"value":"…"}`**：现象=嵌套对象只是噪声；根因=`lease.json` 是排障时要人眼看的第一手证据；对策=用裸字符串表示，但不能给它加契约层特性（见 §42.1 的 JSON 表示一条）。

### 42.3 用例（+26，全部在 `tests/FileSync.Tests/FileLeaseProviderTests.cs`）

- **卡片要求的 7 条全覆盖**（另补 19 条边界）：首次获取成功（字段逐项断言）/ 第二次被拒绝且 `ExistingLease` 是第一个持有者 / 被拒绝时文件字节不变；续租延长到期时间且 `AcquiredAtUtc` 不变，**错误 LeaseId 续租返回 false 且文件字节不变**，已过期无法续租；过期后接管成功且 LeaseId 变化；**过期但在 5 分钟容差内 → 仍视为被持有**，容差配 0 时到期即可接管（正反两面）；错误 LeaseId 释放 → 文件必须还在，匹配才删，释放后别人能立刻拿到，释放不存在的租约不抛；**损坏文件 5 种形态**（非 JSON / 缺字段 / 空串 / `null` / 未知 formatVersion）→ `Acquired=false` 且**原文件字节一模一样**，Query 抛 `InvalidDataException`，损坏时续租/释放都不动文件；**并发接管：恰好一个成功**（真线程 + 10 轮），**并发首次获取：恰好一个成功**（8 竞争者 + 10 轮）。
- **其它边界**：不存在的租约 Query 返回 null；非绝对路径被拒绝；负容差被拒绝；时长必须 > 0；`lease.json` 是合法 JSON 且字段可读；**分端点各自一份租约互不干扰**。

### 42.4 门禁

- Build 0 warning / 0 error（11 projects）；Test **729 项 = 717 通过 / 12 跳过 / 0 失败**（基线 703 → 729，+26）；`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净；两个新文件均 CRLF（逐个 `od -c` 核对）；只新增 `src/FileSync.Storage/Leases/` 与 `tests/FileSync.Tests/FileLeaseProviderTests.cs`，**未改 Engine/Journal/docs 任何既有文件**。
- `FileLeaseProviderTests` 连跑 10 次全绿、无中止（并发用例的 flake 是靠这个发现的）；**NAS 离线，12 项 SMB 跳过是预期；本卡不构成 NAS 验收。**

### 42.5 这个实现对「网络文件系统上 CREATE_NEW 是否原子」的依赖程度（**必须读到这一条**）

**完全依赖，而且是整个互斥的唯一基石。**

- `TryAcquireAsync` 的互斥**只有一条腿**：`FileMode.CreateNew`。所有「未过期 → 拒绝」的路径都以「我创建失败 = 有人持有」为前提；若某个服务端把 CREATE_NEW 退化成「先 stat 再 create」，两个客户端就可能**都**创建成功，「谁持有一致性」当场失效。接管路径用的是**第二条假设**：`File.Move(src, dst)`（src 不存在则失败）对同一源文件只能成功一次——这在 NTFS 上成立，SMB 上 rename 的原子性**同样未经本项目验证**（已知 SMB 上「原子替换」是不可用能力，实测 Win32 87 —— 见 `CommitProtocol` / `AtomicFileReplace` 注释）。
- 刻意**没有**做的事：替换不可用时**不降级**成「删除再写」。降级会制造「租约文件不存在」的瞬间，另一个客户端正好此刻 CREATE_NEW 成功 → 两个持有者；宁可报失败。因此本实现的**可信范围目前只有本机 NTFS**。
- 接进引擎（第二刀）时必须：①在真实 NAS 上验「N 个客户端同时 Acquire 是否恰好一个成功」与「并发接管是否最多一个成功」，样本要够大（不是跑一次通过就算）；②若服务端不支持可靠锁文件语义，按规范**强制单客户端并在 UI 明确告知**，而不是继续用这个实现假装有互斥；③端点能力档案里需要新增一条「可靠锁文件语义」，由 `CapabilityPolicy` 决定允许/降级/拒绝。

### 42.6 仍然存在的风险 / 没做的事

1. **Release 的窄窗口**：复核 LeaseId 与真正 `File.Delete` 之间，别的客户端可能刚好接管；最坏后果是「删掉一个刚被接管的新租约」→ 新持有者失去互斥，但它下次 `Renew` 会返回 false，据此停止破坏性操作；要彻底关闭这个窗口，需要「按内容比对删除」的原子原语，文件系统没有，只能在协议上层加两阶段确认（第二刀 + 真机验收之后）。**接管会留下 `.claim.<guid>.json` 临时文件**（删不掉时）：它们不会被误认成租约（文件名不同），但需要孤儿清理覆盖；`TemporaryFileCleaner` 目前只清已知的临时文件模式。
2. **没有租约「有效期自动续期」的守护线程**：`TryRenewAsync` 是纯手动调用，谁负责按心跳周期调用它是接线层的事（第二刀）。**`ProcessInstanceId` 是静态字段**：同一进程内所有 provider 实例共用——这正是想要的（能识别进程重启），但如果同一进程要开多个**独立**租约客户端，就没法区分；目前没有这个需求。
3. **心跳时间没写进 Lease**：契约里只有 `AcquiredAtUtc` / `ExpiresAtUtc`（规范提到「心跳时间」）；续租时 `AcquiredAtUtc` 保持首次获取时间，所以「最后一次续租是什么时候」看不出来；加它要改 `TaskLease` 契约（报 t34），本卡没动。**未做优先级/公平性**：并发接管纯粹「抢」，快的赢，没有队列。

## 45. 2026-12-14：Card L —— 用户文档（T5.5 首刀）：`使用手册` + `已知限制`

### 45.1 背景：`docs/` 里只有规范，没有面向使用者的东西

`docs/` 下面全是 PRD / v3 系列**规范**（「应该怎样」），`docs/任务计划.md` 的 T5.5（用户文档 / 已知限制 / 恢复手册）仍是 ⬜；结果是：一个拿到仓库的人没法从零跑起来，也没法知道哪些东西「看着该有、其实没有」。本卡补这两件事，**只写新文件、不改任何既有文档**。

### 45.2 做了什么

新增两个中文文档（CRLF）：①`docs/使用手册.md` —— 从零到跑起来：`doctor` → `task add` → `sync --preview/--run` → `status` → `recover` → `journal --compact`，外加逐侧删除策略、端点级数据目录、周期对账与审计报告、六档退出码表、`--json` 脚本用法、常见失败对策、最小完整流程；②`docs/已知限制.md` —— 只写**当前确实没做/没验**的东西（见 §45.4 清单），每条给取证位置。

### 45.3 写文档时**核实到的、与任务卡措辞不一致**的地方（重要）

- **删除策略选项名不一致**：任务卡把逐侧删除策略写成 `--delete-mode-a/-b`，**仓库里实际是 `--recycle-a/-b`**（`src/FileSync.Host/Commands/TaskCommands.cs` 的 `AddSpec` / `TryParseDeleteMode`，help 文本同）；用 `--delete-mode-a` 实测直接 **退出码 2**（`错误[usage_error]：未知选项 '--delete-mode-a'`，EXIT=2）；文档按**代码实际行为**写（`--recycle-a/-b`），并在手册 §2.2 显式点明「不是 `--delete-mode-a`」。
- **用实测固定下来的退出码**（都在临时目录里真跑过，跑完已删）：`task add --recycle-a permanent`（无 ack）→ 3；`--state-root-a` 落在同步 root 内（F15）→ 3；`--state-root-a` 在 C:、root 在 E:（回收区跨卷）→ 3；`--exclude` / `--no-recycle` / `--direction one-way-a-to-b` / 只给 `--audit-max-runs` → 2；`sync --preview --run` 同时给 → 2；`journal --compact` 对从未跑过的任务 → 3；正常 preview / run / status / recover / remove → 0。**回收区实测落点与规范一致**：`<data-root>/tasks/<id>/recycle/20261214/op-f80c…-00000000/f1.txt`。

### 45.4 「核实不到」或「核到与预期不同」而未写成"已实现"的条目

1. **`--delete-mode-a/-b`**：不存在，实为 `--recycle-a/-b`（见 §45.3）。
2. **后台定时器 / 空闲时段审计**：不存在，`sync` 是一次性命令；`--audit-interval` 只在**下一次跑 sync 时**判定是否到期（`SyncEngine` 的 `Audit` 注释写着「后台定时器是另一张卡」）。
3. **多客户端租约**：`ILeaseProvider` + `FileLeaseProvider` 只有实现，`grep -rn "ILeaseProvider\|FileLeaseProvider" src/FileSync.Engine/` **零命中** → 没接进引擎；T2.4 在任务计划里仍 ⬜；可信范围只有本机 NTFS（SMB 上 CREATE_NEW/rename 原子性未验证，WORKLOG §42.5）。
4. **`reports/` 保留策略**：写这份文档时**未落地**（已提交的 `AuditReportWriter` 只有 `Write` / `PickAvailablePath`，`grep MaxReports|Purge` 无结果）；*写作过程中*观察到另一张卡（Card K）正在工作区实现它（默认 30 份 / 90 天、只删能对上的名字、删前先写审计记录），**但当时未提交**，因此没有按「已落」写；在 `已知限制.md` §4.1 里如实标注为「正在变、以那个提交为准、提交后应改为已落+参数」。
5. **删除熔断的放行**：`ExecutionOptions.DeleteFuseConfirmed` **没有任何命令行入口**（`grep -rn DeleteFuseConfirmed src/` 只命中 `Executor.cs`，赋 true 的只有测试）→ 熔断后退出码 5，**现有 CLI 放不了行**，已写进限制而不是当成已支持。
6. **管理员权限 USN**：未取证；`ScanEpoch.IncrementalUsn` 只有枚举值（`grep` 仅在定义处命中），扫描一律完整遍历（`Scanner.cs` 硬约束第 6 条）。
7. **真实断联标定**：做不到——删 SMB 会话测不出不可达（凭据缓存让重定向器 0.07 s 内重连，WORKLOG §34.3）；缺一次管理员会话（阻断 445）或物理断开。
8. **从回收区恢复指定文件的命令**：不存在（Host 命令面只有 task/sync/status/journal/recover/doctor/version/help）；写的是「手工移回」，不是「有命令」。
9. **永久失败台账的人工清账**：`PermanentFailureLedger.ClearAndSave` 存在且被测试使用，但 `src/FileSync.Host/` **无调用**（`grep` 无结果）→ 目前只能手工改 `failures.json`。
10. **凭据**：仓库无任何凭据管理（无存储、无选项）；WORKLOG §1 记录 T2.2 凭据部分尚未做。
11. **`net8-state` 夹具**：迁移已完成后**仍必须保留**（`CrossVersionStateTests` 用 .NET 8 真实写出的字节验证向后兼容）——按此写进限制，而不是当成迁移遗留物。
12. **回收区清理阈值**（10 GB / 30 天 / 1000 条）**没有命令行参数可调**，只能改代码默认值。

### 45.5 坑

- **坑1 文档里每条都要能 grep 到**：现象=写完必须把正文里出现的 `src/…` / `tests/…` / `docs/…` 路径全部机械校验一遍，抓到一个真错（`src/FileSync.Host/Commands/TaskStore.cs` 实际在 `src/FileSync.Host/TaskStore.cs`）；根因=手写的路径最容易错一位；对策=这一步值得每次都做。
- **坑2 退出码表只能抄 `ExitCodes.cs` 的注释语义，不许自造**：写的时候同时核对了 `SyncExitPolicy.Decide` 的判定顺序（熔断→5、失败项→4、扫描不完整→4、其余→0）。
- **坑3 「一侧完整但为空」的保护只对 UNC/SMB 生效**：现象=在本地盘上手工复现空侧场景，**没有**触发保护、文件被正常删到回收区（退出码 0），**差一点就写成「清空任一侧都会拦」**；根因=查 `DetectEmptySide` 才看到 `IsRemote` 只认 `EndpointKind.SmbUnc`；对策=这条边界已写进手册 §3.1 与限制 §5.3。
- **坑4 SMB 用例的跳过机制不是 Trait**：现象=初稿写 `[Trait("Category","SmbTests")]`；根因=实际是自定义 `SmbFactAttribute`（`SmbEndpointCapabilityTests.cs`），未设 `FILESYNC_PROBE_SMB_ROOT` 时 `Skip = …`；对策=已改正。
- **坑5 `task remove` 不动状态目录**：现象=实测删完 `<data-root>/tasks/<id>/` 仍在；根因=`TaskStore.Remove` 只重写 `tasks.json`；对策=手册里明确写了「只删任务定义」。
- **坑6 CRLF 必须显式转**：`write` 写出的是 LF，`dotnet format --verify-no-changes` 会红；对策=用 `sed -i 's/\r$//' && sed -i 's/$/\r/'` 统一，并逐文件数 `grep -c $'\r$'` 与总行数相等。

### 45.6 并行污染：门禁必须在**干净 worktree** 里测

- **现象与对策**：本卡执行期间，另一张卡（J/K）正在**同一个工作树**里改 `AuditReportWriter.cs`、`SyncCommand.cs`、`StatusCommand.cs`、`JournalCommand.cs`、`HostCliTests.cs` 等；直接在主树跑门禁得到 `失败: 3，通过: 735，已跳过: 12，总计: 750`（`HostCliTests.journal命令_side未配置_返回3…`、`HostCliTests.journal命令_if_larger_than非法值…`、`HostCliTests.status_journals三份字节…`），这 3 条**全部落在别人正在写的代码里**（Card J 的 `journal --side` / `status.journals`），与本卡两个文档无关；为了给出**只衡量本卡**的门禁数字，另建 `work-cardL/wt`（`git worktree add --detach HEAD`），只拷入这两个新 md，在干净树上跑三项门禁：Build 0/0、Test **729 = 717 通过 / 12 跳过 / 0 失败**、Format 干净；**主树那 3 条红不属于本卡，不在这里修**（不在本卡文件所有权内），留给对应卡收口。

### 45.7 门禁（干净 worktree：HEAD + 本卡两个新文件）

- `dotnet build FileSync.sln`：**0 error / 0 warning**；`dotnet test FileSync.sln`：**729 项 = 717 通过 / 12 SMB 跳过 / 0 失败**（与基线一致，本卡只加 md，不增不减；12 跳过是 NAS 环境缺失的预期）；`dotnet format FileSync.sln --verify-no-changes`：**干净**（两个新文件 100% CRLF：497 / 257 行，CRLF 行数 == 总行数）；**本卡不改 `docs/任务计划.md`**（T5.5 的状态框由监督者改），不改任何既有文档。

### 45.8 临时路径（已清理 / 待监督者决定）

- `work-docprobe/`、`work-docprobe2/`：用来真跑 CLI 核实退出码与回收区落点，**跑完已删**；`work-cardL/wt`：干净门禁用 worktree，**保留**（含 `artifacts/` 构建产物），由监督者决定去留；`git worktree remove work-cardL/wt` 即可清掉。

## 43. 2026-12-14：Card J —— journal 压缩第二刀（阈值跳过 + 分端点 journal + status 三份字节）

### 43.1 做法

- **背景**：§41.6 明确没做的两条 ——「不自动阈值触发」「不压缩每端点 state root 下的 journal」；本卡补上，仍然**不做自动触发**：阈值只是使用者给出的**跳过条件**，`--compact` 依旧必须显式写。NAS 无关，只动 Host 与 `tests/FileSync.Tests/HostCliTests.cs`。
- **`--if-larger-than <size>`**（`journal --task-id X --compact --if-larger-than 64MB`）：低于阈值 → **什么都不动**（连 `JournalStateStore` 都不创建，它会顺手建目录、拿写锁），输出「跳过（当前 12.3 KB < 阈值 64.0 MB）」；`--json` 给 `performed=false` + `skipped=true` + `thresholdBytes` + `journalBytes`；达到阈值 → 照常压缩，`skipped=false` 并把 `thresholdBytes` 回显（`null` 表示没给阈值）。
- **新增 `src/FileSync.Host/SizeOptions.cs`**（新文件）：`512KB / 64MB / 1GB` 解析；**没有复用 `AuditOptions` 的解析**——那边是时长语法，`m` 在两边含义相反（分钟 vs 兆字节），混用迟早写出「`--if-larger-than 24h` 被当成 24 小时」；单位一律二进制（1024 进制），因为要和 `FileInfo.Length` 比、要和资源管理器显示的数对得上；也接受纯字节数（`--if-larger-than 1`）；负数/0/小数/溢出单位一律非法。
- **`--side a|b`**：压缩该侧端点数据目录下的 journal；路径规则**照抄引擎**：`TaskLoader.ResolveEndpointStateRoot`（配置的空 → 任务数据目录）+ `StateLayout.JournalDirectory`（`<state>/journal`）+ `state.log`，即 `<state-root-{side}>/journal/state.log`；该侧**没配** state root → 退出码 3 并明说「不会退回去压默认那份」（静默退回是最难发现的错：你以为压了 B 侧，其实压了本机那份，而 B 侧还在继续涨）；`--side x` 之类 → 退出码 2。
- **`status`**：新增 `journals: { default, a, b }`，**既有的 `journalBytes` 一字不改保留**（破坏既有 `--json` 字段等于破坏契约），`journals.default` 与 `journalBytes` 恒相等；文本固定三行（`journal` / `journal(A)` / `journal(B)`），三种情形分开说：未配置该侧数据目录 / 该侧尚无 journal / 该侧字节数 + 怎么压这一份。`help` 里 `journal` 那行补上新选项与「`--if-larger-than` 是使用者的跳过条件，不是自动阈值」。

### 43.2 抓到的坑

- **坑1 `journals.a` 用 `0` 还是 `null`（第一版写错了，被用例抓住）**：现象=跑真实任务时 `status` 对配了 `--state-root-b` 却还没跑过的任务显示 `journal(B)：0.0 KB`——用户看到「有这份 journal、它是空的」，实际是「这一侧根本没有」；根因=第一版把「没配 state root」映射成 `null`、「配了但没 journal」映射成 `0`，看起来合理，但两者处置完全不同（前者无事可做，后者要先配数据目录）；对策=**改成「这一侧没有 journal 就一律 `null`」**，文本层再把两种 `null` 分成两句话说；教训=`0` 与 `null` 在状态报告里都不是「差不多」，它们是两句不同的话。
- **坑2 `--json` 模式下 `result.Error` 是空的**：现象=用例里按 `result.Error` 断言「包含 `--state-root-b`」直接拿到空串；根因=`CommandOutput.Fail` 在 JSON 模式把 message 写进 stdout 信封（`error.message`），stderr 什么都不写；对策=写 Host CLI 用例时，`--json` 与文本模式的失败信息在不同的流上。
- **坑3 `--if-larger-than 64` 是合法输入，不是非法值**：现象=我一开始把它列进「非法值」表里（以为必须带单位），用例红了才发现解析器接受纯字节数；根因=对解析器能力的假设错了；对策=留下一个正向用例（`1` 字节 → 必压），非法值表换成 `64MBps`。

### 43.3 用例（+16，全部在 `HostCliTests.cs`，与既有 journal 用例放在一起）

- **覆盖点**：阈值跳过（字节不变 + `performed=false/skipped=true/thresholdBytes/journalBytes` + 文本说「跳过」）、阈值触发（`1KB` → 真压缩且字节下降）、`--if-larger-than` 非法值 6 种退 2 且不留文件、纯字节数合法、`--side a` 指向 `<state-root-a>/journal/state.log` 且**默认那份一个字节没动**、`--side` 未配置退 3 且不压默认那份、`--side` 非法值 3 种退 2、`status` 三份字节（`journals.default == journalBytes > 0`、未配的侧为 null、文本区分「未配置」与「尚无」）、端点侧压缩后 `status.journals.a` 跟着变小而 `default` 不变；`--side` 未配置时文本与 `error.message` 都点名 `--state-root-{side}`。
- **既有断言一条没放宽**：`journal压缩_丢过程记录但保住恢复证据_且后续轮次照常` 与 `journalBytes` 原样保留。

### 43.4 门禁

- Build 0 warning / 0 error（11 projects）；Test **745 项 = 733 通过 / 12 跳过 / 0 失败**（基线 729 → 745，+16）；`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净；改动的 4 个文件与新增 1 个文件均 **CRLF**；只动 Host（`SizeOptions.cs`、`Commands/JournalCommand.cs`、`Commands/StatusCommand.cs`、`CommandLine.cs`）与 `tests/FileSync.Tests/HostCliTests.cs`；**未碰 Engine / Storage / Leases / docs**；**NAS 离线，12 项 SMB 跳过是预期；本卡不构成 NAS 验收。**
- **备注**：本卡验证在独立 worktree（`work-cardJ/wt`）里做，因为主工作树同时有另一条并行任务在改 `AuditReportWriter` / `SyncCommand` / `JournalCompactor` / `AuditReportTests`（半写状态编译不过）；全量首跑曾出现 2 项非本卡失败（`MemoryAcceptanceToolTests` 采样器、`FileLeaseProviderTests` 并发接管），单独复跑与第二次全量均全过，判定为负载敏感的既有 flake，与本卡改动无关。

### 43.5 明确没做

- **仍然没有自动阈值触发**（比如「超过 200 MB 自动压」）：本卡只让使用者自己给跳过线，自动触发要先在大规模数据上标定，并且要在 `sync` 里动恢复证据文件 —— 那是另一个决定。
- **引擎目前不在端点 state root 下写 journal**（那边只落回收区/隔离区），所以 `--side` 今天实际只能处理「用户/将来引擎放过去的那一份」；Card J 保证的是**CLI 的定位与提示正确**，不是「端点 journal 已被引擎产出」，真机多 journal 场景要等引擎改造；`status` 只统计 `journal/state.log`，不统计 `segment-*.log` 等历史段文件。

## 44. 2026-12-14：Card K —— 审计报告保留策略（`reports/` 双阈值清理，先落记录再删）

### 44.1 做法

- **背景**：Card H（`63f8f8a`）把「到期强制全量」的那一轮落成 `<stateRoot>/reports/audit-<UTC>.md`，执行者自己把「**无保留策略，只增不删**」列为剩余风险第 1 条；这份目录要是无限长，迟早有人为了省空间手工 `rm` —— 那才是真正的「悄悄删审计证据」。所以清理必须由程序做，而且做的时候要留痕。
- **双阈值，任一满足即清**（`AuditReportWriter.RetentionOptions`）：`MaxReports = 30` 份（含本轮刚写的）、`MaxAgeDays = 90` 天；不是「同时满足」——那是永远不清；份数清理按「最旧优先」，天数清理只看报告时间。
- **只删认得出的文件**：文件名必须匹配 `^audit-(\d{14})Z(-\d{1,4})?\.md$` **且**那 14 位能被 `TryParseExact("yyyyMMddHHmmss")` 解出来；名字对不上（`notes.md`、`audit-bad.md`、`AUDIT-…md`、`audit-…txt`）或位数对但时间非法（13 月 32 日）→ 一律**不动**，只计入 `Unrecognized` 报给用户看；「猜一个时间然后删掉一份自己看不懂的文件」比不清理坏得多。
- **先落审计记录，再删**（`StateRecordType.AuditReportPurged`，payload：文件名 / 理由 `count`|`age` / 报告时间 / 长度 / 清理时刻），与 `PermanentDeleteRecorded` 同一纪律；实现上分成**两个阶段**：先把这一批的审计记录**全部**写完，再开始删；记录任一写失败 → 这一批**一份都不删**（`SkippedWithoutAudit`），报「本轮不清理任何旧报告」；这样「删了几份」永远等于「记录落了几条」，不会出现「记录写到一半、文件已经删了一半」的中间态。该记录还进 `JournalCompactor.NeverDrop`（只加一行）：压缩时丢掉它，就等于「删了没证据」。
- **触发点与失败语义**：触发点 = 写报告之后、同一次运行里（`SyncCommand.PurgeAuditReportsAsync`），不起定时器；没写报告的一轮（未到期 / 预览 / 根本没开审计）**连目录都不碰**。清理里所有 `IOException` / `UnauthorizedAccessException` 收敛成 `PurgeResult.Failure`，调用方写 stderr 告警 + 在输出里加一行「保留策略降级」，**退出码仍然由同步结果决定**；`JSON` 侧新增 `result.auditReportRetention`（`deleted` / `count` / `age` / `deleteFailed` / `skippedWithoutAudit` / `unrecognized` / `warning`），本轮没清理时是 `null`。删除动作**只有 `File.Delete`**（不 Move、不进回收区）：报告是我们自己产出的可再生文件，与用户数据的删除语义没有任何关系；证据的补偿手段是 journal 里那条记录。

### 44.2 坑

- **坑1 「先删后记」这种实现最容易写反**：现象=第一版是「一条记录 + 一份删除」交替写，第 2 条记录写失败时第 1 份已经删了；根因=调用方拿到的是一次中间态，而「本轮删了几份」要和 journal 对齐就得去数写了多少条；对策=改成**整批记录先落、再删**之后只有两种结局：全落 → 全删；任一失败 → 全不删；用例把第二种钉死了（journal 目录被一个同名**文件**占位 → 文件一个不少、`Deleted == 0`、`Degraded == true`）。
- **坑2 默认阈值 30 份靠跑 CLI 测不出来**：现象=真要跑 31 轮「到期强制全量」，得跨 24 小时或每轮 `--audit-max-runs 1` 刷 60 轮；根因=门槛太远，不适合做自动化；对策=所以份数/天数两条用例直接调 `PurgeAsync`（纯文件 + 真 `JournalStateStore`），CLI 接线由一条端到端用例单独盯（造一份 200 天前的报告 → 跑一轮 `--run` → 它必须没了，`notes.md` 必须还在，`result.auditReportRetention.deleted == 1`，journal 里真有那条记录）。
- **坑3 `reports` 被一个同名文件占位**：现象=写报告失败（Card H 的行为，stderr 告警）与「保留策略根本没跑」是同一件事；根因=此时 `auditReportRetention` 为 `null` 而不是「删了 0 份」；对策=记成 `null` 而不是「删了 0 份」——`null` 说「这一轮没有结论」，`0` 说「我看了，没删」，两者处置不同。
- **坑4 `dotnet build` 的增量缓存会骗人**：现象=Card J 的未提交改动（`StatusCommand` / `JournalCommand`）被 `git stash` 临时收起来复跑基线时，`CoreCompile` 判了「输出比输入新」直接跳过，但 `CopyFilesToOutputDirectory` 仍然把**旧的** `FileSync.Host.dll` 复制出去——于是内存里是旧代码、磁盘上是新时间戳，`HostCliTests` 三条用例假红了几分钟；根因=增量缓存与复制产物不同步；对策=定位手段是 `grep -a` 直接查 dll 里的中文字符串字面量（`grep -a -c "未配置该侧" dll`），确认「源码里的新字符串根本不在二进制里」；**遇到「测试报的行为与源码不符」先查二进制，别怀疑逻辑**；`--no-incremental -p:UseSharedCompilation=false` 复跑即真绿（74/74）；注意 `artifacts/` 里编译产物当前混有 Card J 的字节，本卡没有清理它们（不是我的文件）。

### 44.3 用例（+9，全部在 `tests/FileSync.Tests/AuditReportTests.cs`）

- **阈值与识别**：超份数上限（5 份、上限 3）→ 最旧 2 份被删、最新 3 份在、journal 里 2 条 `count` 记录（带长度）；超天数（200 / 400 天前 + 1 天前，上限 90 天）→ 旧的 2 份被删、近的 1 份在、记录理由全是 `age`；**名字对不上的 7 种形态全部还在**（`notes.md` / `audit-bad.md` / 位数不对 / 13 月 32 日 / `.md.bak` / 大写 `AUDIT-` / `.txt`），同时真报告确实被删了 1 份，`Unrecognized == 7`；未超阈值 → 候选为空、一份不删、`Degraded == false`、**journal 里一条清理记录都没有**。
- **顺序与端到端**：journal 不可写 → 文件一个不少、`Deleted == 0`、`SkippedWithoutAudit == 1`、`Degraded`；journal 可写 → 记录在、文件没了，并能从 journal 复述（文件名 / 理由 / 长度）；端到端（真 CLI）：200 天前的报告被清、`notes.md` 还在、JSON 的 `auditReportRetention.{deleted,count,age,warning}` 逐项断言、journal 里真有记录、退出码 0；清理与写报告**都**失败（`reports` 是文件）→ 同步仍然 `ExitCodes.Success`、`auditReportPath`/`auditReportRetention` 都是 `null`、stderr 有一句「审计报告写入失败」。

### 44.4 门禁

- Build 0 warning / 0 error（11 projects）；Test **752 项 = 740 通过 / 12 跳过 / 0 失败**（基线 703 → 752，+9 本卡；差额是同时在工作区里未提交的 Card J 用例，`HostCliTests` 增的那批）；`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净（exit 0）；两个改过的文件均 CRLF（`file` 逐个核对）；`src/**` 只动 `AuditReportWriter.cs`、`IStateStore.cs`（枚举末尾追加）、`JournalCompactor.cs`（`NeverDrop` 一行）、`SyncCommand.cs`（接线），**未动 Engine / Leases / JournalCommand / CommandLine / docs**；`AuditReportTests` 15 项全绿（7 项既有 + 8 项新增；第 9 项是端到端那条）；**NAS 离线，12 项 SMB 跳过是预期；本卡不构成 NAS 验收。**

### 44.5 仍然存在的风险 / 没做的事

1. **阈值不可配**：`MaxReports` / `MaxAgeDays` 现在是常量，任务定义与 CLI 都没有开关（要改 `TaskDefinition` 契约，得报 t34）；真要按任务调，下一刀再说。**文件名里的时间是「报告时间的唯一来源」**：报告被人在外部改名（比如 `audit-old.md`）之后就彻底不在清理范围内了——这是有意的（认不出就不动），代价是目录可能被改名文件塞满。
2. **同一秒撞名的 `-N` 后缀在排序里只是「同一时间的次级序」**，不是严格写入顺序：极端情况下（同一秒内 ≥2 份）被清掉的那份可能与「你以为最旧的」差一个后缀；影响仅限于「多留一份」或「少留一份同一秒的」，不会误删新报告（时间相同即同批）。**排序在内存里做**：`SelectExpired` 把全部认得的文件名装进一个 `List`；30 份的上限下这无所谓，但如果有人手工塞进十万份合法命名的文件，这一步会占几十 MB；没有做流式 Top-N（不值得）。
3. **不做跨轮去重**：如果某一轮「记录已落、删除失败」，下一轮会再判成候选并**再写一条记录**，journal 里可能出现同一文件的两条 `AuditReportPurged`；这是保守的方向（多一条记录 ≠ 少一份证据），但「一个文件到底被删了几次」得按记录时间读。

### 44.6 顺带观测到的一条 flake（不是本卡引入，转交 Card I 的后续）

- **现象**：`FileLeaseProviderTests.并发接管过期租约_恰好一个成功` 在全量跑里**间歇**失败（本卡自测约 1/8：单跑 10 次全绿，全量跑 3 次里红 1 次）；失败信息是**竞争者线程抛了异常**：`The file '…\round-N\lease.json' already exists.`，来自 `FileMode.CreateNew`——说明 `TryAcquireAsync` 在接管路径上把 `IOException`（`ERROR_FILE_EXISTS` 80）漏出了方法边界，没有落进「可重试 / 明确结论」两条分支。
- **处置与门禁口径**：本卡**没有改它**——`src/FileSync.Storage/Leases/**` 是 Card I 的所有权范围，而且这是 Card I 自己的用例在守的东西，不该由旁路卡替它改断言或改实现；处置建议是 `TryAcquireAsync` 里 `CreateNew` 的 `IOException`（文件已存在）应当归入「被别人抢先 → 重试或返回 `Acquired=false`」，而不是向上抛，修完把这条用例连跑 20 轮确认；本卡报告的 **752 / 740 / 12 / 0** 是不含这条 flake 的那两次全量跑的数字，三次全量跑里有两次全绿、一次只红这条（与 `reports/` 保留策略无关的文件）。

## 46. 2026-12-14：Card M —— 租约「已存在」改为读错误码（消灭 47% 复现率的缺陷）+ 内存采样单次快照

### 46.1 缺陷本体（已定位到行）

- **位置与根因**：`FileLeaseProvider.TryCreateExclusive` 的 `catch (IOException) when (File.Exists(_leasePath))`——**事后 stat**。「CreateNew 失败是因为目标已存在」这个事实**在异常的 Win32 码里**（80 `ERROR_FILE_EXISTS`），但守卫不读码，而是异常发生之后**再 stat 一次**。接管路径上（`TryTakeOverAsync` → 抢占的 `File.Move` 把 `lease.json` 移走 → 另一个竞争者又把它移走 → 本线程 `CreateNew` 抛 80）「异常已发生」与「stat 求值」之间文件可能已经不在 → filter 不成立 → `IOException` **漏出方法边界**。
- **语义后果**：不是「测试难看」——`TryAcquireAsync` 的契约是返回 `Acquired=false` + `Reason`，抛异常会让上层把一次**正常的并发竞争**当成磁盘/权限故障。**依据**：`work-night-exec/CARD-M.md`；取证与定位见 `work-night-exec/REPORT-flake-1700.md` §2/§3/§5（15 轮全量，7 轮失败 = 47%；单跑该用例 2/20 = 10%）；**本节不重复取证，只记修法与验证。**

### 46.2 修法

- **新增 `src/FileSync.Storage/LeaseFileErrors.cs`**（`public static`，与 `AtomicFileReplace` 同级做法，不是测试 seam）：`IsAlreadyExists(ex)`——Win32 80 / 183；`IsPathNotFound(ex)`——Win32 2 / 3；`Win32Error(ex)`——取码，**认不出返回 `null`**；两个判定函数在认不出时一律返回 `false`（= 异常继续上抛）。方向是刻意的：把「磁盘满/权限」当成「有人持有」会让故障静默消失，反过来只是多报一次错、上层可重试。
- **`TryCreateExclusive` 的 catch → `catch (IOException ex) when (LeaseFileErrors.IsAlreadyExists(ex))`**；**`TryTakeOverAsync` 抢占的 `File.Move` 加一条 `catch (IOException) when (LeaseFileErrors.IsPathNotFound(ex))`**：源文件被移走有时不是 `FileNotFoundException` 而是带 2/3 的 `IOException`，与既有 `FileNotFoundException` / `DirectoryNotFoundException` 同语义（别人先动了，可重试）；其余 `IOException`（含共享冲突、SMB rename 不可用）**照旧上抛**，语义保留为「可重试的失败结论」。
- **catch 清单（`FileLeaseProvider.cs` 全文审过，逐条说明「依赖的是竞态下会变的状态吗」）**：①`TryCreateExclusive` 的 `catch (IOException) when (File.Exists(_leasePath))` → **改**为码判定 80/183（事后 stat 在接管路径上必漏，本卡缺陷）；②`TryTakeOverAsync` 抢占 `File.Move` 的 `catch (IOException)` → **加一条码判定前置**（2/3 → 失去竞争），其余原样（竞态里源文件消失的码路径原来落进「无法重命名」分支，结论对但原因不准；判据是码不是 stat）；③抢占的 `catch (FileNotFoundException)` / `catch (DirectoryNotFoundException)` → **留**（类型即结论，不依赖事后状态）；④抢占的 `catch (UnauthorizedAccessException)` → **留**（Windows 并发 rename 实测抛的就是它，§42 的老坑，类型即结论）；⑤`ReleaseAsync` 的 `File.Delete` 的 `FileNotFoundException` / `DirectoryNotFoundException` → **留**（目标状态已达成，类型即结论）；⑥`Read()` 的 `FileNotFoundException` / `DirectoryNotFoundException` / `IOException` / `UnauthorizedAccessException` → **留**，包成 `Corrupt`（「读不懂」），**绝不**返回 `NotFound`，这里没有「事后 stat」；⑦`TryReplace` 的 `catch (IOException)` → false / `catch (ex is IOException or UnauthorizedAccessException)` → false → **留**（续租/替换失败就是失败，返回 false，不区分原因，也不 stat）；⑧`TryDeleteTemporary` 的 `if (File.Exists(path))` 然后 delete → **留**（只用于删**自己刚建的 GUID 临时文件**，删不删都不影响互斥；此处的 `File.Exists` 不是判定依据，是省一次异常）。
- **净改动**：2 处 catch 改判据（1 处替换 + 1 处新增更精确的分支），6 处 `File.Exists` 里只有 1 处是「判定依据」——已全部消灭；剩下的 1 处是删除前的存在性检查，与竞争结论无关。

### 46.3 用例（新增 22 项，`749 → 779` 中本卡 +27、其中 5 项来自既有类加强）

- **`tests/FileSync.Tests/LeaseFileErrorsTests.cs`（新文件，16 项）**：①80 / 183（`FakeWin32Exception` 包装路径）→ true，嵌套/`AggregateException` 内层也算；②**真实现象钉**：真跑 `FileMode.CreateNew` 撞已存在 → `IOException`，`HResult 0x80070050`、Win32 80 → true；③**真实现象钉**：真跑 `File.Move(src, taken, overwrite: false)` → Win32 80、`InnerException` 为 null；④**真实现象钉**：真跑 `File.Move` 源不存在 → `FileNotFoundException`，`IsPathNotFound` → true；⑤39 / 5 / 2 / 3 / 32 / 87 / 0 → false；⑥**认不出 → false**（`new IOException()` / 内层非 `Win32Exception` / 非 IO 异常 / `null`）；⑦`IsPathNotFound` 的 2/3 → true，其余 false；⑧`Win32Error` 取码与回落顺序。
- **`FileLeaseProviderTests.cs`（+3 项）**：⑨**`接管路径_失败方必须是Acquired为false带原因_而不是抛异常`**——10 轮 × 4 真线程，断言「成功数 ≤ 1」（与既有同口径，**没放宽**）+「失败方 `Acquired=false`、`Lease=null`、`Reason` 非空」+「线程里**没有**异常」；这条是缺陷的正面回归钉：只看成功数的用例会让「抛异常」藏起来（抛异常时成功数也是 0，看起来只是「全输」）；⑩`文件确实已存在_CreateNew撞已存在_返回未获得而不是抛异常`（首次获取路径的回归钉）；⑪**`非已存在的IOException必须上抛_不许被吞成有人持有`**——两种不依赖机器状态的造法：父级是普通文件（实测 Win32 **183**，断言它上抛而不是被吞）、路径含非法字符。

### 46.4 变异检验（临时改回 `File.Exists` 版，**过程未提交**）

- **结果**：同一 filter 连跑 20 次（`并发接管过期租约_恰好一个成功` + 新增的接管路径用例），变回 `when (File.Exists(_leasePath))` → **14 / 20 失败（70%）**（失败轮 14：新增用例 12 轮、既有用例 4 轮，两轮同时红）；改回码判定（当前实现）→ **0 / 20 失败（100% 全绿）**。变异版的失败消息正是取证报告里那句 `IOException: The file '…\takeover-reason-6\lease.json' already exists.`（从 `RunConcurrentlyCollecting` 冒出）；日志：`work-cardm-mutation/logs/mut-run-*.log`、`logs-fixed/fix-run-*.log`（收口时随 `work-*/` 一起删，数字已在本节）。
- **变异检验的价值直接体现**：既有用例只抓到 4/20，新增用例抓到 12/20——且新增用例抓到的每一轮都是「异常冒出」这个真原因，而既有用例抓到的是它的二阶表现（成功数不对）。

### 46.5 同时修的第二件事：内存采样器的「两次读取不同快照」

- **现象与修法**：`ProcessMemorySampler.Sample()` 原来先 `_process.Refresh()`（.NET 自己读一遍 ProcessMemoryInfo）再单独调 `GetProcessMemoryInfo()`，两次读取之间隔几百微秒到几毫秒，全量并行负载下工作集可能正在回升，于是偶尔出现 `PeakWorkingSetSize < WorkingSetSize`（1/15 轮）；修法=删掉 `_process.Refresh()`，**只读一次** `GetProcessMemoryInfo`——Windows 在同一个 `PROCESS_MEMORY_COUNTERS_EX` 里同时给出 `WorkingSetSize` 与 `PeakWorkingSetSize`，两者同源同刻，`Peak ≥ Current` 在该结构里恒成立；**没有**用「允许负向抖动 / Peak ≥ Current − 1MB」收场——那是把量具缺陷写进断言，真实回落会被一起放过。
- **新增用例**（`MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立_来自单次快照`）：200 次连续采样 + 真实分配抖动（每次 +256 KB，攒够 16 块丢一半），每次都断言 `Peak ≥ Current`；不靠运气撞窗口，靠次数。

### 46.6 门禁（本卡收口数字）

- Build：**0 warning / 0 error**（11 projects）；Test：**779 项 = 767 通过 / 12 跳过 / 0 失败**（基线 752 = 740 通过 / 12 跳过 → **只增不减**，+27）；`dotnet format FileSync.sln --verify-no-changes --no-restore`：干净（exit 0）。
- **全量复跑 8 次：7 次全绿，1 次红**（`766 通过 / 1 失败`）——那次的 `[FAIL]` 全名没抓到（用的是 `grep | tail` 管道，日志被 `rtk` 压缩掉了），是**未定性的一条**，见 §46.7 第 4 条；租约与内存两条已知 flake 在后续 6 次全量里**都没有再出现**。
- **文件**：`src/` 只动 `FileSync.Storage/{LeaseFileErrors.cs, Leases/FileLeaseProvider.cs}` 与 `tools/FileSync.Experiments/Memory/ProcessMemoryProbe.cs`，新文件 2 个（`LeaseFileErrors.cs` / `LeaseFileErrorsTests.cs`）、改文件 4 个，**全部 CRLF**（`file` 逐个核对）；**未碰** `src/FileSync.Engine/**`、`Host/**`、`Journal/`、`docs/`。

### 46.7 踩到的坑（都实际花了时间）

- **坑1 `new Exception(...) { HResult = … }` 设不上 HResult**：现象=.NET 里 `HResult` 的 setter 对任意 `Exception` 都可调用，但 `IOException` 上的值会被换回内建值——探针打出来是 `0x80131620`（`COR_E_IO`），低 16 位 **5664**（`memcmp` 的 ordinal），第一批「伪造 80/183」的用例全部假红；根因=**测具**不是实现；对策=伪造 Win32 码只能走 `Win32Exception`（P/Invoke 形状）。
- **坑2 由此暴露了实现的真 bug（值得记）**：`Win32Error` 第一版「无条件取 HResult 低 16 位，非 0 就用」——对 `COR_E_IO` 会返回 5664，等于在「认不出」的地方**伪造**一个码，「认不出 → false」这条路从没被真正走到；对策=改成先认 `Win32Exception`（自身或 `InnerException`），再认 **FACILITY_WIN32 形状**（`0x8007xxxx`）的 HResult，其余一律 `null`；顺带解释了为什么顺序不能反：`Win32Exception` 继承来的 HResult 低 16 位写的是它自己的码，183 会读成 16567——先认类型再谈 HResult，两条路都不串味。
- **坑3 C# 方法名里不能有 `「」`**：`非「已存在」的IOException必须上抛` 这种命名直接 `CS1056`；对策=中文测试方法名可读性高，但引号必须换掉（改成 `非已存在的…`）。
- **坑4 `rtk` 压缩会吃掉 `dotnet test` 的 `[FAIL]` 行？**：不是——管道段写法不对时（`grep | tail`）只留最后一行；对策=要留下失败全名就得**先把整段输出落进日志文件再 grep**（§46.6 那次丢名就是这么丢的）。
- **坑5 `Directory.CreateDirectory` 撞「父级是普通文件」抛 Win32 183**（不是 5、不是 3）：这条对判定函数是「已存在」，但对租约**语义**不是；对策=所以 `IsAlreadyExists` 只能用在 `FileMode.CreateNew` 的那个 catch 里，用例 11 专门守这个边界（判据若扩散到方法体就会变红）。

### 46.8 明确没做的事

- **NAS 上的一切结论**：12 项 SMB 用例依然跳过（无环境）；`CREATE_NEW` 在真实 SMB 服务端是否原子**仍然未知**，本卡的「本机 NTFS 20 连跑全绿」不能延伸为 NAS 结论（同 §42.5）。**内存那条没有长跑**：新增用例是 200 次采样 × 单次进程，不是「全量并行 15 轮」；它是**机制钉**（单次快照）而不是概率验证，原 flake 1/15 的统计强度没有被本卡复现性复测（诚实记在这里）。
- **`TryAcquireAsync` 有界重试仍是 4 次**、`TryReplace` 仍不区分失败原因（续租失败就返回 false）——都不在本卡范围，未动。

## 47. 2026-12-14：阶段 3 第一刀 —— FSW 事件源（T3.1）+ 置脏 → 强制全量对账（T3.4）

### 47.1 背景：这一刀为什么从「标记」而不是「事件源」开始

- 本卡只做 **T3.1 + T3.4 的可独立验收切片**（事件源 + 标记 + 引擎接线）；T3.2（USN，要管理员，见 X1）、T3.3（SMB CN）、T3.5（F13 完整验收）与「后台调度」都没做（§47.6）。
- 规范只有一句「**FSW/USN/SMB CN 都只是 Dirty 提示，不是事实**」→ 三件事必须同时成立：①事件**进得来**（有界队列，满了要有明确信号）②进不来时**变成看得见的信号**（丢事件可以，假装没丢不行）③信号**必须能改变下一轮的行为**（置脏 → 强制全量对账），否则监控层就是装饰品。
- 只做事件源而不接线 = 「有提示但没人听」；只做标记而不做事件源 = 「有开关但没人按」。本卡两头都做，并且用**真实文件系统**验证。

### 47.2 做法

- **A 有界队列**（`src/FileSync.Abstractions/Changes/ChangeHintQueue.cs`）：容量固定；满时**不阻塞、不丢弃无痕**（`TryEnqueue` 返回 false + 置溢出状态 + 累计丢弃数）；出队时**溢出提示优先**（含义是「我们可能漏了别的」）；溢出提示 `RequiresReconcile=true`。
- **B FSW 事件源**（`src/FileSync.Platform.Windows/Monitoring/FileSystemWatcherChangeSource.cs`）：真实 `FileSystemWatcher`（`ReadDirectoryChangesW` 驱动），NotifyFilter 覆盖文件名/目录名/写入/大小；内部缓冲区溢出/监视失效 → `Error` 事件 → 转 `Overflow` 提示（**不**当作「没有变化」）；路径映射成端点内相对路径（换不了就退回根，提示本身仍有效）；`IsReliable => false`；**UNC/SMB 路径明确拒绝**（抛 `NotSupportedException` 指向 T3.3）。
- **C 置脏标记**（`src/FileSync.Engine/Monitoring/DirtyFlag.cs`）：独立小文件 `<stateRoot>/monitor/dirty.json`（临时文件 → 原子替换）；**不落 journal**（提示频率高，且需要的是可覆盖的「脏位+代数」，追加日志表达不了「清脏」）；**代数 + 比较并交换**清脏（代数变了 = 扫描期间又来了新变化 → 不许清）；读不出来（损坏/被占用）→ **保守按脏**（代数 0，「不知道」不等于「干净」）；置脏是**合并**的（第一次的原因被保留，它是最早的线索）。
- **D 监控编排**（`src/FileSync.Engine/Monitoring/ChangeMonitor.cs`）：提示 → 置脏；「必须对账」的提示（溢出/来源丢失）单独计数；**恢复未收敛时抛 `RecoveryBlockedException` 拒绝启动**（监控启动永不早于 Recovery 完成）；监控层**不产生删除结论**、不改基线、不写用户文件。
- **E 引擎接线**（`SyncEngine`）：`SyncEngineOptions.MonitorStatePath`（默认 null = 不接入，**行为与阶段 2 完全一致**）；每轮开头读标记，脏 → `ForceFullScan`（不复用 checkpoint，与补偿对账、审计到期**同一条通路**）；跑完且**两侧扫描都完整** → 清标记（CAS），不完整 → **不清**；新增 `SyncRunResult.ReconcileRequired / ReconcileForced / ReconcileReason`；清标记失败（IO）不影响本轮结论（标记还在 → 下一轮再全量一次而已）。

### 47.3 为什么「强制全量」= 不复用 checkpoint 就够了

- 扫描 checkpoint 只在**扫描被打断**时存在（完整扫描会删掉 checkpoint）→ 「置脏 → 强制全量」的真实含义是**不复用被打断那轮留下的部分观察**，而不是「每次都重扫全树」。既符合规范（F09：不能靠目录时间戳判断没变），又不至于把监控变成「每来一个事件就全量重扫」的放大器。

### 47.4 门禁数字

- Build **0 warning / 0 error**（11 projects）；Test **803 项 = 791 通过 / 12 SMB 跳过 / 0 失败**（基线 779 = 767/12/0，**+24 只增不减**）；随机模型 40 种子 **40/40**；format 干净。
- **变异检验（3 处各改一行）**：静默溢出 → 3 条红；清脏代数比较失效 → 1 条红；引擎不接 `reconcilePending` → 2 条红。**共 6 条红，改回全绿**。
- **基线核对**：另开干净 HEAD worktree 跑全量 = **779 项 = 767 通过 / 12 跳过 / 0 失败**，与 §46 记录一致；本卡在其上 +24。
- 一次全量复跑出现两条红（`FileLeaseProviderTests.接管路径_失败方必须是Acquired为false带原因_而不是抛异常`、`RecoveryCrashTests.崩溃注入_旧目标已入回收区_恢复判行5并校验回收版本后继续提交`）：单独重跑**都绿**，第二次全量 791/791 全绿；前者与 §44.6 的「租约用例间歇失败」同源（已定性 flake），后者是崩溃注入用例负载敏感；**都与本卡无关**（本卡没碰租约与恢复代码）。

### 47.5 踩到的坑

- **C# 方法名里不能有 `「」`，也不能有 `*`**：`代数对不上时**不许清**()` 直接 `CS1002`（§46.7 已记过引号那条，这次又踩 `**` —— 中文测试名的代价）。
- **`dotnet format` 不管行尾，但仓库工作区是 LF**：本卡新文件按 LF 写（`git config core.autocrlf=true`）。
- **`JsonSerializer` 默认属性名大小写敏感**：`$$"""{"dirty":true,…}"""` 手工造标记文件读出来全是默认值 → **用例假绿**。修法：落盘格式显式定死 camelCase + 读时大小写不敏感（`PropertyNamingPolicy` / `PropertyNameCaseInsensitive`）。
- **`git worktree` 是并行写代码时的唯一安全姿势**：开工时主工作区里另一个 agent 正在改租约代码（`FileLeaseProvider.cs` 正在被写，且一度编译不过）→ 本卡搬到独立 worktree（`work-stage3/wt`，分支 `feature/stage3-monitor`）跑 build/test/format，最后合回主线。**两边文件所有权零重叠**（AGENTS.md §5）。

### 47.6 明确没做的事

- **USN 增量（T3.2）没做**：需管理员权限（X1 未闭环），真机未取证（`docs/已知限制.md` §6.1）；`IChangeSource` 抽象就是给它留的位置。
- **SMB Change Notification（T3.3）没做**：FSW 源对 UNC **明确拒绝**，不会假装在监控。
- **后台调度/常驻监控（Host 侧 `monitor` 命令）没做**：本卡只到「引擎能吃置脏标记」为止（→ §48）。
- **F13 完整验收（T3.5）没做**：本卡是「队列溢出 → 置脏 → 强制全量 → 变化被收敛」的**局部**闭环，**不是**「人为丢事件后系统整体收敛」的完整矩阵（→ §49）。
- **监控层仍不产生删除结论**：删除候选只能来自完整扫描 —— 本卡没有放松这条。

## 48. 2026-12-14：阶段 3 第二刀 —— Host `monitor` 命令（持续监控的用户可见面）

### 48.1 命令面

```
filesync monitor --task-id <id> [--interval 15m] [--poll-interval 1s] [--max-rounds <n>]
```

- `--interval`：周期轮次间隔（最终一致性的兜底），**`0` = 关闭周期轮次**（只在有变化时跑），默认 15m；`--poll-interval`：检查置脏标记的节奏（支持 `200ms`），默认 1s；`--max-rounds`：跑满多少轮就停（不给 = 跑到 Ctrl+C）。
- 退出码：0 正常结束 / 2 用法错误 / 3 配置非法 / 5 需人工处理（恢复未收敛）/ 6 端点不可用。

### 48.2 一次监控的生命周期

1. **启动序列（恢复 → 清理）**：恢复未收敛 → **拒绝启动**（退出码 5，带恢复报告）。这是硬约束「监控启动永不早于 Recovery 完成」，不是偏好。
2. **装事件源**：本地卷 → `FileSystemWatcherChangeSource`（自报 `reliable=false`）；远端（SMB）→ **不装**，并明说「该侧靠周期对账覆盖（T3.3 未实现）」。给用户一个「看着在监控、其实可能一直丢事件」的东西是最难查的故障形态。
3. **启动对齐轮**：先跑一轮同步（用户启动监控的动机多半是「让它开始同步」；顺带让 `--max-rounds` 立刻有意义）。
4. **循环**：置脏 → 变化触发一轮（引擎据此**强制全量**）；否则看周期是否到了。轮次之间至少隔一个 `--poll-interval`。
5. **失败轮**：记失败并把「下一轮先做恢复」置真 —— 上一轮可能留下了半个操作，下一轮必须先让恢复器收敛。

### 48.3 引擎接线（复用第一刀，没有新发明）

- 每轮走同一个 `SyncEngine`（读标记 → 脏就强制全量 → 两侧扫描完整才清标记）；轮次本身**不做删除结论**（删除候选只能来自完整扫描，这条不变量没被放松）；审计配置沿用**任务定义**（`AuditOptions.Resolve`：monitor 是长期进程，按任务里配的周期走更符合直觉）。

### 48.4 门禁数字

- Build **0 warning / 0 error**；Test **814 项 = 802 通过 / 12 SMB 跳过 / 0 失败**（上一刀 807 + 本卡 7）；随机模型 40 种子 **40/40**；format 干净。
- **新增用例（7 条，`tests/FileSync.Tests/HostCliMonitorTests.cs`）**：缺 `--task-id` → 2；任务不存在 → 3；`--interval` 非法 → 2；`--max-rounds` 非法 → 2；跑满轮数后正常退出并报告轮数与事件源；**变化提示真的触发一轮并把新文件同步过去**（端到端）；journal 中间损坏 → 拒绝启动（5）。

### 48.5 踩到的坑（都实际花了时间）

- **`StopAsync` 不唤醒消费者 → 监控命令退不出来（测试挂死 15 分钟）**：`WatchAsync` 在信号量上等，`StopAsync` 只关 watcher 不唤醒等待者 → `await monitorLoop` 永不返回。修法：停止标志 + 释放一次信号量唤醒消费者；等待循环每轮检查停止标志。顺带发现 `SemaphoreSlim` 被 `Dispose` 后等待者会拿到 `ObjectDisposedException` → **不释放**信号量（不触碰 `AvailableWaitHandle` 时它不需要释放），并在 `WatchAsync` 里兜住该异常。
- **`--poll-interval 200ms` 被自己的时长解析拒绝（退出码 2）**：审计那份解析是「小时/天/分钟」档（用户照着 `--audit-interval 24h` 学的），监控要毫秒精度 → monitor 另写一份解析（**两处语法不同是故意的**，不是遗漏）。
- **「没有变化时 `--max-rounds` 永远跑不满」**：循环只在有触发时才跑轮 → `--max-rounds 1` 的命令永远不退出。修法：加**启动对齐轮**（§48.2 第 3 条）—— 既是可用性问题，也是语义问题：监控必须有明确的起点。
- **`dotnet test` 被超时打断后 testhost 会残留并锁住 artifacts 里的 DLL** → 下次构建报 `MSB3027 文件被 testhost 占用`。处置：按 PID 结束**自己**那次的 testhost（不要批量杀 —— 同机还有别的 agent 在跑测试）。

### 48.6 明确没做的事

- **T3.3（SMB Change Notification）没做**：远端侧现在**没有**事件源，靠周期轮次兜底，输出里明说。
- **T3.2（USN 增量）没做**：仍卡在管理员权限（X1）。
- **T3.5（F13 完整验收）没做**：本卡是「本地变化 → 置脏 → 强制全量 → 收敛」的**局部**闭环（→ §49）。
- **监控不是服务**：没有开机自启、没有崩溃重启、没有日志轮转；`monitor` 是一个前台命令。
- **空闲时段审计 / 限速（T2.6 剩余项）没做**：周期轮次目前是固定间隔，不区分忙闲。

## 49. 2026-12-14：阶段 3 第三刀 —— F13 验收：丢事件后仍然收敛（G3 门禁）

### 49.1 四条验收（`tests/FileSync.Tests/F13EventLossConvergenceTests.cs`）

- ①**队列溢出 → 置脏 → 强制全量 → 变化真的被同步过去**；②**事件全部丢失**（源什么都不报 = 事件全丢）→ 监控层毫不知情 → **周期对账兜住** → 变化仍然收敛；③**监控关闭时功能等价**：接入/不接入监控，同一份内容得到同一份结论（计划项数/复制数/删除数/删除许可/基线推进全部一致，且两边都真的同步过去了）；④**脏标记收口有 CAS 保护**，清掉之后再来一次变化仍然强制全量。

### 49.2 两条最值得记的结论

- **结论 1：兜底「事件全丢」的不是监控，是周期对账（T2.6）。** 两张卡**互相咬合**：监控负责「快」（变化后立刻跟一轮），周期对账负责「准」（哪怕一个事件都没收到也保证最终一致）。只做监控不做对账 = 丢一个事件就永久漏一个变更；只做对账不做监控 = 每次都要等间隔。本卡把两条路放进**同一个用例**跑通，就是为了让这个咬合关系有自动化证据。
- **结论 2：「功能等价」必须在同一个起点上比。** 第一版用例是「先跑一轮（接入监控），再跑一轮（不接入监控）」然后比计划 → 第二轮看到的是**已经同步完的世界**（0 项 vs 1 项），必然不等、用例红得莫名其妙。修法：造**两对内容相同但互不相干**的目录 + 各自独立的基线，再比两份结论 —— 「等价性」类用例很容易写成自欺欺人。

### 49.3 门禁数字

- Build **0 error / 0 warning**；Test **818 项 = 806 通过 / 12 SMB 跳过 / 0 失败**（上一刀 814 + 本卡 4）；随机模型 40 种子 **40/40**；format 干净。

### 49.4 踩到的坑

- **并行开发时 `artifacts/` 会互相锁**：另一个 agent 正在跑测试 → 锁住 `artifacts/bin/FileSync.Core.dll` → 我的构建报 `MSB3027 文件被 .NET Host 占用`。处置：**不抢**（批量杀进程会打断别人），改用 `-p:ArtifactsPath=<自己的目录>`。
- **覆盖 `ArtifactsPath` 时必须带结尾斜杠**：`$(ArtifactsPath)bin\...` 拼出 `artifactsbin\...`（少一个分隔符）→ 崩溃注入用例找不到 CrashWorker 程序集 → **8 条假红**。默认值 `$(RepositoryRoot)artifacts/` 自带斜杠，只有手动覆盖时才踩到。

### 49.5 明确没做的事

- **F13 的另一半没做**：故障注入矩阵 F13 还有「USN Journal 重建」这一路 —— 属 T3.2（USN 增量），仍卡在管理员权限（X1）。所以 G3 两条门禁**只亮了「事件队列溢出 / 事件全丢」这一半**，`docs/任务计划.md` §4 的 G3 勾选**保持未勾**（不能因为跑了几条用例就宣布门禁通过）。
- **`docs/故障注入矩阵.md` 的 F13 行没更新**（`docs/` 只读，唯一例外是 `任务计划.md` 的状态框）→ 需要监督者或文档所有者更新。
- **T3.3（SMB Change Notification）仍没做**：远端侧没有事件源，只靠周期对账。

## 50. 2026-12-14：阶段 3 第四刀 —— NAS 断开韧性（跨轮退避 + 退出码 + 修一个崩溃缺陷）

### 50.1 查出来四个问题（都不需要 NAS 就能复现）

- ①**CLI 直接崩**：NAS 侧数据目录（回收区落点）建不出来时 `Directory.CreateDirectory` 抛的 IOException 没人接 → `monitor` / `sync --run` / `recover` 全部**未处理异常、进程带崩**。
- ②**跨轮没有退避**：引擎的退避是**轮内**的（一次运行里重试到预算用尽：默认 20 次 / 60 秒），**轮与轮之间没有任何节流** → NAS 断一天 = 一天几千次无效 IO，且每次都写 journal（补偿标记）。
- ③**退出码永远是 0**：`monitor` 跑完（NAS 一直没通）也返回 0 → 脚本/CI 以为「同步正常结束」。
- ④**不可达与失败混在一起**：权限被拒这类「要人处理」的问题被算成普通失败轮 → 用户看不出「NAS 掉线」和「权限没了」的区别。

### 50.2 关键设计（`EndpointWaitPolicy`）

- **没有次数/耗时预算**：NAS 可能断几天几夜。「用完预算就永远不再试」比断线本身更糟 —— 那是**监控变成僵尸**。所以**封顶的是等待时长（默认 1 分钟），不是尝试次数**。
- **只处理可用性丢失**（`EndpointUnavailable` / `Timeout`）：权限拒绝、磁盘满重试没有意义 —— 那是人要处理的事，不该被退避掩盖。
- **恢复只能由「真的做成了 IO」确认**：`OnSuccess()` 只能由一轮成功的同步调用，「连上了」「路径能打开」都不算数（与 `EndpointAvailabilityTracker` 同一把尺子）。

### 50.3 关键设计（`MonitorLoop`，把调度从 Host 命令里抽出来）

- 调度循环是**纯调度**：轮次做什么由调用方给（`RoundRunner` 委托）→ 「NAS 断一整天」这种形态**在没有 NAS 的机器上几毫秒就能测**。
- 不可达 → 进入等待 → 到期才再试 → **不空转、不刷屏**；等待期间**本地变化照常记录**（置脏标记照常写）→ NAS 恢复后一轮强制全量收敛（这就是「最终一致性」在断线场景下的具体形态）；不可达之后的轮次**要求先做恢复**（上一轮可能留下了半个操作）；其它失败（权限、空间）也退避（5s 起），但**不算「NAS 掉线」**。

### 50.4 踩到的坑

- **不可达的 UNC 在环回地址上返回 3（路径不存在），不是 53（网络名找不到）**：`\\127.0.0.1\nosuchshare` 上没有这个共享 → Win32 给 `ERROR_PATH_NOT_FOUND`；真实 NAS 关机才是 53（实验五标定）。这提醒：**「共享掉线」和「共享名写错」在文件系统层分不开** → `TaskValidation` 里远端路径的「不存在」要交给探测层判（退出码 6），不能当配置错误（3）。
- **造「NAS 掉线」的任务定义时，回收区数据目录必须放在同一个共享里**：否则配置校验先失败（跨卷回收会退化成复制+删除 → 退出码 3），根本走不到「端点不可用」。这是既有规则（F15/跨卷回收）✓ 顺带被验证了一次。
- **测试不能靠真实时间睡觉**：等待时长、轮询间隔、抖动采样全部可注入，于是退避序列可以逐毫秒断言（5s/10s/20s/40s/60s 封顶）。

### 50.5 门禁数字

- Build **0 error / 0 warning**；Test **853 项 = 841 通过 / 12 SMB 跳过 / 0 失败**（上一刀 818 + 本刀 35）；随机模型 40 种子 **40/40**；本刀文件 format 干净（全仓扫描只报了**另一个 agent 的** `SyncEngineLeaseTests.cs`，不是我的文件，没动）。
- **新增用例（35 条）**：`EndpointWaitPolicyTests` 12（退避序列 / 封顶 / 无次数预算 / 抖动 / 恢复清零 / 非可用性错误不进等待 / 非法配置）；`MonitorLoopTests` 9（启动对齐 / 变化触发 / 周期触发 / 不可达进等待且不空转 / 不可达后要求先恢复 / 恢复后报告恢复过 / 其它失败也退避 / 等待期只打一次端点）；`HostCliMonitorUnavailableTests` 8+3 变体（退出码 6 / 不崩 / 本地文件一个不少 / 只报一次 / `sync`·`recover`·`monitor` 三个命令都 6 / `status` 不碰端点所以仍可用）。

### 50.6 明确没做的事

- **NAS 恢复后的真机行为仍未验证**：本卡的「恢复」是用假端点与假执行器模拟的，真机上的 SMB 断连错误码、恢复耗时仍要等 X2/NAS 回来标定。
- **T3.2（USN，要管理员）、T3.3（SMB CN，要 NAS）仍然阻塞**。
- **`monitor` 仍不是服务**：没有开机自启、没有崩溃重启、没有日志轮转。
- **空闲时段审计（T2.6 剩余）没做**：周期轮次目前是固定间隔，不区分忙闲。
- **`docs/使用手册.md` 没有 `monitor` 命令**（`docs/` 只读，唯一例外是 `任务计划.md` 的状态框），需要监督者或文档所有者补。

## 51. 2026-12-14：T2.4 真机验收 —— 租约锁与「两个客户端同时持有」缺陷

### 51.1 结论先说：那不是 flake，是产品缺陷 —— 互斥会被破坏

- 用「12 个测试进程并发 + 同盘 IO 抖动」施压，**修前第 1 波就中**：第 7 轮「并发接管有 2 个成功」、第 5 轮同样 2 个 → 12 个里 2 个红。不是「测试不稳」，是**两个客户端同时认为自己持有租约**（F10 类双写风险）。
- 背景：用户报告 NAS 已恢复可访问（`\\192.168.1.101\filesync`，探测 `SmbUnc`/`SMB`、原子创建支持、独占共享 `0x80070020`、`FileRenameInfoEx` 不支持 87）。本卡两件事：①把租约从「本机 NTFS 语义正确」推到真机可验证 ②清掉 §44.6 那条「未定性 flake」。

### 51.2 根因（三段交织，缺一不可）

- 接管是「重读确认 → 把 `lease.json` 改名到 `.claim.<guid>` → 校验 → `CREATE_NEW` 写新租约」：①C 读到「已过期的种子租约」被调度走 ②A 完整跑完接管，写下**仍然有效**的新租约 ③C 醒来执行抢占改名 —— **改名不校验内容**，把 A 的有效租约搬走 ④C 事后校验发现 LeaseId 不符 → 判「可重试」→ 重试第一步 `CREATE_NEW` 成功（`lease.json` 刚被自己搬空）→ C 也拿到租约。
- 被打破的假设是「`CREATE_NEW` 成功 = 独占」：它只在「没有人持有」时成立，而第 ③ 步能凭空把别人的有效租约搬走。

### 51.3 做法（两件事必须同时做）

- ①**接管锁**：`lease.json.lock` 以 `FileShare.None` 独占打开，把「重读 → 确认过期 → 搬走 → 建新」整段串行化；获取/续租/释放**都**进这把锁。**有界等待**默认 2 s（先写 500 ms，实测极端并发下四个竞争者全部等到超时 → 全输，与「两个成功」是同一类可用性缺陷，只是方向反过来）。只对 Win32 **32/33**（共享冲突）重试；磁盘满 39、目录只读 5、路径非法 123 一律上抛。锁文件**永不删除**（删锁与拿锁之间有窗口；崩溃留下的锁文件会变成永久死锁）。
- ②**判定收紧**：抢占后校验不符 → 尽力把文件放回原位 + **不重试**。只做这一步不加锁，会把「两个成功」变成「全输」（实测 0 成功）；只加锁不收紧，绕过锁的旧客户端仍能搬走有效租约。
- 代码：`src/FileSync.Storage/Leases/FileLeaseProvider.cs`（`TryEnterLeaseLock` / `RestoreClaimedFile` / 三处 `FileShare.None` 临界区）、`src/FileSync.Storage/LeaseFileErrors.cs`（新增 `IsSharingViolation`，只认 32/33）。

### 51.4 真机验收（新命令 `lease-file`）

- 新增 `tools/FileSync.Experiments/LeaseFileCommand.cs`：跑**产品实现**、起 N 个独立进程，三件事各一条场景（首次抢占 / 过期接管互斥 / 锁持有区间是否重叠）。命令：`dotnet run --project tools/FileSync.Experiments -c Release -- lease-file --unc-server 192.168.1.101 --unc-share filesync --subdir night-lease --rounds 5 --clients 10 --out <原始数据>`。
- 结果（真实 NAS 5 轮×10 进程 / 本地 NTFS 对照组一致）：首次抢占成功数**每轮恰好 1**；过期接管成功数**每轮恰好 1**；锁持有区间重叠 **0 对**；失败方是否都带可读原因 = 是（「任务已被占用…」）。
- 报告落库：`docs/experiments/12-lease-file-real-nas.md`（含复现命令、原始表、根因、未验证清单）。

### 51.5 修后门禁

- Build **0 warning / 0 error**（11 projects）；租约用例 **33 项**（原 29 + 新增 4）全绿（新增：锁被占用→本轮不接管且一个字节都不写、锁文件残留不阻塞、续租/释放拿不到锁时不改不删、**并发接管在持续 IO 抖动下也只有一个成功**）。
- **变异检验**（必做）：把 `FileShare.None` 改成 `FileShare.ReadWrite`（等于没有互斥）→ **3/3 轮变红**，改回后 33/33 绿。
- **原施压条件复跑**：12 进程并发 × IO 抖动 × 2 波 → **0 失败**（修前第 1 波 2/12 红）；全量（排除并行会话正在改的两组监调用例）791 通过 / 12 跳过 / 0 失败（`--blame-crash` 那轮）；format 干净。

### 51.6 坑（都实际花了时间）

- **多编辑调用整体滚回**：一次 `edit` 里 6 处替换，有一处 oldText 不匹配 → **全部不生效**（看起来像「前几处成功了」，其实是上一次调用的结果）。改完必须 `grep` 确认锚点真的落盘。
- **变异脚本踩 CRLF**：Python 用 `newline=""` 读文件时行尾是 `\r\n`，按 `\n` 拼的多行锚点永远匹配不上 → 改成「只匹配单行片段 + 断言出现次数」。
- **全量套件被并行会话污染**：另一个 agent 在同一检出里改 `Host`/`Platform.Windows`，测试总数在 803↔807 之间跳，还出现过一次 **testhost 崩溃**（`--blame-crash` 复跑没复现）→ **结论：本轮不宣称「全量绿」，只宣称本作用域的绿**，并且没有碰他们的文件。
- **`dotnet test` 被一个残留的 `dotnet build` 进程拖住**（MSBuild 锁）→ 表现为「测试无限挂起」；查 `Win32_Process` 的 CommandLine 才看出是一个早先起床的 build，杀掉即恢复。

### 51.7 明确没做的

- **跨机器**多客户端验收：本次所有竞争进程都在同一台机器上，SMB 重定向器可能强化了共享模式语义，结论**不外推到真跨机**（需要第二台机器）。
- **时钟漂移**下的接管、**服务端重启/断线**期间的锁行为：未测（归 T2.5/T2.6 的故障注入）。
- **租约接线进 `SyncEngine`**（T2.4 第二刀）：破坏性操作前校验 `LeaseId`、心跳续跑、错误呈现，都没做（→ §52）。
- 新建的 `lease.json.lock` 会在任务数据目录长期存在（几字节，有意为之），孤儿临时文件清理器**不认**它（命名不符合临时文件约定），这点没写测试。

## 52. 2026-12-15：T2.4 第二刀 —— 把租约接进 `SyncEngine`

> 上一刀（§51）把租约实现修好了（互斥 + 真机验收），但它当时**还是一段没人调的库代码**：
> 引擎完全不知道租约存在，破坏性动作前没有任何「我还持有吗」的校验。
> 本刀补的就是这条线：拿不到租约不启动、租约丢了不执行。

### 52.1 接入点（四个同步点，顺序就是语义）

| 时机 | 调用 | 失败时 |
|---|---|---|
| 开跑前 | `LeaseSession.AcquireAsync` | 抛 `LeaseNotHeldException`：**整轮不启动**，一个字节都不读写 |
| 每次尝试开头 | `RenewAsync` | 抛 `LeaseLostException`（退避等待可能已经吃掉大半个租约） |
| **执行破坏性动作之前** | `VerifyAsync`（查询当前持有者必须还是我们） | 抛 `LeaseLostException`：扫描与计划都作废，但**一个文件都不动** |
| `finally` | `ReleaseAsync`（用 `CancellationToken.None`） | 吞掉 IO 失败：释放失败顶多让别人等到过期，把成功的同步变成失败才是事故 |

配置面只有两个旋钮：`SyncEngineOptions.Lease`（`LeaseWiring { Provider, Duration }`，
默认 1 分钟）与结果上的 `LeaseId` / `LeaseVerifiedBeforeExecution`（可观测）。
**`Lease` 为 null 是默认值，行为与阶段 2 完全一致** —— 这条由用例钉住。

实现上把 `RunAsync` 拆成「租约壳（try/finally）+ `RunRoundAsync`（原编排）」，
而不是把 200 行原编排整体缩进一层：diff 更小、review 更容易，也不容易在缩进里改错东西。

**预览模式不拿租约**：预览只读不写，没资格把正在同步的那个客户端挡在外面（有用例）。

### 52.2 为什么没有后台心跳定时器

定时器要同时管住「用户取消 / 抛异常 / 正常释放」三条路径不能泄漏，而它换来的只是
**更早发现丢失**；阶段边界续租 + 执行前复核已经保证了真正重要的那条：
**丢了之后不会再有破坏性动作**。真心跳要和 Host 的后台调度（T2.6 定时器）一起做，
免得两套时间源互相打架。

**如实记一条残余风险**：单轮扫描超过租约时长（默认 1 分钟）时，别人可能在这期间接手；
我们的表现是「执行前复核失败 → 整轮放弃」，不会双写，但这一轮白跑。
要更好看，要么缩短单轮，要么上真心跳 —— 都留给后面。

### 52.3 用例（7 项，新文件 `SyncEngineLeaseTests`）

真 NTFS 临时目录 + 真实端点 + 可编程假提供方（能让它在第 N 次调用失败）：

1. 不配租约 → 行为完全不变（`LeaseId` 为 null，复制照旧）；
2. 租约被他人持有 → 整轮不启动：B 侧**一个文件都没有**，不扫描、不续租、不释放；
   异常里能读到持有者与租约号；
3. 正常持有 → 结果带 `LeaseId`、执行前复核过、结束后按 `LeaseId` 释放；
4. **执行前发现已被接管** → 抛 `LeaseLostException` 且 B 侧一个文件都没有（复核点确实在执行之前）；
5. 续租被拒 → 立刻停，且没走到复核、没执行；
6. 预览模式不拿租约；
7. **真 `FileLeaseProvider` 串联**：第一个客户端用真文件租约占住任务，引擎（同样用真提供方）
   拿到 `LeaseNotHeldException`，且 B 侧一个文件都没写。

### 52.4 变异检验（3/3 变红）

| 变异 | 结果 |
|---|---|
| 拿掉执行前 `VerifyAsync` | 用例 4 变红 ✓ |
| 预览模式也去拿租约 | 用例 6 变红 ✓ |
| 每轮尝试开头不续租 | 用例 3/5 变红 ✓ |

还原后哈希一致（脚本 `work-nas-probe/mutation-lease-wiring.sh`，非交付物）。

### 52.5 坑：变异脚本还原后必须重新构建

变异脚本最后一轮把「不续租」版本编译进了 `artifacts/`，脚本只还原源码忘了 `build`；
随后 `dotnet test --no-build` 用的是**最后一次变异的二进制**，于是刚全绿的用例突然红 ——
差点被当成偶发 flake 去查。教训：**变异检验的收尾动作是「还原 + 重建 + 复跑」三件**，
脚本里已补上重建这一步。

### 52.6 门禁

- Build：**0 warning / 0 error**（11 projects）。
- `SyncEngine` 全套 **32 项**绿（含本刀新增 7 项）。
- 全量：**854 项 = 842 通过 / 12 SMB 跳过 / 0 失败**（本机；SMB 12 项需 `FILESYNC_PROBE_SMB_ROOT`）。
- `dotnet format --verify-no-changes`：干净。

### 52.7 没做的

- **Host 侧开关**（「多客户端模式」/ `--lease`）没接：`Host/Commands` 此刻正被并行会话改（阶段 3 监控），
  按文件所有权规则让开；引擎这层已就绪，Host 只需决定「这个任务要不要接管」。
- 真心跳定时器、跨机验收、时钟漂移：同 §51.7。


## 53. 2026-12-15：T2.6 空闲时段审计（窗口判定 + 引擎接线验证）

> 原本这一轮打算做 **T2.7 真实 NAS 验收矩阵**（脚本都写好了），跑到一半 NAS **掉线**：
> `ping 192.168.1.101` 丢包 100%、445 端口不可达、`Test-Path \\192.168.1.101\filesync` 为 False。
> 于是改做一件不依赖 NAS 的事 —— T2.6 里明写的「空闲时段审计」。
> 验收脚本保留在 `work-nas-probe/t27-acceptance.sh`（非交付物），NAS 回来后直接重跑。

### 53.1 为什么需要「空闲时段」

强制全量对账要遍历整个任务（10 万文件量级），白天跑会抢 IO、拖慢 NAS 和用户机器。
用户真正想要的是「**夜里自己默默查一遍**」。这不是可有可无的打磨：
没有它，用户只能在「审计太频繁影响使用」和「干脆别审计」之间二选一。

### 53.2 设计（只拦「计划内」审计）

`AuditIdleWindow { Start, End, TimeZone? }`（默认 UTC，Host 传 `TimeZoneInfo.Local`）：

- `Contains`：`[Start, End)`，**支持跨午夜**（22:00–03:00 = `t >= 22:00 || t < 03:00`）；
- `NextStart`：下一个窗口起点（在窗口内则给明天那个），用于把「下次最早可能到期」报准；
- `Validate`：`Start == End` 直接拒绝 —— **空窗口等于「永远不审计」**，这是一个必须显式拒绝的配置错误。

判定顺序不变，只在「满间隔」那一条上加窗口：

| 触发 | 受空闲时段约束？ | 理由 |
|---|---|---|
| 从未审计过 | ❌ 不受 | 首轮必须有全量基线 |
| 时钟回拨 | ❌ 不受 | 否则「距上次审计」恒为负 → 永远等不到 |
| 轮数超限 | ❌ 不受 | 与时间无关的第二把尺子，存在意义就是「不许无限推迟」 |
| 满间隔（计划内） | ✅ 受 | 这才是「白天别扫盘」要拦的那件事 |

新增原因 `AuditReason.OutsideIdleWindow`，**与 `NotYetDue` 分开报**：
一个「还没到时间」，一个「到了但不在窗口」，混在一起用户会以为周期配错了。

顺带修正一处口径：未到期时对外报的 `NextDueUtc` 现在也过一遍窗口 ——
否则 `status` 会报一个「落在窗口外、永远不可能审」的时刻。

### 53.3 用例（13 项纯逻辑 + 2 项引擎级）

纯逻辑（`AuditIdleWindowTests`）：不配窗口行为不变 / 窗口内到期即审 / 窗口外推迟并报原因 /
未到期报的时刻也在窗口内 / 三个硬触发都不被窗口拦 / 跨午夜 5 个边界点 / 跨午夜 `NextStart` 三种情形 /
按时区而非 UTC 解释（+08:00 的 02:00–05:00 = UTC 18:00–21:00）/ 空窗口必须拒绝。

引擎级（`AuditScheduleEngineTests` 追加 2 项，真实 NTFS + 真实端点）：

| 用例 | 验的是什么 |
|---|---|
| 窗口外到期_推迟到下一个窗口_而不是未到期 | 首轮（硬触发）审 → +25h 落在 01:00（窗口外）→ **不强制全量且不推进审计时间** → 再 +1h 进窗口 → **补上那次审计**（推迟 ≠ 丢失） |
| 窗口内到期_照常强制全量 | +26h 落在 02:00 → 正常审计 |

### 53.4 变异检验

把 `Contains` 改成恒 `true`（等于窗口不存在）→ **7 项变红**（6 个窗口用例 + 引擎推迟用例）；
还原后 55 项 Audit 用例全绿。

### 53.5 坑

1. **C# 标识符不能带「」**：用例名 `…_且不是「未到期」()` 直接编译失败（50 个 error）。
   更阴的是紧接着 `dotnet test --no-build` **用旧二进制跑出「53 通过」** ——
   构建失败与测试通过同时出现时必须先看构建，否则会拿一个假的绿去写 commit。
2. **Git Bash 对 UNC 只能读、不能建目录**：`mkdir '//host/share/x'` 报
   `No such file or directory`，`mkdir -p` 更糟（会先尝试创建 `//host` 然后 EROFS）。
   NAS 侧的建目录/写种子文件一律走 PowerShell 脚本（`nas.ps1`），bash 只负责本地侧与调 CLI。
3. **PowerShell 5.1 按 ANSI 读 .ps1**：UTF-8 无 BOM 的中文脚本会「字符串缺少终止符」；
   要么写 BOM，要么脚本里不写中文。
4. `New-Item -ItemType Directory -Force` 在 UNC 上建**多级新目录**会报「找不到网络路径」，
   用 `[System.IO.Directory]::CreateDirectory()` 才行。

### 53.6 门禁

- Build：**0 warning / 0 error**。
- Audit 相关 **55 项**绿（13 + 2 为本刀新增）。
- 全量：**871 项 = 859 通过 / 12 SMB 跳过 / 0 失败**。
- `dotnet format --verify-no-changes`：干净。

### 53.7 没做的

- **Host 侧 `--audit-idle-window` 开关**：`Host/Commands` 仍属并行会话的工作面，按文件所有权让开；
  引擎这层已就绪（`AuditScheduleOptions.IdleWindow`，`TaskWorkspace.BuildEngineOptions(audit:)` 直接透传）。
- 空闲时段内的**限速**、**分级扫描**（T2.6 另外两项）、后台定时器：未做。
- T2.7 真实 NAS 验收：NAS 掉线，脚本就绪待重跑（四类验收里「断线恢复」「权限撤销」仍需管理员权限，
  见 `docs/experiments/10-真实NAS实测-能力矩阵与空侧数据破坏.md` §7）。

## 54. 2026-12-15：T2.2 凭据部分 —— 凭据走 Windows 凭据管理器（不落明文）

> NAS 仍然掉线（`ping` 丢包 100%、445 不可达），T2.7 验收继续挂着；
> 于是做 T2.2 里唯一还没动的部分：**凭据**。
> 规范要求「凭据走 Windows Credential Manager / DPAPI，**不得落明文配置/日志**」（`docs/任务计划.md` §2）。

### 54.1 为什么不是「自己加密一个文件」

自己加密就得自己管密钥，密钥又得有地方放 —— 最后往往会退化成「配置文件里一串 base64」，
一旦进了日志/备份/工单截图就是泄密。凭据管理器是 OS 提供的、按用户加密的实现：
**我们既不决定算法也不持有密钥材料，磁盘上根本没有明文。**
所以这一刀只做「把凭据交给 OS」，不做任何自定义加密（DPAPI 也是同一类方案，此处不需要）。

### 54.2 实现（`src/FileSync.Platform.Windows/Credentials/`）

`WindowsCredentialStore` + `Native/CredentialNative.cs`（`CredWriteW` / `CredReadW` / `CredDeleteW` / `CredFree`，
通用凭据 + `CRED_PERSIST_LOCAL_MACHINE`）。几条刻意的选择：

| 选择 | 为什么 |
|---|---|
| 目标名按**共享**归一：`\\NAS\Share\项目\A` → `FileSync:\\nas\share` | 同一个共享有无数种写法，凭据不该「配了却不生效」 |
| 目标名里**不含密钥材料** | 它可能出现在 `cmdkey /list`、日志、截图里 |
| 密钥块 **UTF-16LE** | 与 Windows 自己的密码块一致，中文/①②③ 往返不变形 |
| 超 2560 字节（`CRED_MAX_CREDENTIAL_BLOB_SIZE`）**明确拒绝** | 让系统截断的话，密码只会在认证时以「失败」出现，几乎无法排查 |
| 不抛异常，返回 `CredentialStoreResult` | 「没配凭据」是正常状态，不是 bug；调用方要能按状态降级 |
| 错误分类含 `EnvironmentUnsupported`（Win32 1312） | 服务账户/CI 没有交互式登录会话，要说人话，而不是甩一个数字 |
| `StoredCredential.ToString()` 遮蔽密钥、结果对象与消息**永不含密钥** | 凭据对象最容易被顺手打进日志 |

### 54.3 用例（15 项，真写当前用户的凭据管理器）

真存真读真删（目标名 `FileSync:test-<guid>`，用完即清，跑完 `cmdkey /list` 无残留）：

1. 保存后能读回，用户名与密钥一字不差（含中文与 ①②③）；
2. 删除后读不到，且删除**幂等**（不存在也算成功）；
3. 不存在的目标返回 `NotFound` 而不是抛异常；
4. 同名目标重复保存 → 后写覆盖前写；
5. 空目标 / 空用户名 / 空密钥 → 拒绝（3 个 Theory）；
6. 超长密钥 → 明确拒绝且消息里**不含密钥内容**；
7. `StoredCredential.ToString()` 与结果对象都不泄露密钥；
8. 端点路径归一化 5 种写法 → 同一目标名（另加一条：不同共享必须不同）。

环境差异用**显式断言**处理：没有交互式登录会话时 `Save` 返回
`EnvironmentUnsupported`/`AccessDenied`，用例断言「确实是这两个码之一」后跳过后续步骤 ——
不是静默通过（拿到别的错误码照样红）。

变异检验：让 `TryRead` 返回空密钥 → **2 项变红**；还原后 15/15 绿。

### 54.4 门禁

- Build：**0 warning / 0 error**。
- 凭据用例 **15 项**全绿；全量 **886 项 = 874 通过 / 12 SMB 跳过 / 0 失败**。
- `dotnet format --verify-no-changes`：干净。
- `cmdkey /list | grep -c 'FileSync:test'` = **0**（无残留）。

### 54.5 这一刀没做的（T2.2 剩下的）

- **CLI 接线**：`task add --credential` / `credential set|list|remove` 子命令没做（`Host/Commands` 属并行会话工作面）。
- **凭据过期诊断**：认证失败（Win32 1326 / 86）与「凭据存在但过期」的区分还没做。
- 真正**使用**凭据去连 NAS：目前连接完全依赖 Windows 重定向器读取凭据管理器里的条目，
  我们只保证「能把它写进去、读回来、删得掉」；端到端（写入 → 同步成功）需要 NAS 在线才能验。

## 55. 2026-12-15：T2.5 首刀 —— 旧客户端恢复（F16）与时钟漂移的场景化验证

> NAS 仍未上线，T2.7 挂着。这一刀把 T2.5 里**不需要第二台机器**的两条先钉住：
> 分区恢复后的旧客户端（F16）与时钟漂移下的接管边界。
> 两条都是「租约语义」的场景级验证，补的是「单点行为都对，组合起来对不对」。

### 55.1 为什么这两条值得单独测

现有 33 项租约用例已经把单点都覆盖了（错误 LeaseId 不能续租 / 不能释放、过期可接管、容差内不接管），
但**没有人把它们串成一个故事**。而这正是真实现场的样子：

- **F16**：A 与 NAS 分区 → B 接管 → 分区恢复 A 继续干活；
- **时钟漂移**：两台机器的时钟差十几分钟，各以为自己是对的。

单点绿 + 组合错，是这类分布式语义最容易翻车的地方。

### 55.2 用例（`FileLeaseProviderTests` 追加 2 项，35 项全绿）

| 用例 | 串起来的顺序 | 守什么 |
|---|---|---|
| 分区恢复_旧客户端既续不了租也删不掉新持有者的租约 | A 拿租约 → B 时钟越过「到期 + 容差」后接管 → A 回来 | A 续租返回 false；A 用**自己那个过期 LeaseId** 释放**不删文件**；B 的租约完好、仍能续租 |
| 时钟漂移_容差之内不接管_越过容差才能接管 | 持有者正常 → 漂移方快 13 分钟 → 快 16 分钟 | 容差内接管被拒（否则「时钟快的机器」会踢掉正常持有者，比不互斥更糟）；越过容差才接管 |

时钟全部用注入的 `MutableTimeProvider` 推进 —— 生产代码里没有任何 `Thread.Sleep` 等过期。

### 55.3 变异检验

把 `IsExpired` 里的容差去掉（`ExpiresAtUtc < now`）→ **2 项变红**
（本刀的漂移用例 + 原有的「过期但未超时钟容差」）；还原后 35/35 绿。

### 55.4 门禁

- Build：**0 warning / 0 error**。
- 租约用例 **35 项**全绿；全量 **888 项 = 876 通过 / 12 SMB 跳过 / 0 失败**。
- `dotnet format --verify-no-changes`：干净。

### 55.5 T2.5 还缺什么

- **多进程**竞争矩阵（F10）：已有 `lease-file` 实验（12 进程 × 真机 NAS，§51）与
  「12 测试进程 + IO 抖动」施压（§51）；缺的是**多机**（需要第二台机器）。
- **分区**的真实网络层注入：本机权限下做不到（见实验 10 §7），目前用「两个时钟 + 同一份租约文件」
  模拟分区期的时钟差 —— 这覆盖了**逻辑**，不覆盖**重定向器行为**。
- **租约接线到 Host**（`--lease` 开关）与真心跳：见 §52.5。

---

## 56. 2026-12-15：伪删除防线的最危险形态 ——「链路恢复了，但服务端数据还没回来」

> NAS 断开 → 真机验收做不了 → 于是问一个**不需要 NAS** 的问题：
> **断线恢复之后，如果服务端的数据还没回来，本地文件会不会被当成「用户在 NAS 上删了」而删掉？**
> 这是 F04/F05 一类的数据安全问题，也是整个「最终一致性」叙事里最脆弱的一环。

### 56.1 为什么这是最危险的形态

- 补偿对账窗口（T2.3）的语义是「断线 → 下一轮禁止删除 → 再下一轮恢复删除权限」，**宽度只有一轮**。
- 真正危险的时序：**共享能连上了**（错误码不再是 53）**但里面的数据还没回来**（目录读出来是空的）。
  这时候扫描是「完整」的 → 判定器看到「B 侧没有 f.txt，基线里有过」→ 于是要删 A 侧的 f.txt。
- 实验五标定的恢复过程正是「错误码先变、可用性后变」；数据回来之前，
  **「远端看起来是空的」与「用户把远端删光了」在文件系统层分不开**。

### 56.2 做法：假端点三态 + 自称 SMB/UNC

`tests/FileSync.Tests/OutageDataNotBackTests.cs`：一个包着真实本地端点的开关端点，可切三态 ——
①**断线**（根枚举抛 `EndpointUnavailable`）②**连上了但整体为空**（根枚举返回空）
③**连上了但只缺一部分**（按名字过滤根枚举）。
关键：**它必须自称 `EndpointKind.SmbUnc`**（仓库里已有 `RemoteKindEndpoint` 这个先例）。

### 56.3 实测结论：三道防线接住了，但有一条语义边界

| 形态 | 结论 | 机制 |
|---|---|---|
| 断线后的**补偿窗口内** | 不删（删除项进 `SuspendedDeleteCount`） | `SuppressDeletions`（补偿窗口） |
| 远端**整体为空**（含补偿窗口关闭之后） | **本地文件一个不少**，且抛 `EmptySideGuardException` 要求人工确认 | 「一侧完整但空」保护（§34 真 NAS 事故留下的那道） |
| 远端**部分缺失**（少量，< 10 项） | 删除**照常传播**，但**进回收区可恢复** | 语义边界：与「用户在 NAS 上删了这几个」分不开 |
| 远端**部分缺失**（≥ 10 项） | FR-05 熔断**拒绝执行整份计划**，要人工确认 | 删除比例熔断（`MinDeleteItemsForRatio = 10`） |

最重要的一条：**防线不是「一轮宽限」** —— 补偿窗口关闭之后，「远端整体为空」依然被空侧保护拦住。

### 56.4 顺带补上的一个缺口：monitor 结束时的退出码少了一档

- 发现：空侧保护触发时，引擎抛 `EmptySideGuardException`；`monitor` 把它当成普通失败轮 → 结束时仍返回 **0**
  → 脚本以为「同步正常结束」。而这件事的性质是**要人拍板**（确认远端确实被清空）。
- 修法：`MonitorRoundOutcome` 新增 `RequiresManualIntervention`（与「失败」「NAS 掉线」三者分开计数）→
  `MonitorLoopReport.ManualRounds` → Host 侧 `MonitorCommand.ResolveExitCode(report)`（**纯函数**）给出三档：
  **6**（端点自始至终不可达）→ **5**（有轮次需人工处理）→ **0**（正常结束）。不可达优先于需人工处理。
- 监控**不会**因为一次「要人拍板」就退出：本地侧还在变化，仍然需要有人看着。

### 56.5 门禁数字

- Build **0 error / 0 warning**；Test **897 项 = 885 通过 / 12 SMB 跳过 / 0 失败**（本卡 +9；另含并行会话的新增用例）。
- 随机模型 40 种子 **40/40**；`dotnet format --verify-no-changes` **全仓干净**（本卡一度把 `switch` 的闭合花括号缩进写成 20 而非 16，格式门禁抓到了）。

### 56.6 踩到的坑

- **测「远端语义」必须一起伪造能力声明**：空侧保护只对 `EndpointKind.SmbUnc` 生效。
  我第一版用本地端点 → 保护不触发 → 用例红了 → **差点误判成「防线有洞」**。
  教训：远端语义要用远端声明来测（`RemoteKindEndpoint` 是仓库里的先例）。
- **造「部分缺失」不能把远端删光**：远端剩 0 个文件 → 空侧保护**先**触发 → 测不到补偿窗口 →
  必须给远端留一个文件，才能单独验到补偿窗口这一道。
- **格式门禁的诊断要按行号列读**：它报的是 (352,17) 的缩进，我先去查行尾（把文件转 CRLF 又转回来），
  最后才看出是 `switch` 闭合花括号多缩进了 4 格。**别整体重排**，按提示改那一行。

### 56.7 明确没做的事

- **没有改任何判定语义**：本卡是**验收 + 补退出码**，不动「远端部分缺失时少量删除照常传播」这条既有语义。
- **「断线恢复后，连少量删除是否也该要求人工确认」是产品决策，未擅自改**：现状是少量删除照常传播 +
  进回收区可恢复。要收紧的话需要监督者拍板（代价：每次网络抖动后第一次删除都要人确认一次）。
- **真机仍未验证**：SMB 断连的真实错误码、恢复耗时、NAS 数据回挂的实际延迟，都要等 NAS 回来标定（X2）。

---

## 57. 2026-12-15：NAS 恢复可达 + USN 定位为「有权限才启用的加速器」

> 两件事在同一天确认：① **真实 NAS 又通了**（之前「不可达」的结论是一次误判）；
> ② **USN 记录读不到不是卷不支持，是权限** —— 于是把 USN 从「阶段 3 的增量方案」改为可选加速器，
> 结论落 `docs/experiments/13-usn-权限实测与定位.md`。

### 57.1 NAS 可达性：先前的「不可达」是 Git Bash 折反斜杠造成的假红

- 今天实测：`ping 192.168.1.101` 通（86 ms）；TCP 445/139 均开；共享根 `Test-Path` = True；
  `dotnet run --project tools/FileSync.Experiments -c Release -- endpoint --unc-server 192.168.1.101 --unc-share filesync`
  成功（端点类型 `SmbUnc`、文件系统 `SMB`；能力 `AtomicCreate / SameDirectoryRename / StableFileId / RecycleBin /
  ReliableLease / EmptyDirectoryRecycle`；`FileRenameInfoEx` 不支持 → 降级提交协议；USN 不适用）。
- **坑（同一个坑第三次踩）**：Git Bash 会把 `\\` 折成 `\`，于是
  `dir \\\\192.168.1.101\\filesync` / `Test-Path` 都变成 `E:\192.168.1.101\filesync` → 报「找不到路径」，
  看起来像 NAS 掉线。设 `FILESYNC_PROBE_SMB_ROOT` 也一样：必须写**四个**反斜杠才能传入两个反斜杠。
  折成单个时报告的是 9 项 SMB 用例失败（`Could not find a part of the path 'E:\192.168.1.101\filesync'`），
  不是 NAS 的错。**看到「NAS 不可达」先查转义，再看网络。**

### 57.2 门禁：设上真机后 12 项 SMB 测试不再跳过，925/925 全绿

- 设 `FILESYNC_PROBE_SMB_ROOT` 为真实 NAS 共享根后 `dotnet test FileSync.sln`
  → **925 项：925 通过 / 0 跳过 / 0 失败**（约 40 s）；平时被跳过的 12 项 SMB 门禁
  （能力探测 / 诊断 / 残留等）**这一轮真的跑了且全绿**。
- 不设该变量时：925 项 = 913 通过 / 12 跳过 / 0 失败；Build 0 warning / 0 error。
- 仍**不**等于商用 NAS 验收：这是同一台 NAS 上的 SMB 门禁回归；能力矩阵、四类验收记录仍要按 T2.7 出报告。

### 57.3 USN 非管理员实测（详情看 `docs/experiments/13-usn-权限实测与定位.md`）

| 调用（非管理员，`C:`/`E:` 均 NTFS） | 结果 |
|---|---|
| 卷句柄 `\\.\C:` + `GENERIC_READ` | FAIL win32=5（拒绝访问） |
| 卷句柄 + `FILE_READ_ATTRIBUTES`（现有探测器写法） | 打开成功，但 QUERY/READ/ENUM 一律 win32=1（无效函数） |
| 目录句柄 `GENERIC_READ`+`BACKUP_SEMANTICS` + `FSCTL_QUERY_USN_JOURNAL` | **成功**：拿到 JournalId / FirstUsn / NextUsn / MaxSize 等 80 字节元数据 |
| 同句柄 + `FSCTL_READ_USN_JOURNAL` | FAIL win32=5 |
| 同句柄 + `FSCTL_ENUM_USN_DATA` | FAIL win32=5 |

结论：**读 USN 记录必须管理员**；非管理员只拿得到元数据，不构成增量能力。
X1「分不清权限不足与卷不支持」→ 已答：**是权限不足**。现有探测器报「不可用」的结论正确，
只是证据文字分不清原因（改文字要监督者动手，`docs/` 只读）。

### 57.4 定位：USN = 有权限才启用的加速器（opt-in），不是门槛

- 默认路径不变：FSW（免管理员，已实现）+ 周期全量对账（完整指纹，不靠目录 mtime）。读不到 USN **功能等价**，只是慢。
- 有权限时：能力探测置 `UsnJournal` → `CapabilityPolicy` 放行 `IncrementalScan`；读不到照现状降级。
  这与规范原文一致（读取失败/权限不足 → 立即失去增量可信度并触发对账），**未改任何规范语义**。
- `IncrementalUsn` 至今只在 `ScanEpoch` 里是枚举值（无代码产出）：在增量实现之前**保持不产出**，
  不得拿「探测器说 USN 可用」当增量已启用的证据。
- 产品代码本刀**一个字节没动**；只动 `WORKLOG.md`、`docs/experiments/13-*.md` 与 `docs/任务计划.md` 的
  两个状态格（T3.2 ⬜→🟡、X1 ⬜→🟡）。
- 台账顺带修掉一处撞号：原本**两个章节都叫 §53**（T2.6 空闲时段审计 / 伪删除防线），
  后者（文件里靠后的那章）改为 **§56**，§1 的引用同步；本文件里的 §53 从此只指空闲时段审计。

### 57.5 本刀没做 / 待办

- **管理员下的 USN 行为仍未取证**（记录读不读得到、NextUsn 推进、JournalId 重建/回绕边界）：
  要管理员会话（X1 挂 🟡）或 CI 的 `windows-latest`（默认管理员）写一条「提升才跑、否则跳过」的用例。
- **没有做 USN 读取实现**，也没有把 USN 塞进 LocalSystem 服务（那是产品形态决策，归 T5.4 待决清单）。
- **没改 `docs/已知限制.md` §6.1** 的措辞（`docs/` 只读，监督者动手）。
- **T4.1 IPC 的两笔提交**（`d5c6d46`、`1c801d1`，已 merge 进 main）仍没有对应的 WORKLOG 章节，
  `docs/任务计划.md` 的 T4.1 状态格也还是 ⬜ —— 留给后续会话补账。
- 未跑 `dotnet format --verify-no-changes`（本刀只动 Markdown）。

## 58. 2026-12-15：T3.3 SMB Change Notification —— 远端变化进监控层（真机）

> 阶段 3 的第二刀：**远端（NAS/UNC）目录的变化以「提示」的形式进入监控层**。
> 契约面（`src/FileSync.Abstractions/**`）**一字节没动**（冻结于 `2e478f9`），
> 本刀只加实现、能力探测与接线。完整实测见
> `docs/experiments/14-smb-change-notification-真机验收.md`。

### 58.1 结论：NAS 支持变化通知，且支持递归

| 问题 | 答案 | 证据 |
|---|---|---|
| NAS 支持变化通知吗？ | **支持** | 增/改/删/改名全部送达（8 次改名、5 次删除，模式完全一致） |
| 覆盖子目录吗？ | **支持递归**（`bWatchSubtree=TRUE`，路径相对被监视根） | 三种监视根（共享根 / 共享根下的子目录）都收到子目录里的变化 |
| 一批通知里的多条提示会丢吗？ | **不会** | 30 次改名 → 90 条提示，队列丢弃 0（连跑 4 轮） |
| SMB 版本 | **SMB 3.0.2** | 协议层 SMB2 NEGOTIATE（`Get-SmbConnection` 要管理员，本会话不是） |

NAS 是 **飞牛 fnOS**（Web 管理界面 `:5666`，`<title>飞牛 fnOS</title>`），
共享根 `\192.168.1.101\filesync`，UNC 挂载，客户端凭据为当前登录用户。
**固件版本没取到**（Web UI 需登录）→ 留给 T2.7 补。

### 58.2 做了什么

- `src/FileSync.Platform.Windows/Monitoring/SmbChangeNotificationSource.cs`：
  `IChangeSource` 实现（远端专用；本地卷明确拒绝并指向 FSW 源 T3.1）。
- `src/FileSync.Platform.Windows/Monitoring/DirectoryChangeWatcher.cs`：
  底层 `ReadDirectoryChangesW` 循环（**内部类**，不外泄原生细节）。
- `src/FileSync.Platform.Windows/Monitoring/SmbChangeNotificationParser.cs`：
  通知缓冲解析（**纯函数**，8 条单测逐条钉死）。
- `EndpointCapabilityProbe` 新增探测项「变化通知（SMB Change Notification / 目录通知）」：
  **真的挂监视 → 真的改文件 → 看通知到不到**，才置 `EndpointCapabilities.ChangeNotification`。
- `MonitorCommand` 接线：本地继续 FSW；远端且能力成立时装 SMB CN 源，
  并在 notes 里写明「仅提示，不可靠」；能力不成立就明说「该侧靠周期对账覆盖」。

### 58.3 契约语义照办：Overflow ≠ SourceLost

| 情况 | 提示 | `RequiresReconcile` |
|---|---|---|
| 内核通知缓冲溢出（234）/ 提示队列满 | `Overflow` | true |
| 目录打不开 / 监视中断 | `SourceLost` | true |
| 重连成功（「断线期间可能漏了」） | `Overflow` | true |

把 SourceLost 报成 Overflow 会造成「还在监听、只是偶尔丢一点」的错觉 —— 契约里写死了不许。
`IsReliable` 恒为 `false`；`Deleted` 提示的 `RequiresReconcile` 为 **false**
（监控层不产生删除结论：「某个文件没了」只能由完整扫描得出）。

### 58.4 踩过的坑（本刀最值钱的部分）

1. **`OVERLAPPED` 布局写错** → 「调用成功但事件永远不响」。中间那个成员是**联合体**
   （`DWORD Offset` + `DWORD OffsetHigh`，共 8 字节），按三个独立成员写会让 `hEvent` 落到错误偏移。
2. **没跑本地对照组，结论差点写反**：第一版探针报「远端不递归」，
   加上本地对照组后发现**本地也超时** —— 探针自己坏了（坑 1 + 坑 3）。修正后真相反过来：**这台 NAS 支持递归**。
   → **「某台机器不支持 X」的结论，必须先有「在已知支持 X 的机器上也失败」的对照组。**
3. **`ReadDirectoryChangesW` 是一次性的**：收到一批后必须重新武装，否则静默丢事件。
4. **不能用 `GetLastError` 判断是否挂起**：实测 .NET 下拿到的是 **0** 而不是 `ERROR_IO_PENDING`。
   可靠做法：`GetOverlappedResult(wait:false)` → `ERROR_IO_INCOMPLETE` 才等事件；
   **先取结果再复位事件**（顺序反了会永远醒不过来）。
5. **启动竞态**：`StartAsync` 只起线程就返回 → 调用方紧接着改的文件**必然**被漏。
   修法：挂上（或已确定失败）才返回。副作用：真机用例从 34 s 降到 1 s。
6. **消费侧「等到匹配就丢其余」**：提示是流，同一批里的 `RENAMED_NEW` 被消费掉但丢弃 → 偶发红。
   真机压力测试证明实现不丢（30/30），问题在消费方式；测试改成「收齐一批再断言」。

### 58.5 门禁

- Build：**0 错误 / 0 警告**（11 projects）。
- Test：**947 项 = 947 通过 / 0 跳过 / 0 失败**（设上真机 `FILESYNC_PROBE_SMB_ROOT`）；
  不设该变量时 **947 = 923 通过 / 24 跳过 / 0 失败**（基线 12 项 SMB 跳过 + 本刀新增 12 项）。
  基线 925 → 本刀 **+22** 项（解析器 8 + 真机源 11 + 接线 1 + 能力位断言 2）。
- 随机模型：`FILESYNC_MODEL_SEEDS=$(seq -s, 1 40)` → **40/40 通过**。
- `dotnet format --verify-no-changes --no-restore`：**干净**。

### 58.6 复跑发现：仓库基线本身有偶发红测试（与本刀无关）

同一台机器、同一 NAS、同一命令，各跑 3 轮：

| 树 | 第 1 轮 | 第 2 轮 | 第 3 轮 |
|---|---|---|---|
| 基线 `5bc1723` | `ChangeMonitorTests.溢出提示单独计数…` 红 | `MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立…` 红 | 全绿 925/925 |
| 本刀 | `MemoryAcceptanceToolTests.…` 红 | 全绿 947/947 | `MemoryAcceptanceToolTests.…` 红 |

即基线 3 轮里 2 轮各红一个**不同**的测试（既有测试自带「1/15 轮会红」的注释）。
本刀**没有让偶发红变多**，但也**没有去修**它 —— 那是另一张卡的事，本刀不碰既有断言。

### 58.7 并行分支提醒（合并前必读）

本刀进行中时发现**另一个 worktree**（`E:/code/filesync-wt-t33`，分支 `task/t33-smb-cn`，commit `e9d9ea0`）
也实现了 T3.3 SMB 变化提示，**设计不同**：

| 维度 | 本刀（`main`） | 并行分支 `task/t33-smb-cn` |
|---|---|---|
| 文件布局 | `DirectoryChangeWatcher` + `SmbChangeNotificationParser` + `SmbChangeNotificationSource` | `SmbChangeNotificationSource` + `ChangeSourceErrorRules`（错误分流提成可穷举纯函数） |
| 未分类错误 | 监视中断 → `SourceLost` → 退避重连；重连成功 → `Overflow`（「可能漏了」） | **宽限期**启发式：先报 `Overflow`，窗口内仍无事件才改判 `SourceLost`（针对「监视根被删」时报 `Win32Exception` 且 `HResult=0x80004005`、**无 Win32 错误码**的歧义情形） |
| 改动面 | 只加新文件 + 探测 + `monitor` 接线 | 还改了 `FileSystemWatcherChangeSource`（本地 FSW 源也补 `SourceLost` 语义） |

**两者 `SmbChangeNotificationSource.cs` 同名不同内容 → 必然冲突**，必须由监督者取舍后再合，
不要试图自动合并。本刀**没有**动 `FileSystemWatcherChangeSource`（那是 T3.1 的既有实现，
「本地 FSW 源是否也该区分 Overflow / SourceLost」是个**独立**的问题，建议单开一刀）。

### 58.8 本刀没做 / 待办

- **固件版本**未取到（需 Web 管理账号）→ T2.7 补。
- **跨客户端通知**未验证：另一端是同机另一进程；服务端通知本就是服务端生成的，但「另一台 PC 改 NAS 也会通知」缺跨机证据。
- **缓冲区溢出（234）没有真机复现**（64 KB 缓冲打不满）→ 只有单测证据。
- **断线恢复的时序**（真实 Win32 错误码、恢复耗时、「错误码先变、数据后回来」）→ Card C（X2 断联标定）。
- **映射盘下的提示到达**未单独跑（能力位那层已由 `MappedDriveEquivalenceTests` 验过两侧逐位相等）。
- 没改 `docs/` 规范正文；没动 `src/FileSync.Abstractions/**`；没实现 USN。

## 59. 2026-12-15：T2.7 真实 NAS 验收矩阵（四类验收，三类通过 + 一类如实记未做）

> 阶段 2 的真机收口：在**真实 NAS**（飞牛 fnOS，SMB 3.0.2）上把 T2.7 要求的四类验收各跑一遍，
> 留下可复核的命令与数字。完整报告见
> `docs/experiments/15-nas-field-真实NAS验收矩阵.md`（编号 15 是因为 Card A 已占用 14）。
> **本刀没有改任何规范语义**，也没有碰 `src/**` 的生产代码（只加了测试）。

### 59.1 四类验收的结论（一行一类）

| 类别 | 结论 | 关键数字 |
|---|---|---|
| ① NAS → 本地 | ✅ 通过 | 退出码 0，1.904 s；计划 3 项（复制 2、删除 0）；执行成功 3 / 失败 0；64 KB + 嵌套目录**内容逐字节一致** |
| ② 本地 → NAS | ✅ 通过 | 退出码 0，1.972 s；计划 4 项（复制 2、删除 0）；执行成功 4 / 失败 0；32 KB **内容逐字节一致** |
| ③ 断线恢复 | ✅ 通过（零删除 + 恢复收敛） | 断线期间**退出码 6、0.093 s 快速失败**，Win32 **3**（路径不存在）；本地文件**一个不少**；恢复后退出码 0、1.718 s、计划 0 项（6 项跳过） |
| ④ 端点不可达 | ✅ 通过（零删除） | 退出码 **6**，0.180 s，Win32 **67**（`ERROR_BAD_NET_NAME`）；本地文件一个不少 |
| ⑤ 权限撤销 | ⚠ **未做**（原因见 §59.3） | 客户端改 ACL **不生效**；撤销凭据不可逆 |

### 59.2 顺带拿到的一条真机数据（喂给 X2 / Card C）

这台 NAS 上「**共享不存在**」的真实 Win32 错误码是 **67（`ERROR_BAD_NET_NAME`）**，
**不是**阶段 0 实验里记的 53/59 —— 53/59 是从 Samba 外推的。
67 在 `WindowsErrorClassifier` 里已归入 `EndpointUnavailable`，判定正确；
但「53/59」这个数字**不能**当作这台 NAS 的结论（§59.4 已标注）。

另外「远端目录被移走」是 **3（`ERROR_PATH_NOT_FOUND`）**，诊断里分得清
「共享可达但目录没了（3）」与「共享不可达（67）」—— 这两者处置不同（前者偏配置，后者偏环境），
报混了用户就会往错的方向修。

### 59.3 「权限撤销」为什么未做（实测三条路都不通）

| 尝试 | 结果 |
|---|---|
| `icacls <远端目录> /deny <用户>:(W,D)` | icacls 报「成功处理 1 个文件」，但 **ACL 里没有 DENY 条目**，写入照旧成功 |
| `icacls <远端目录> /deny <用户>:(F)` | 同上，读/写/枚举全部照旧 |
| `icacls <远端目录> /grant:r <用户>:(RX)` | 同上，该 ACE 仍是 `(F)` |
| `icacls <远端目录> /reset` | ACL 视图**确实变了** → 说明 SetACL 到了服务端，但对自己用户的 allow/deny 编辑被服务端丢弃 |
| `net use <共享> /user:另一个用户 错误密码` | **客户端直接拒绝（错误 1219）**：同一用户不能对同一服务器用两个用户名连接 |
| 删除凭据管理器里的 `Domain:target=192.168.1.101` | **不做**：密码不可知、删了无法还原，会永久破坏用户自己对 NAS 的访问 |

→ 要真正撤销权限，只能由 **NAS 管理员在 fnOS 界面**改。

**已做的替代**（覆盖同一段引擎语义，全部真机/门禁复跑仍绿）：
本地真实 ACL 拒绝写入 → 退出码 6 + 「权限」+ 原始 Win32 错误 5（`HostCliEndpointFailureTests`）；
错误分类 5/1326→`AccessDenied`（不可重试）、53/59/64/67→`EndpointUnavailable`（`WindowsErrorClassifierTests`）；
NAS 侧端点不可用 → 退出码 6 + 零删除 + 可区分诊断（§59.1 ③④）。

**补做路径已留好**：新增用例 `NasAcceptanceMatrixTests.权限被撤销_报明确诊断_两端文件都保住`，
由环境变量 `FILESYNC_PROBE_SMB_DENIED_ROOT` 打开（未设置时**跳过**并写明理由）。
管理员撤销权限后设上该变量跑一次即真跑，断言「同步失败 + 诊断含权限 + 两端文件都保住」。

### 59.4 复跑发现（与本刀无关，但记下来）

仓库基线 `5bc1723` 本身有偶发红测试：`MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立…`
（本刀这轮也偶发红 1 次，复跑即绿）。基线 3 轮里 2 轮各红一个不同的既有测试，
详见 §58.6。本刀**没有**动既有断言，也**没有**为了让门禁变绿去改测量口径。

### 59.5 门禁

- Build：**0 错误 / 0 警告**（11 projects）。
- Test：**952 项** = 951 通过 / **1 跳过**（权限撤销那条，需管理员先撤销权限）/ 0 失败
  （设上真机 `FILESYNC_PROBE_SMB_ROOT`）；不设该变量时 **952 = 923 通过 / 29 跳过 / 0 失败**。
  基线 947 → 本刀 **+5** 项（四类真机验收 + 1 条待管理员补跑的权限撤销）。
- `dotnet format --verify-no-changes --no-restore`：**干净**。
- 新增真机用例文件：`tests/FileSync.Tests/NasAcceptanceMatrixTests.cs`。

### 59.6 本刀没做 / 待办

- **固件版本**未取到（fnOS Web UI 需管理账号）。
- **真正的 TCP 断链**（Win32 53/59）与恢复窗口：需要出站防火墙阻断 445 或物理断网，
  本会话非管理员做不到 → Card C（X2 断联标定）。本刀的 ③④ 是「路径消失」与「共享不存在」，
  **不能**当作链路断掉的结论。
- **权限撤销**待管理员补做（§59.3 的补做路径）。
- **跨客户端并发**：另一端始终是同机另一进程。
- 没改 `docs/` 规范正文；没动 `src/**` 生产代码。

## 60. 2026-12-15：X2 断联标定（真机）—— 真实错误码、恢复耗时与「错误码先变、数据后回来」

> §50/§56 里「只能靠假端点模拟」的三件事，这次在**真实 NAS**（飞牛 fnOS，SMB 3.0.2）上标定出来了：
> ① 断连的**真实** Win32 错误码；② 恢复耗时；③「**错误码先变、数据后回来**」的时序。
> 完整报告见 `docs/experiments/16-smb-outage-calibration-断联标定.md`。
> 手段全部落在**自建子目录**内（把远端同步目录改名），**不动 NAS 全局配置**、不需要管理员。

### 60.1 标定出来的数字

| 项 | 实测 |
|---|---|
| 远端**目录**被移走 | **Win32 3**（`ERROR_PATH_NOT_FOUND`）；诊断「路径不存在（共享可达，但该目录没有建…）」；发现耗时 **中位 96–110 ms**（8 次：最小 64 / 最大 154） |
| 远端**共享**不存在 | **Win32 67**（`ERROR_BAD_NET_NAME`）；失败耗时 0.107–0.214 s |
| 「错误码先变、数据后回来」 | 路径回来但**目录为空** → 退出码 **5**（人工确认）、**本地文件一个不少**（判定耗时 1.19–1.63 s）；数据回来 → 退出码 0、**零复制**收敛（1.20–1.76 s） |
| 退避序列 | **5 → 10 → 20 → 40 →（60 封顶）**，实测与设计**完全一致**（间隔 5.0 / 10.1 / 20.0 / 40.3 s） |
| 恢复**察觉**延迟 | NAS 在 t=45.2 s 恢复，监控在 t=81.0 s 才察觉 → **滞后 35.8 s**；**最坏 = 退避封顶 60 s + 一轮耗时** |

### 60.2 三条结论

1. **53/59 是 Samba 外推，不能当这台 NAS 的结论**：这台 NAS 上「目录消失」报 **3**、
   「共享不存在」报 **67**。分类器把 3/67 都归成「端点不可用」→ 判定正确；
   但「53/59」这个数字要改口（§59.2 已标注，X2 以本刀为准）。
2. **「错误码先变、数据后回来」在真机上成立，而且防线接住了**：§56 的结论此前只有假端点证据，
   现在有真机证据 —— 远端整体为空时退出码 5、**零删除**，数据回来后**零复制**收敛。
3. **退避参数不需要改**：实测 5/10/20/40 与设计吻合；恢复耗时由**退避封顶**决定，不由 NAS 决定。

### 60.3 标定顺手挖出并修掉的一处分类缺口（本刀的小增量）

远端目录消失时，**扫描期的异常以裸 `IOException` 冒出扫描器** → 引擎拿不到结构化分类 →
① **不写补偿标记**（下一轮不抑制删除）；② 监控把它算成普通失败（`unavailableWaits=0`、退出码档位不对）。

根因两层：
- **枚举是惰性的**：`Directory.EnumerateFiles` 的错误在**第一次 `MoveNext`** 才抛，
  而原来的 `try/catch` 包的是**工厂调用** → 翻译根本没生效；
- **根目录的失败被算成「路径局部」**：`DirectoryNotFoundException` → `NotFound`，
  而 NotFound 的语义是「跳过这个子树继续扫」—— 对**根**用那个分类，
  等于把「整个端点没了」说成「这个子树没了」。

修法（`WindowsFileSystemEndpoint` 两处）：
- `EnumerateAsync`：try/catch 移到**迭代处**（`MoveNext`），翻译成 `EndpointException`；
  `Translate` 对**根目录**的 `NotFound` / `TransientIo` 归成 **`EndpointUnavailable`**。
- `ProbeAsync`：根探测失败同样归成 `EndpointUnavailable`（此前只有 CLI 构造端点时归了，
  引擎轮次里没有 → 同一个故障两套口径）。

新增门禁 2 条：
`WindowsFileSystemEndpointTests.根目录消失_枚举失败必须归为端点不可用_而不是路径局部`、
`NasAcceptanceMatrixTests.远端目录消失_这一轮被记为端点不可达_本地文件一个不少`（真机，断言退出码 6 +
`Win32 错误 3` + 零删除）。

### 60.4 修完之后暴露的第二个缺口（**只记录，未改** —— 需要产品拍板）

修完之后监控在断线期间**不再报「轮次失败」**：引擎的可用性跟踪会**跳过不可用的一侧**、
本轮照常「成功」（计划 0 项）→ 断线 40 秒这件事在监控报告里**彻底看不见**
（失败 0、`unavailableWaits` 0、`recoveredAfterOutage` false、退出码 0）。
这不只是本次改动造成的：引擎「跳过不可用的一侧」是既有设计，
所以经典的 53/59 断线场景同样会让监控静默。

两个选项（本刀不擅自改语义）：
- **A**：把「本轮有侧被跳过」计入 `unavailableWaits` → 报告里能看到断线，
  但「NAS 一直不通 → 退出码 6」的口径要重新定义；
- **B**：维持静默，但要求 `status`/报告里至少能看到「最近一次不可用时间」。

**建议**：先按 A 做「可观测」，退出码口径单独一卡再定 ——
「静默」对用户不可接受（看到「0 项计划、退出码 0」会以为一切正常）。

### 60.5 局限（写清楚，不外推）

- **真正的 TCP 断链（53/59/超时）本会话做不到**（非管理员；需出站防火墙阻断 445 或物理断网）。
  复跑命令写在报告 §8，**管理员会话**可补做。
- 没有动 NAS 全局配置（没重启、没改共享、没改权限）。
- 「远端**部分**缺失（< 10 项）」那一档按 §56.3 的语义边界仍会照常传播删除（进回收区可恢复），
  本刀**没有**在真机上单独复现。

### 60.6 门禁

- Build：**0 错误 / 0 警告**（11 projects）。
- Test：**954 项** = 953 通过 / **1 跳过**（权限撤销那条，需管理员先撤销权限）/ 0 失败
  （设上真机 `FILESYNC_PROBE_SMB_ROOT`）；不设该变量时 **954 = 924 通过 / 30 跳过 / 0 失败**。
  基线 952 → 本刀 **+2**（端点分类 1 + 真机分类 1）。
- 随机模型：`FILESYNC_MODEL_SEEDS=$(seq -s, 1 40)` → **40/40 通过**。
- `dotnet format --verify-no-changes --no-restore`：**干净**。

---

## 61. 2026-12-16：T2.2 第二刀 —— 凭据 CLI 接线与过期诊断（夜间 t3g 开工，t34 接手补完）

> 背景：这张卡（Card D）由右侧 `t3g`（minimax/MiniMax-M3）开工，写到一半撞 429 限额（Token Plan 2056）停住，
> 留下 10 个已改 + 2 个新文件未提交。`t34` 接班把测试/文档/门禁补完并提交（**未丢半成品**）。

### 61.1 做了什么

**t3g 写的代码**（直接使用，未推翻）：

- `credential set|list|remove` 子命令（`src/FileSync.Host/Commands/CredentialCommand.cs`）：
  密钥**只从标准输入读**（`--password-stdin`，读一行），永不接受命令行参数（会进进程列表/shell 历史）；
  输出（含 JSON 与错误消息）**永不含密钥**；`FileSync:\\server\share` 作为目标名存进凭据管理器。
- `WindowsCredentialStore.List()`（`CredEnumerate`，只列 `FileSync:` 开头的目标，只回目标名 + 用户名）。
- `SmbCredentialConnector`（160 行）：`WNetAddConnection2` + `CONNECT_TEMPORARY`（会话只在本登录会话内有效、
  不写进用户配置）；不抛异常、返回 `SmbConnectResult`；Win32 1326 / 86 → 凭据无效或已过期；
  1219（已有会话）单独一类；85 / 53 / 64 各有文案。
- 接线：`task add --credential <共享路径>` 只落**目标名**（`TaskDefinition.CredentialTarget`）；
  `EndpointFactory.Create` → `WindowsFileSystemEndpoint.CreateProbed(credentialTarget)`
  **先建会话再探测**（顺序反了就是用当前登录用户的身份去探测，报出来的错指不到真因）；
  凭据缺失/不对/会话冲突一律 `EndpointException` → **退出码 6**（环境问题，不是配置错）。

**t34 补完的**：

1. `task add` / `task list` 的 JSON 增 `credential` 字段（add 的文本输出也加一行）—— 配置了要看得见。
2. `credential remove` 不存在的目标：存储层 `Delete` 是幂等的（不存在也算成功），CLI 先 `TryRead`，
   不存在报 **3**——区分「真的删了」与「压根没这条凭据（目标写错）」。
3. `SmbCredentialConnector.DescribeFailure(error, remote, user)` 公开成**纯函数** + 6 个码各一条文案测试
   （真机上 1326 复现不了：同一台 NAS 已有会话时必先撞 1219）。
4. 新增 `tests/FileSync.Tests/CredentialCliTests.cs`（28 项）：用法/不安全输入（`--password` 未知选项·不回显）、
   真凭据管理器往返（set → list → remove，输出/JSON/错误均不含密钥）、`task add --credential` 只落目标名
   （`tasks.json` 里无 password/secret 字样）、凭据缺失 → `sync` 退出码 6 且指路 `credential set`、
   本地根带凭据被拒、失败分类、真机错密码诊断（`[SmbFact]`）。
5. **顺手修了两个测试侧 flake**（门禁压测抓到的，都在别人新写的用例里）：
   - `DirtyFlag.ReadAsync` 在原子替换窗口里读不到文件时会保守返回 `Dirty=true / Generation=0 / Reason=不可读`；
     三处 `WaitForDirtyAsync` 把它当成「已经置脏」→ 随后 `Assert Reason 含「变化提示」` 假红。
     改成要求 `Generation > 0`（真的落盘的脏）。三个 helper：`ChangeMonitorTests`、`F13EventLossConvergenceTests`、
     `SmbChangeNotificationSourceTests`。
   - `SmbChangeNotificationSourceTests.改名…`：这台 NAS（fnOS SMB 3.0.2）对改名的**新名**有时报 Renamed、
     有时报 ADDED（随后一条 Changed），原断言只认 Renamed 会偶发红 30 s。改成「旧名 Deleted + 新名 Renamed **或** Created」，
     两种口径都是提示、产物语义等价（提示只置脏）；但「两边都要提示」这条不变。
   - 凭据相关两个测试类加 `[Collection("CredentialStore")]` 串行（避免并发写凭据管理器互相踩）。

### 61.2 真机观察

- 同一台 NAS 已有会话时，用另一个用户名 `WNetAddConnection2` 必得 **Win32 1219**（不是 1326）——
  诊断已单列一类，并告诉人「先断开既有会话，或改用既有会话的凭据」。
- 真机错密码用例（`[SmbFact]`）如实断言上面任一种诊断，并断言消息里**不含密钥**。

### 61.3 门禁

- Build：**0 错误 / 0 警告**；`dotnet format --verify-no-changes --no-restore` exit 0。
- Test（带真机 `FILESYNC_PROBE_SMB_ROOT`）：**982 项 = 981 通过 / 1 跳过 / 0 失败**
  （1 跳过 = 权限撤销待管理员配合；基线 954 → 本刀 **+28**）。
- 压测：连续 8 轮全量，**7 绿 + 1 红**；那一红是**基线既有** flake
  `MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立_来自单次快照`
  （「第 132 次采样：峰值 < 当前」——Card M §5 已改为单次快照仍偶发），**属另一张卡，本刀未动**。

### 61.4 没做 / 未验证

- **真机「写入正确凭据 → 用该账号同步成功」端到端未做**：手上没有这块 NAS 第二个账号的密码。
  命令已就绪：`credential set --endpoint \\192.168.1.101\filesync --user <账号> --password-stdin`，
  再 `task add … --credential \\192.168.1.101\filesync`；由用户用自己的账号跑一次即闭环。
- **1326 / 86 在真机未复现**（被 1219 挡在前面）：分类与文案由纯函数测试钉。
- `MemoryAcceptanceToolTests` 的基线 flake 未修（不属本卡，也不改测量口径）。
- 未 push；未动 `docs/` 下任何规范（只改了 `docs/任务计划.md` 的 T2.2 状态格 + 新增本 WORKLOG 章节）。

## 62. 2026-12-16：T2.2 收口 —— 凭据端到端跑通 + 过期诊断拿到真错误码（t34）

> 承接 §61（t3g 写的 CLI 接线，t34 补完提交）。这一刀把凭据从「存得下」推进到「用得上」，
> 并在真机上拿到了**凭据过期的真实 Win32 错误码**。报告：`docs/experiments/17-credential-e2e-凭据端到端与过期诊断.md`。

### 62.1 端到端跑通（真 SMB 服务端）

- `credential set`（密钥只从 stdin 读）→ `task add --credential-b` → `sync --run` →
  **退出码 0**：计划 258 项 / 复制 164 / 失败 0；`net use` 显示会话由本程序用
  `WNetAddConnection2(probeuser, …)` 建立（状态 OK），远端逐字节拿到文件。
- `tasks.json` 里只有目标名 `FileSync:\server\share`，**没有 password/secret 字样**（用例断言）。

### 62.2 凭据过期的真错误码：1326（ERROR_LOGON_FAILURE）

- 用本机自带的 SMB 服务端（管理共享 `\localhost\C$`）做错密码 → 服务器真的走完 NTLM 认证并拒绝，
  拿到 **Win32 1326**（不是推测）。诊断文案：
  「凭据无效或已过期：用户「…」在 … 上认证失败（Win32 错误 1326，ERROR_LOGON_FAILURE）—— 请重新设置该凭据」，
  **密钥不回显**。退出码 **6**（环境问题，等环境恢复后重试；不是 3「去改配置」——
  凭据管理器里的东西不在配置文件里，改配置没用）。

### 62.3 修掉的真 bug：凭据不该同时套到两侧

- §61 的实现把**一个**凭据目标同时交给 A、B 两侧端点 → 本地侧报「凭据只对远端共享有意义」→
  退出码 6 ⇒ **「本地 ↔ NAS」这种最常见场景根本不可用**。
- 改成**按侧**：`--credential-a` / `--credential-b` 显式指定；`--credential` 简写自动落到唯一那个远端侧；
  两端都远 → 要求分侧写（退出码 2）；两端都本地 → 说清没有远端可用凭据；
  凭据给了本地侧 → `task add` 阶段就拒（退出码 2），不建必然失败的任务。

### 62.4 查清 1219：僵尸会话

- 同一台服务器**已有会话**时用另一个用户名连 → Win32 1219（不是 1326）。
  机器上有一条**早已断开**的僵尸映射：`WNetCancelConnection2` 对它返回 2250（未连接），
  `net use * /delete /y` 能清掉；清掉后凭据建会话立刻成功。
- ⇒ **1219 与 1326 必须分开诊断**：1219 = 身份对不上（本机已有会话），1326 = 认证被拒（凭据不对）。
  前者去改密码是白费力气。诊断文案给可执行的下一步（`net use \server\share /delete`）。

### 62.5 环境变化：fnOS NAS 现在不在本机网段

- 本机已换到 `10.63.201.0/24`，到 `192.168.1.0/24` **无路由**（ping 100% 丢包、445 不可达），
  ⇒ 本轮**没能在 fnOS NAS 上跑**同一套验证。改用两个真 SMB 服务端做等价验证：
  本机 `\localhost\C$`（真 1326）+ 仓库自带 WSL Samba（`tools/smb-lab`，端到端成功）。
  认证是 SMB 协议层的，结论对 NAS 同样成立；换回 NAS 只需把 `FILESYNC_PROBE_SMB_ROOT`
  指到 `\192.168.1.101\filesync` 并用该 NAS 的真实账号跑一遍。

### 62.6 门禁

- Build：**0 错误 / 0 警告**；Format `--verify-no-changes` **exit 0**。
- Test（设 `FILESYNC_PROBE_SMB_ROOT='\\172.22.255.186\filesync'`）：**999 项 = 998 通过 / 1 跳过 / 0 失败**
  （1 跳过 = 权限撤销用例，需管理员在 fnOS 界面配合；基线 982 → **+17**）。

### 62.7 没做

- fnOS NAS 上的同一套验证（NAS 不在网段，见 62.5）；NAS 侧「密码过期」（需管理员改密码）没复现。
- **没做「自动顶掉既有会话」**：那属于「要不要动用户已有 SMB 会话」的产品语义决定，
  本轮只做到**诊断 + 可执行的下一步**，不擅自改成自动取消会话。

---

## 63. 2026-12-16：T2.4 第三刀 —— Host 侧租约开关 + 心跳续租

> 背景：fnOS NAS 不在本机网段（§62.5），真机任务暂停；接「不需要 NAS」的一条：
> T2.4 只剩的 Host 侧开关与心跳续租。并行会话（t3g）同期在做 T2.2 凭据收口（§62，提交 `4e3e271`）。

### 63.1 做了什么

- 任务定义加 `lease`（`task add --lease`，默认 false）：JSON `lease` 字段（add / list）。
- `LeaseOptions`（新，`src/FileSync.Host/Commands/LeaseOptions.cs`）：解析开关 →
  `FileLeaseProvider(<dataRoot>/tasks/<taskId>/lease.json)`（与 IPC 列表页 `PagedTaskQuery.TryReadLease`
  读同一份文件）+ **能力门槛**：任一端点能力档案里没有 `ReliableLease` → 明确拒绝（退出码 3），
  不假装互斥（规范：不支持可靠锁语义 → 强制单客户端并告知）。默认 20 s 心跳（= 1 分钟租约的 1/3）。
- `sync`：`--lease` 任务走租约；结果 JSON 增 `lease { enabled, leaseId, verifiedBeforeExecution }` + 文本一行；
  `LeaseNotHeldException` → **退出码 6**（别人持有：整轮不启动，等对方释放/过期后重试）；
  `LeaseLostException` → **退出码 4**（中途被接管；已立即停手）。预览**不拿租约**（不挡正在同步的客户端）。
- `monitor`：带租约的任务每轮走租约；新增轮次结局 `HeldElsewhere`（`MonitorRoundOutcome` = 4）：
  不算失败轮、不算不可达、不设恢复标志，节流 5 s 后下一轮再看；报告 JSON `leaseHeldRounds` / `lease`；
  终态退出码规则不变（被持有不导致 5/6 —— 多客户端共存是正常现象）。
- **心跳续租**：`LeaseWiring.HeartbeatInterval`（默认 0 = 关）→ 引擎在整轮期间起心跳循环
  （`LeaseSession.RunHeartbeatAsync`），每 interval 续一次；轮次结束**先取消心跳再释放租约**；
  心跳失败只退出循环，真正停手靠下一处边界续租/执行前复核。等待实现可注入
  （`SyncEngineOptions.HeartbeatDelay`）——测试零真实等待。
- 顺手修：t3g 新加的 `本机SMB服务端_密码不对…` 把 `Win32 错误 = 1326` 写死，但同一服务端另一轮报 86
  （ERROR_INVALID_PASSWORD）；改为断言「1326 或 86」+ 文案「凭据无效或已过期」（不钉死单一数字）。

### 63.2 测试（+10 用例）

- `tests/FileSync.Tests/LeaseHostCliTests.cs`（8）：默认不启用（不建 lease.json、leaseId null）/
  `task add --lease` 落盘可见 / 启用后跑一轮拿到 leaseId、复核过、结束后释放 /
  被他人持有：run 退 6、**一个文件都不写**、别人的租约未动 / 被他人持有：preview 仍可用且不碰别人租约 /
  monitor 被持有：`leaseHeldRounds=1`、failed=0、退出 0 / 缺 `ReliableLease` → 拒绝（3，消息点名 A 侧与 ReliableLease）/
  两端有 ReliableLease → Resolve 给出正确 lease 路径。
- `SyncEngineLeaseTests` 追加 2 条：**扫描被阻塞期间心跳确实续过租**（闸门端点等到第 2 次续租才放行，
  没有心跳会 5 s 超时红）、结束后心跳停止（续租次数不再增长）；心跳失败只退出循环、执行前复核仍拦住
  （不产生破坏性动作）。

### 63.3 门禁（SMB = WSL Samba `\\172.22.255.186\filesync`，四个反斜杠）

- Build 0 警告 / 0 错误；`dotnet format --verify-no-changes` exit 0。
- Test **999 项 = 998 通过 / 1 跳过 / 0 失败**（1 跳过 = 权限撤销待管理员；基线 989 → +10）。
- 踩到的协作事故：t3g 与 t34 同时改同一工作区（T2.2 凭据收口 §62 vs 本刀），
  同一时刻 build 互相覆盖 + 半成品树跑门禁出现 4 红（都是 t3g 半成品，不是本刀）；t3g 按 hunk 只提交自己那段，
  本刀提交不重复它的内容。教训：多写者同仓必须分开文件所有权或用 worktree（AGENTS §5）。

### 63.4 没做的

- 租约**跨机**验收（X4：两台机器竞争 / 时钟漂移）仍缺第二台机器；本机多进程 + 同机 SMB 见 §51。
- 没有「关闭已有任务 lease」的子命令（重加任务即可）。
- 心跳间隔不可配置（Host 固定 20 s）。

## 64. 2026-12-16：量具零扰动 —— 修「峰值 < 当前」那条既有 flake（窗格 dongfang-tasks）

### 64.1 背景与复现

`MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立_来自单次快照`（以及同类的
`进程内存计数_口径自洽…`、`采样器_单点样本的六口径齐全…`）偶发红：`PeakWorkingSetBytes < WorkingSetBytes`。
`work-night-exec/REPORT-flake-1700.md` §3 记录过 **1/15 全量轮**、**单跑 0/30**。

前一刀（Card M §5）已经删掉了 `_process.Refresh()`，让 `WorkingSetSize` 与 `PeakWorkingSetSize`
出自**同一次** `GetProcessMemoryInfo`。那条修的是**同一个结构里的两次读取**；
本次要修的是**另一次读取把被测量抬高**。

### 64.2 根因（探针实证，非推测）

在「饱和线程池」场景下同时跑三条读数路径，300 次采样 × 3 轮（探针临时文件，跑完即删）：

| 读数路径 | 峰值 < 当前 出现次数 |
|---|---|
| 本刀之前的 <c>Sample()</c>：先 `Process.GetCurrentProcess().Handle` 拿工作集，再单独 `GetProcessMemoryInfo` | — |
| 对照 A：`Process.WorkingSet64` 与 `GetProcessMemoryInfo` 分两次读 | **13 / 21 / 21** |
| 对照 B：单快照（两次都取自同一个 `PROCESS_MEMORY_COUNTERS_EX`） | **0 / 0 / 0** |

结论：**反序只在「分两次读」时出现**，而且每次都能稳定复现（不是 1/15 的低频）。
`PROCESS_MEMORY_COUNTERS_EX` 里 `PeakWorkingSetSize` 与 `WorkingSetSize` 同源同刻，
**在同一个结构内 `Peak ≥ Current` 恒成立**；任何跨读取的比较都可能撞上工作集回升。

那为什么全量里只有约 1/15？因为全量里绝大多数时间工作集是平/降的，
只有在「别的测试线程把工作集顶上去」的窄窗口里才反序；
饱和线程池把这个窗口拉成常态，于是从 7% 变成 100% —— 这就是「撞运气」与「确定性复现」的区别。

### 64.3 修法：量具零扰动（`tools/FileSync.Experiments/Memory/ProcessMemoryProbe.cs`）

采样器读的是**自己所在的进程**，所以每一步读数都不能改变被测量：

1. **内存计数走 `GetCurrentProcess()` 伪句柄**（`(HANDLE)-1`）。旧实现传
   `Process.GetCurrentProcess().Handle`：那会**新开一个进程句柄**，用完靠 `Process` 的处置关掉；
   读一次抬一次，是纯测量扰动。伪句柄不要关闭、不占句柄表。
2. **句柄数走 `GetProcessHandleCount`**（单次核调用），不再 `_process.HandleCount`
   （同样要先开句柄，且 `Sample()` 里每采一次就多一个未 Dispose 的 `Process` 对象）。
3. **线程数走 `GetThreadCount()`（Toolhelp32 线程快照）**，不再 `Process.Threads`。
   后者每次枚举**全系统**进程、分配原生缓冲区（原注释实测 ~5 MB）；
   关键是**工作集尖峰一旦发生，`PeakWorkingSetSize` 会永久记住它**，量具从此给被测进程记假账。
   保留 `ThreadSampleEvery` 节流只是不想每个采样点都建一次快照。

**没有放宽任何断言，也没有改测量口径**：`Peak ≥ Current` 仍然是硬断言，
`interval` / 六口径定义 / 峰值来源（系统 PeakWorkingSetSize 交叉验证）全部原样。

### 64.4 门禁

- Build 0 警告 / 0 错误；`dotnet format --verify-no-changes` 干净。
- Test 全量 **连跑 2 轮全绿：999 项 = 998 通过 / 1 跳过 / 0 失败**（SMB = WSL Samba，四个反斜杠）。
- 探针已删除（临时文件 `tests/.../ZzFlakeProbeTests.cs` 不入库，跑完即删，工作区干净）。

### 64.5 顺带发现（未修，已确认不是本刀引入）

同一轮全量里**出现过一次** `HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去` 红
（断言 `监控应在收到变化提示后跑一轮并把新文件同步过去`）。取证：

- **与本刀无关**（本刀只碰 `tools/FileSync.Experiments/Memory/**`）。
- 把本刀 stash 掉（回到 HEAD 原样）连跑 3 次该类，全绿；本刀带着跑 6 次也全绿 —— 单跑都不复现。
- 该用例的机制自带时序假设：先建基线 → 起 `monitor --interval 0 --poll-interval 200ms --max-rounds 2`
  → 循环每 300 ms 重写同一个 `new.txt` 直到 B 侧出现。监视器若在启动窗口里把**两次** change 提示
  都吃进前 2 轮（`changeRounds` 断言要求恰好 1，或 2 轮跑完时文件还没落盘）就红。
  与 §47 的「事件只是提示、最终靠完整扫描收敛」语义一致，属**测试自身的时间窗假设脆弱**。

**判定**：另立卡（建议改法：把 `--max-rounds 2` 的触发条件改成「轮询到 B 侧出现为止」，
不钉死 `changeRounds == 1`；但这属于改测试语义，需要监督者/产品确认后再动）。本卡**未改**。

## 65. 2026-12-16：T2.6 剩余项 —— 后台定时触发周期对账（`audit daemon`）

### 65.1 背景：判定与配置都做完了，就是没人按点去跑

§38–§40 已经把 T2.6 的三块做完：**该不该审计**的判定（`AuditSchedule.Decide`）、
**配置持久化**（`task add --audit-interval`，落到 `TaskDefinition`）、**可复核报告**
（`reports/audit-<UTC>.md`），`status` 还能报「预计下次」。
但到期判定**只在有人敲 `sync` 时发生** —— 没人敲命令就永远不到期，周期对账等于摆设。
`monitor` 那条长期进程本来每轮都会判定一次，所以只有「不跑 monitor 的任务」真正缺这一块。

### 65.2 做法（只动 Host，引擎语义零改动）

- **`src/FileSync.Host/AuditDaemon.cs`（新）**：闹钟。三件事——
  ①`CheckAsync` 读 journal 的审计状态并按当前时刻判定（**调的就是 `AuditSchedule.Decide`**，
  这里没有一行时间比较，所以不会出现「status 说没到期、闹钟说该跑」）；
  ②`RunAsync` 每 `Interval` 醒来一次**重新判定**（而不是一次睡到 `nextDueUtc`——
  配置可能在两拍之间被改短或关掉，长睡眠会错过）；
  ③`ResolveSchedule(definition)` 把任务定义翻成审计配置（没配 → `null` = 关着，
  不拿默认值把审计悄悄打开）。
- **`src/FileSync.Host/Commands/AuditDaemonCommand.cs`（新）**：`audit daemon --task-id <id>
  [--interval 1m] [--max-cycles <n>] [--dry-run]`。到期就调 `SyncCommand.RunAsync(--run)`——
  一轮对账牵涉恢复、清理、租约、删除熔断、报告、退出码，复制一遍必然分叉成
  「手动跑的 sync」和「后台跑的对账」两套行为。
- **`CommandLine`**：加 `audit` 分支 + 帮助两行。`monitor` 的毫秒时长解析由 `private`
  改为 `internal` 供复用（`MonitorCommand.TryParseDuration`，**不新建第三份解析**）。

### 65.3 三条纪律（写进代码注释，也写在这里）

1. **闹钟不写 journal**：「审计已发生」只能是引擎跑完那一轮时写的 `FullAuditPerformed`。
   闹钟要是也写一条，就会出现「闹钟说审过了、引擎其实没跑」的假账——而且更糟：
   这条假记录会让真正的审计**永远不再到期**。
2. **到期处理失败不终止闹钟**：一次审计失败（NAS 掉线、权限）不等于「以后不用审计了」。
   异常被记进报告后继续等下一拍；唯一的退出方式是取消 / 跑满 `--max-cycles`。
3. **一轮对账的输出走 stderr**：后台轮次用自己的 `CliContext(json: false, Output: Error)`。
   第一版复用主上下文，`--json` 下 stdout 变成「一份 sync 信封 + 一份 audit 信封」，
   脚本解析必碎（用例直接撞成 `JsonReaderException`，见 §65.5 坑 1）。

### 65.4 用例（+18，`tests/FileSync.Tests/AuditDaemonTests.cs`）

- **闹钟（9）**：从没审计过 → 第一拍到期且原因 `NeverAudited` / 没配周期 → `CheckAsync` 返回 null
  不当成错误 / `ResolveSchedule` 没配就是 null、配了用定义里的轮数、只配间隔时用默认轮数
  （不把 24 写死进任务定义）/ 每拍重新判定（注入时钟，9 拍永不因「没写记录」而停止到期）/
  每拍都看新时刻（4 拍的 `check.Now` 精确等于 +15m 的等差）/ 到期处理抛异常 → 3 拍 3 个错误且不终止 /
  没配周期时 `OnTick` 报「未配置」且 `ExitWhenNotConfigured` 一拍收工 / 取消标记立即收工 /
  等待抛 `OperationCanceledException` 当成正常收工。
- **与 status 同一份判定（1）**：同一份 journal、同一份配置下，闹钟算出的 `NextDueUtc`
  与 `status --json` 报的 `nextDueUtc` **逐字符相等**。
- **命令面（8）**：缺 `--task-id` → 2 / 没配周期 → 3（消息点名 `audit-interval`）/
  `--interval` 非法 → 2 / `--max-cycles 0` → 2 / `--dry-run` 到期但不执行（`executedRounds=0`）/
  到期真的跑一轮（文件真的同步过去 + journal 里真有 `FullAuditPerformed` + `RunsSinceLastAudit=0`）/
  跑完第一拍后第二拍 `NotYetDue`。

### 65.5 坑

1. **`--json` 下 stdout 被写出两份 JSON**：后台轮次复用主 `CliContext` 就会把 sync 的整份信封
   接在自己的信封后面。修法不是「测 JSON 时用文本模式」，而是**后台输出天生就该归 stderr**。
2. **`audit` 是两级命令**：`CliOptions.Parse` 把第一个非 `--` token 当「无法识别的参数」→
   所有用例先红在参数解析。修法：`RunAsync` 先剥子命令（`daemon`），再交给 `RunDaemonAsync`。
3. **`--dry-run` 写在 `ValueOptions` 里**：`CliOptions` 会把它当成需要取值的选项，
   `--dry-run --max-cycles 1` 报「缺少取值」→ 退出码 2。**开关必须进 `FlagOptions`**。
4. **journal 文件名是 `state.log` 不是 `journal.log`**（`TaskWorkspace` / `StatusCommand` 都用
   `<state root>/journal/state.log`）。写错文件名不会报错——`JournalStateStore` 视不存在的文件为空
   ——于是「跑完一轮应当看得到 `FullAuditPerformed`」表现为「一条记录都没有」，白白多查一轮。
5. **不要给「只验判定一致性」的任务配 `audit-interval`**：配了以后那次手动 `sync` 会按配置判定
   （第一轮已审计过 → 不到期 → 引擎写一条 `AuditDeferred` 把 `RunsSinceLastAudit` 推到 1），
   用例断言的 `nextDueUtc` 还是对的，但 `LastAuditUtc` 之外的状态被悄悄动了。用例改成不配周期。

### 65.6 门禁

- Build **0 警告 / 0 错误**；`dotnet format --verify-no-changes` exit 0。
- Test **1017 项 = 1016 通过 / 1 跳过 / 0 失败**（§64 基线 999 → +18；SMB = WSL Samba，
  四个反斜杠；1 跳过 = 权限撤销待管理员配合）。

### 65.7 明确没做的（都需要产品/架构拍板，不擅自扩大）

- **不是 Windows 服务**：没有 SCM 安装、没有开机自启、没有崩溃重启——那是 T3.4「monitor 服务化」，
  且需要管理员权限与安装器。本刀交付的是**可被服务宿主复用的核心**（`AuditDaemon`）
  加一个前台可用形态。
- **没有「空闲时段审计」**：`AuditIdleWindow` 在引擎里已实现，但 `ResolveSchedule` 只读
  任务定义里的间隔与轮数，**没有从任务定义接线空闲窗口**（`TaskDefinition` 里没有那几个字段）。
  要做的话得先定「任务怎么配置空闲时段、跨天窗口怎么表达」。
- **没有分级限速**：`docs/任务计划.md` T2.6 那一行还列着「分级扫描 + 限速」，未做。
- 没有把 daemon 塞进 `ipc` 或某个常驻宿主；`monitor` 与 `daemon` 对同一任务同时跑会各自跑一轮
  对账（语义不冲突，但会白跑），帮助文本与 README 要说清楚「跑 monitor 的任务不用再起 daemon」。

## 66. 2026-12-17：T4.2 UI 窗口骨架 —— 三区 + 底栏 + 全键盘可达（窗格 dongfang-tasks）

### 66.1 背景：`src/FileSync.Ui` 只有一个 303 行的空壳

T4.1 已经把 Host 侧的 IPC 面（`SessionHost` / `PagedTaskQuery` / `ListTasks`）做完了，
但 `src/FileSync.Ui` 还只是一个能开窗、能退出、什么都不显示的自绘空壳。
本刀按 `docs/UI方案-自绘低内存.md` 把**窗口骨架**补齐：三区布局、底栏、虚拟列表与全键盘导航，
并按 `docs/任务计划.md` G4 的 DoD 卡住两条硬边界 —— **只走 Host/IPC**、**永不持有全量清单**。

### 66.2 做法（四块新文件 + 一个被重写的窗口）

- **`src/FileSync.Ui/HostBridge.cs`（新）**：命名管道 IPC 客户端。一条连接读一页——
  `LoadFirstPage(pipeName, offset, limit, timeoutMs)` 发 `{"kind":"ListTasks","offset":..,"limit":..}`，
  `ParsePage(line, offset, limit)` 是**纯函数**（给一行 JSON 出 `TaskPage`），所以分页解析可以离线测。
  读数用自己写的 `ReadLine`（4 KB 栈缓冲、一次只读一行），**不用 `StreamReader`**——
  那玩意儿的缓冲区会吃几百 KB，与「UI 内存 4–7 MB」直接冲突（§66.5 坑 1）。
  管道名 `<prefix>.<用户 SID>`，非法字符过滤逻辑与 Host 的 `SessionHost.DefaultPipeName()` 完全一致。
- **`src/FileSync.Ui/UiLayout.cs`（新）**：**纯几何 + 纯状态，没有一行 Win32**，所以能脱离窗口单测。
  `UiLayout.Compute(clientWidth, clientHeight, dpi)` 给出三分区矩形（摘要区 / 明细区 / 底栏），
  240 px 以下自动收窄摘要区、720 px 以下进「紧凑模式」；`UiSelection` 是虚拟列表的选中状态机
  （页内移动、跨页只发换页请求、换页后按方向接续页首/页尾）；`UiKeyMap.Translate` 把虚拟键码翻成
  `UiAction`，`NextRegion` 是 Tab/Shift+Tab 的环形切换。
- **`src/FileSync.Ui/Win32Window.cs`（重写，~1300 行）**：三区自绘 + 底栏快捷键提示 + F1 帮助浮层。
  字体在 `CreateFonts(dpi)` 里建一次、`WM_DESTROY` 里释放，**绝不在 `WM_PAINT` 里建**；
  不做双缓冲（那要一张和客户区等大的位图，几十 MB，与低内存目标相反）。
- **`src/FileSync.Ui/Program.cs`**：`[STAThread]` + 建窗前设 `PER_MONITOR_AWARE_V2`，
  支持 `--pipe <name>`。

### 66.3 两条硬边界是怎么被门禁卡住的（不是靠自觉）

1. **只走 IPC**：`ArchitectureTests` 里 `FileSync.Ui` 的允许依赖**精确等于** `["FileSync.Abstractions"]`
   —— 引用不到 Engine/Storage/Core，就调不到基线；
   `NativeInteropAllowed` 只给了 `FileSync.Platform.Windows` 与 `FileSync.Ui`，
   但 UI 这边的 P/Invoke **全部是 user32/gdi32/kernel32 的窗口与字体调用**
   （`GetModuleHandle` 是取模块句柄，不是文件 API），唯一的对外通道是 `NamedPipeClientStream`。
2. **永不持有全量清单**：`Win32Window` 里**没有任何累积容器**（只有当前页的 `IReadOnlyList<TaskSummary>`），
   统计数字（「本页同步中 3 项」）只对当前页算，不跨页累加。跨页只发 `NeedsPageReload` 请求，
   窗口拿到新一页再 `Load` + `LoadFollowing`。
   另有一条**源码扫描**门禁（`ForbiddenFileApis`）盯 `File.Write*/File.Delete/Directory.Delete/...`
   ——程序集引用挡得住「引用 Engine」，挡不住「自己 P/Invoke 一个 `CreateFileW` 去改文件」。

### 66.4 踩的坑

1. **`StreamReader` 与低内存目标冲突**：它的内部缓冲 + `char` 解码在 256 KB 上限的协议下纯属浪费，
   还会让一次性读入的字节数不可控。自写 `ReadLine` 只留 4 KB 栈缓冲，读一行返回一行。
2. **字体与画笔的生命周期**：第一版在 `WM_PAINT` 里 `CreateFont`，一拖动窗口句柄数就涨、
   重绘一多就撞 GDI 句柄上限。改成建窗时建一次、`WM_DESTROY` 释放；
   画笔/画刷是**每次绘制建、用完立刻删**（它们便宜且无状态），字体是**贵且无状态**，所以反过来。
3. **`WM_ERASEBKGND` 必须返回 1**：否则每次重绘先刷一遍背景再画一遍，闪烁且多一次全屏填充。
4. **`FrameRectNative` 的 `EntryPoint`**：`FrameRect` 在 user32，但 C# 的 `FrameRect` 名字会和
   别处冲突，所以 P/Invoke 声明名叫 `FrameRectNative`、`EntryPoint = "FrameRect"`。
5. **`InternalsVisibleTo` 不存在**：仓库里没有这个设置，所以 `UiLayout` / `HostBridge` 的类型
   特意做成 `public`——测试才够得着。**不是**为了给生产代码开测试钩子（`src/**` 里没有一行测试专用分支）。

### 66.5 一个自己挖的坑：那两条「莫名其妙」的失败用例

写测试时 `选中_底下回卷时只是停住_不换页` 与 `选中_换页后按方向接续_上翻选页尾下翻选页首`
一直红，`Expected: 9 / Actual: 1`，但**源码读起来完全正确**。这一节记下来是因为排查绕了很远，
后来者别再重复：

- **根因 1（测试写错）**：`Load(90, 10, 100)` 的 `keepAbsolute` 默认是 `-1`，意思是「选这一页的**第一行**」，
  不是「停在最后一行」。所以 `SelectedIndex` 是 0，按一下 ↓ 走到 1 是**对的**。
  想测「最后一页再按 ↓ 停住」，得 `Load(90, 10, 100, keepAbsolute: 99)`。
- **根因 2（真实产品 bug）**：`UiSelection.Load` 里有一行 `_tail = false;` 把「换页后该落在页尾」这个意图
  一起清掉了，于是 `LoadFollowing()` 永远走 `SelectedIndex = 0`——「↑ 到头了翻上一页」应该落在
  上一页最后一行，实际落在第一行。**已删掉那行**：`Load` 只清「要不要再换页」（`NeedsPageReload`），
  不清「换到哪一头」（`_tail`）。这条是测试**帮我抓出来的真 bug**，不是测试错。
- **排查路上的自伤**：中途为排查写了很多 `ZzProbe*.cs` 探针，其中几个是**并行**写盘又立刻编译的，
  于是出现过「同一个方法，探针里给 1、正式用例里给 9」这种自相矛盾的读数——那是我在跟自己的
  脏文件赛跑，不是编译器/运行时不一致。教训：**探针文件写一个、跑一个、删一个**，
  不要批量 `write` 完再一次性 `build`。另外手工解 IL 一遍时把 `0xFE` 前缀当成了独立指令，
  读出来的分支结构是错的，差点据此改坏正确代码——**要解 IL 就用 `System.Reflection.Emit.OpCode`
  双字节表**，别手搓。

### 66.6 顺手修的一条既有 flake（不是本刀引入）

全量并行跑时 `MemoryAcceptanceToolTests.采样器_按间隔采到样本_且时间单调递增` 会红
（`采样点太少：0`），单跑 3 轮 8/8 全绿。根因与 §64 同源：**`new Timer(10ms)` 的回调跑在线程池上，
线程池被打满时几百毫秒都轮不到**，而用例是 `Thread.Sleep(200)` 之后直接数样本。
改成「等到够用为止（上限 30 s）」：**断言一条没放松**（还是要 ≥2 个样本、还是要时间单调不减），
只是不再假设「睡 200 ms 就一定已经调度过」。同理 `采样器_单点样本的六口径齐全` 也偶发红过一次，
但那是同步调 `Sample()`、没有时间假设，本轮三轮全量未再复现，暂记为观察项。

### 66.7 门禁

- Build **0 warning / 0 error**。
- Test **1059 项 = 1058 通过 / 1 跳过 / 0 失败**（SMB = WSL Samba；1 跳过 = 权限撤销待管理员配合），
  连跑 **3 轮**一致。（§65 基线 1017 → +42，全部是 `UiSkeletonTests`。）
- `dotnet format --verify-no-changes` exit 0。
- 新增用例分布：布局几何 10（含 480×320…3840×2160、4 档 DPI、紧凑模式、病态小尺寸）、
  按键映射 13、选中状态机 9、分页解析 6、分层与源码门禁 4。

### 66.8 明确没做的事

- **不接真实数据**：窗口起来只读第一页（offset 0），没有「下一页」按钮、没有刷新后的 diff，
  那是因为 **T4.3 才做任务列表**；本刀只钉骨架与导航面。
- **没有决策面**：`UiKeyMap` 里没有 Enter/确认/1–5 选择（`docs/任务计划.md` T4.3 才有决策语义）。
- **没有 UI 内存实测**：4–7 MB 的验收点是 **T4.6**；本刀只保证「不做会超预算的事」
  （不用 `StreamReader`、不做双缓冲、不在 paint 里建字体），**没有跑内存测量**。
- **没有把 UI 接进 Host 常驻进程**：现在是 `FileSync.Ui.exe` 启动时自己去连已存在的管道，
  Host 不在就显示「连不上，按 R 重试」。

## 67. 2026-12-17：T3.4 剩余项 —— 监控的常驻形态（`monitor serve`：崩溃重启 + 日志轮转）

### 67.1 边界先说清楚：这一刀**不是** Windows 服务化

§48.6 留了一句「监控不是服务：没有开机自启、没有崩溃重启、没有日志轮转」。
这三件里我做了后两件，**没做开机自启**，理由不是难，是它不该由我定：

- **开机自启**要选形态：SCM 服务（要安装器、要服务账号、要 `LocalSystem` 还是用户账户、
  要处理「以服务身份跑时 UNC 凭据怎么给」——而 `docs/` 里凭据是绑在**用户**上下文上的）、
  或者计划任务（简单但界面不透明）、或者启动文件夹快捷方式（最轻但不可管理）。
  三种形态**对用户可见行为完全不同**，而且牵涉安装器（T5.4）。
  这属于「需要产品拍板」，不是实现难度问题。
- **崩溃重启 + 日志轮转**是纯 Host 侧行为，不改任何已确认语义，且是常驻进程能不能长期活着的底线，
  所以先做。

顺带纠正一处措辞：`docs/任务计划.md` 里 T3.4 写的是「Dirty → NeedReconcile 补偿与对账调度」，
**没有**要求服务化。服务化是上面那句 §48.6 的遗留。所以本刀**没有**勾掉 T3.4 的状态框
（它是 🟡，剩余「空闲时段审计 + 分级限速」仍未做）——只把服务化里能做的两块做掉。

### 67.2 为什么重启必须在**进程外**

这是本刀最重要的一个设计判断，写在这里免得后人重犯：

「崩溃」在进程内抓不住。栈溢出、`AccessViolation`、OOM、被别的进程 `Kill` ——
这些**不会抛一个能 catch 的异常**，进程直接就没了，`try/catch` 一行都不会执行。
想验证「重启真的有效」，就必须有一个**另一个进程**在看。

所以 `MonitorSupervisor` 只做三件事：拉起、等、看退出码决定要不要再拉起。
它不重新实现监控——恢复→清理、事件源、置脏、周期轮次、跨轮退避全在子进程里跑。

### 67.3 重启策略：按退出码判，不是「死了就重启」

| 退出码 | 含义 | 重启？ | 理由 |
|---|---|---|---|
| 0 | 跑完了（`--max-rounds` 满 / Ctrl+C） | ❌ | 任务完成 |
| 2 | 用法错误 | ❌ | 改命令，重试无意义 |
| 3 | 配置非法 | ❌ | 改配置，重试无意义 |
| 5 | 需人工处理 | ❌ | 系统**故意**没动手，重启只会刷屏 |
| 4 | 同步执行失败 | ✅ | 下一轮会先做恢复（上一轮可能留了半个操作） |
| 6 | 端点不可用 | ✅ | NAS 掉线是常态，等它回来 |
| 其它（崩溃 / 被杀） | — | ✅ | 就是要治这个 |

**退避**：连续失败 2s → 4s → 8s…… 封顶 2 分钟；**跑满 1 分钟算一次健康运行，退避归零**
（否则偶发失败会被当成「启动即崩」一路退到 2 分钟）。封顶的是**等待时长**不是尝试次数，
理由同 §50.2：「用完次数就永久放弃」等于监控变僵尸。

### 67.4 日志轮转：按大小，不按天

`RotatingLog`：当前文件写满 `--log-max-bytes`（默认 8 MB）就改名 `.1`，旧的顺移，
最多留 `--log-max-files`（默认 5）个历史，更老的删掉。
**磁盘上限 = MaxBytes × (MaxFiles + 1)，可算可预期。**

为什么不用按天轮转：日期边界和「进程什么时候真的写了日志」无关，一天只写两行的进程
会留下几百个几乎空空的文件。按大小的上限是硬保证，按时间不是。

两个实际踩到的细节：
- **`FileShare` 必须带 `ReadWrite | Delete`**：常驻进程的日志要能被别的进程边写边读
  （记事本 / tail / 排障脚本），轮转改名时也要求别的句柄允许 Delete。
  只开 `Read` 看着更「安全」，实际把「盯一个还在跑的监控日志」这个最常见的排障动作堵死。
- 反过来，**读的一方也要声明共享**：`File.ReadAllText` 用 `FileShare.Read`，**不授予 Write**，
  而我这边持着写句柄 → 直接「文件被占用」。Windows 的共享检查是**双向**的。
  测试里因此专门写了 `ReadShared`，这不是测试取巧，是现场情形的忠实复现。

### 67.5 三个真缺陷（都是测试逼出来的，都在生产代码里）

1. **子进程拿不到 `--data-root`**：`serve` 只拼了 `monitor --task-id ...`，
   子进程会用默认数据根 → 找不到任务 → 退出码 3。更坏的情形是「认错了一个同 id 的任务」。
   修法：显式 `--data-root <context.DataRoot>` 打头。
2. **`Environment.ProcessPath` 不是总是 Host**：被别的宿主调用时（测试宿主、将来的 UI 内嵌），
   它指向那个宿主，拿它去跑 `monitor` 就是一个不存在的命令 → 退出码 2 →
   监管按策略判「不重启」→ **日志里一切正常，实际从未同步过一次**。
   这是最难查的一类「看起来能跑」。修法：依次找 `FileSync.Host.exe` → `FileSync.Host.dll`（用 `dotnet` 跑）→
   才退回 `ProcessPath`。
3. **`ServeSpec` 的选项写错了位置**：`CommandSpec(Name, ValueOptions, FlagOptions)` 里
   我把 `interval/poll-interval/max-rounds` 写进了**第三个**参数（开关位），
   于是它们被当成开关，紧跟的 `0` 成了位置参数 → `无法识别参数 '0'`。
   这条纯属我自己看错签名，记在这里是因为**报错信息把我引向了错误方向**（先怀疑透传、再怀疑解析）。

### 67.6 门的数字

- Build **0 warning / 0 error**。
- Test **1101 项 = 1100 通过 / 1 跳过 / 0 失败**（SMB = WSL Samba），连跑 **2 轮**一致。
  （§66 基线 1059 → +42：`RotatingLogTests` 10、`MonitorSupervisorTests` 23、`MonitorServeCommandTests` 9。）
- Architecture Gate **23/23** 通过。
- `dotnet format --verify-no-changes` exit 0。

### 67.7 明确没做的事

- **没有开机自启**（见 67.1，需要产品拍板形态）。
- **没有真正装成 Windows 服务**：`monitor serve` 是一个前台长期命令（可以放进计划任务，
  但文档里没这么建议）。
- **`--log-path` 默认落在 `<任务状态目录>/logs/monitor.log`**：跟着任务走，多任务互不串；
  没有做「全局一份日志」的形态。
- **没有对子进程输出做分流**：子进程的 stdout/stderr 直接接父进程的，不转发。
  转发会让父进程多一份缓冲区，也让 Ctrl+C 语义变复杂（两个进程都要退）。
  代价是「轮次输出」和「监管事件」不在一份文件里——监管日志只记监管事件。
- **没有把 `serve` 接进 `ipc` 常驻宿主**：现在还是独立命令。

## 68. 2026-12-17：T3.4 收官 —— 开机自启做成「可选项 + 用户自定义」（`autostart show`）

### 68.1 产品口径怎么变成了设计约束

产品口径原话：**「开机自启为可选项，用户可自定义」**。这句话落到代码上就是三条硬约束：

1. **默认不装**：程序绝不偷偷往系统里塞服务或计划任务。用户没要求，就没有。
2. **形态由用户选**：任务计划 / SCM 服务 / 启动文件夹快捷方式，这三者**对用户可见行为完全不同**
   （谁来跑、什么身份、锁屏时能不能跑、卸载怎么清）。由程序替用户"选一个最好的"
   = 替用户做了他不知道自己在做的决定。
3. **可检查、可复制、可撤销**：所以产出的是**文本**，用户先读再决定接不接。

因此 `autostart show` **只生成注册物，什么都不装**。所有真正的动作
（`schtasks /Create`、`sc create`、放快捷方式）都由用户在自己终端里执行。
`AutostartCommandTests.跑完不改变系统状态` 这条用例就是钉这一条的。

顺带说明：`docs/已知限制.md` §3.1 早就写过"要定期对账，得靠外部计划任务"，
方向是一致的 —— 本刀只是把"靠用户自己想办法"变成"给你现成的材料"。

### 68.2 三种形态，以及**为什么推荐任务计划**

| 形态 | 启动时机 | 身份 | 能读用户 SMB 凭据？ | 自动重启 |
|---|---|---|---|---|
| **任务计划**（推荐） | 用户登录后 | 该用户（`InteractiveToken`） | ✅ | 任务计划 + `serve` 双层 |
| 启动文件夹 | 用户登录后 | 该用户 | ✅ | 仅 `serve` |
| SCM 服务 | 开机（无人登录也跑） | `LocalSystem` | ❌ **读不到** | 服务管理器 + `serve` |

**这是本刀最重要的一个坑**：T2.2 的 SMB 凭据存在 **Windows 凭据管理器**里，那是**按用户**存的。
装成 `LocalSystem` 服务后进程在另一个账户里 → 读不到那条凭据 → 连 NAS 直接 **1326（登录失败）**，
而用户在凭据管理器里**看得见那条凭据、看起来完全正常**。这就是「配好了却用不了」的典型形态。

所以服务形态的 `sc create` 命令行旁边**必须**附带这三条限制，而且它是
`BuildServiceCreateCommand` **返回值的一部分**（不是一段可选说明文字）——
调用方不显示就没法编译过。用例 `服务形态必须把_localSystem_读不到用户凭据这条说出来` 钉住它。

### 68.3 任务计划 XML 里那几个"最容易漏、漏了很难查"的项

不是抄模板，每一项都有对应的真实故障：

- `<LogonType>InteractiveToken</LogonType>` —— 换 `S4U` / `Password` 会落进另一个会话，
  凭据读不到（同 68.2）。
- `<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>` —— **默认是 `PT72H`**，
  也就是"常驻监控跑三天后被系统悄悄杀掉"。常驻进程必须写 `PT0S`（不限）。
- `<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>` /
  `<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>` —— 默认在笔电上
  **电池供电时不启动、切到电池就停**。用户会以为"同步时好时坏"。
- `<AllowStartOnDemand>true</AllowStartOnDemand>` —— 让用户能立刻 `schtasks /Run` 试一次，
  不用等下次登录。
- `<RunLevel>LeastPrivilege</RunLevel>` —— 不需要管理员，降低"必须右键管理员运行"的门槛。

用例把这几条**逐条断言**了（`任务计划不设执行时长上限_常驻进程不该被到点杀掉` 等），
因为它们都属于"漏了不报错、只是几个月后莫名其妙"的类型。

### 68.4 门禁

- Build **0 warning / 0 error**。
- Test **1129 项 = 1128 通过 / 1 跳过 / 0 失败**（SMB = WSL Samba），连跑 **2 轮**一致。
  （§67 基线 1101 → +28：`AutostartPlanTests` 16、`AutostartCommandTests` 12。）
- Architecture Gate **23/23**。
- `dotnet format --verify-no-changes` exit 0。

跑全量时 `HostCliMonitorTests.变化提示会触发一轮同步` 红过一次（1 分 1 秒超时型），
单跑通过、两条全量重跑也通过 —— 这是 §64.5 已登记的**既有 flake**（`--max-rounds 2` +
`changeRounds == 1` 的时间窗假设），与本刀无关，仍未修（改它要动测试语义，需监督者确认）。

### 68.5 明确没做的事

- **`autostart show` 不执行安装**（见 68.1，这是产品口径，不是没做完）。
- **没有 `autostart remove`**：没有"装"就没有"卸"。卸载动作由用户用
  `schtasks /Delete` / `sc delete` 自己做，说明文字里写全了。
- **`status` 里看不到"这任务有没有配自启"**：那要改 `status` 的输出契约
  （对外 JSON schema），不在本卡范围。现在的状态是：程序根本不知道用户装没装 ——
  它也**不该**知道，因为装没装是用户自己的事，程序去读任务计划/SCM 列表会把权限面扩大。
- **没有做「服务形态下的凭据迁移」**：真要装服务，用户得自己在服务账户下跑一次
  `credential set`。说明里写了，没做自动化。
- `docs/已知限制.md` §3.1/§3.2 的表述已过时（那里写着"没有后台定时器""没有开机自启"），
  但 `docs/` 只读，**没有改**，需要文档所有者更新。

---

## 69. 2026-12-17：T4.3 任务列表 / 首次预览 / 进度 —— UI 接 IPC 的三段式（窗格 dongfang-tasks）

### 69.1 背景：T4.2 之后的窗口「能看，但不敢用」

T4.2（§66）交付了窗口骨架：能列任务、能翻页、能看帮助，但**全是只读**，
而且底栏上那行「决策（T4.3 接入）」是句空话 —— 没有任何一条命令能把用户的意图变成数据。

阶段 4 的 DoD 里有一条硬的：**「首次同步预览为只读强制步骤」**。
也就是说，用户点「同步」不能直接开干，必须先看到「哪些文件不一样」，
在那个界面上做选择，然后才允许执行。T4.3 就是把这条链打通。

### 69.2 做法：契约 → 引擎闸门 → Host 运行管理 → UI 三画面

**① 契约（`src/FileSync.Abstractions/Ipc/IpcRunContracts.cs`，新）**

- `IpcDecision`（KeepBoth / PreferA / PreferB / NewOnly / Skip）：决策面五个选项，
  名字与 `docs/PRD.md` 的「首轮策略」一致。
- `PreviewCategory`（相同 / 仅A / 仅B / 不同 / 冲突 / 删除 / 待人工）：统计区与差异明细共用一套口径。
- `IpcRunKind` / `IpcRunPhase` / `RunProgress` / `PreviewSummary` / `PreviewEntry`。
- 四个新命令：`StartPreview` / `GetRunProgress` / `GetPreviewPage` / `StartSync`。

**② 引擎（三个小改，都是加法，不改既有语义）**

- **`ObservationFingerprint`（新）**：把「这一轮看到了什么」压成内容级摘要。
  只由**路径 / 类型 / 长度 / mtime / 内容摘要**决定；**不含** epoch、索引文件头、fileId、属性位
  —— 否则同一份内容扫两遍会得到两个指纹，「预览 → 执行」就会被过期闸门永远挡住。
  逐条流式算，内存与文件数无关。
- **过期闸门**：`SyncEngineOptions.ExpectedObservationFingerprint`。
  引擎在**扫描之后、执行之前**算本轮指纹并比对，不一致就抛 `PreviewExpiredException` ——
  **一个字节都不写**。位置是刻意选的：放在写操作之前，否则「已过期」就变成了「改了一半才说过期」。
- **进度回调**：`PlannerOptions.Progress` / `ExecutionOptions.Progress` / `SyncEngineOptions.Progress`。
  引擎在阶段切换与逐项推进时上报（`SyncProgress`：阶段 / 已完成 / 总数）。
  回调抛出的异常被吞掉 —— 进度只是给人看的，坏掉的回调不许把一次成功的同步变成失败。

**③ Host（三个新文件 + 四个改动）**

- **`SyncRunManager`（新）**：运行在**后台任务**里跑，管道只负责「启动」与「查询」。
  理由：管道连接是短连接且串行处理，如果同步在管道线程里跑，「问进度」就得排在同步后面，
  UI 会以为 Host 死了。
- **`PreviewIndex`（新）**：预览差异落成**任务数据目录里的 JSONL 清单**（一任务只留一份，旧的自动删）。
  写侧流式、读侧流式（跳过阶段只数行号，命中页范围才反序列化），UI 永远只拿一页。
- **`PreviewClassifier`（新）**：判定 → 七类。判定层的枚举是引擎内部语义，
  直接端给用户没人看得懂；而且**每条判定必须落到且只落到一类**，
  否则「总数 = 各分类之和」这个用户会当场验算的等式就不成立。
- `SessionHost` 派发四个新命令；`IpcProtocol` 升到 **v2**（v1 的命令与字段一个没动，旧 UI 仍可用）；
  `IpcCommand` 装配运行管理；`TaskLoader` / `LeaseOptions` 各抽出**抛异常版 / 按状态目录版**，
  让 CLI 与 IPC **共用同一套装配与租约判定**（两边判断不一致 = 双写窗口）。

**④ UI（`UiRunView` 新 + `Win32Window` 重画 + `HostBridge` 通用化）**

- `UiRunView` 是**纯状态机**（无 Win32）：三个画面、决策面、二次确认、进度应用。
  自绘窗口的像素没法在 CI 里断言，但**规则可以** —— 所以把规则抽出来测。
- 窗口：任务列表 →（Enter）→ 预览画面（统计 + 差异明细 + 1–5 决策条）→（Enter，Y 二次确认）→ 进度画面。
- 进度用 **400 ms 轮询**（规范：状态数字最多 2 次/秒刷新），不是事件推送：
  `IpcEvent` 那套推送通道至今没接线，轮询能少一个「服务端推、客户端还要重连」的失败模式。
- `HostBridge.Call/Send<T>`：通用的一次请求一次应答；仍然**不用 `StreamReader`**（§66.5 坑 1）。

### 69.3 踩的坑

1. **★ 客户端一断开，IPC 服务就死（真 bug，由管道往返用例抓出来）**
   UI 的连接是短连接：读完应答就关。服务端这边 `StreamWriter` 在 `Dispose` 时会再刷一次缓冲，
   而管道已被对端关闭 → 抛 `IOException`（"Pipe is broken"）。
   这个异常原本从 `HandleConnectionAsync` 一路抛到 `RunAsync`，**整个 `ipc serve` 就此死掉**
   —— UI 关掉一次连接就能触发。修法：读循环与释放都放进「连接级」的异常边界，
   释放时吞掉「管道已断」类异常。**这条坑在 T4.1 之后一直存在，只是以前的测试都是进程内调用，没碰到。**
2. **指纹必须只由内容决定**：第一版想把 epoch / fileId 也算进去，
   结果「同一份内容扫两遍」指纹不同 → 执行永远被过期闸门挡住。
   现在有专门的回归用例（两次预览指纹必须相同）。
3. **UI 不能自己判断策略能不能执行**：UI 若先拦一道（只放行 KeepBoth），
   用户就永远看不到「为什么以 A 为准不行」。现在由 **Host 明确拒绝**并给出可读原因，UI 如实显示。
4. **计划器根本不读 `ConflictPolicy`**：`Planner.Map` 是静态映射，
   「以 A 为准 / 以 B 为准 / 只同步新增」在引擎里**没有语义**。
   实现它们要扩展判定表，而判定表在只读规范里 —— 所以本刀只做「明确拒绝」，不做「假装支持」。
5. **判定要跑两遍 merge-walk**：引擎内部已经走过一遍判定器（生成计划），
   预览明细又走了一遍（拿两侧的大小/时间/摘要）。代价是再读一遍索引（不再算哈希），内存仍然有界。

### 69.4 门禁

- Build **0 warning / 0 error**。
- Test **1173 项 = 1141 通过 / 32 跳过 / 0 失败**（不设 SMB；32 跳过 = SMB 用例）。
  （§68 基线 1129 → **+44**：`UiRunViewTests` 19、`HostPreviewRunTests` 14、
  `UiHostContractTests` 7、`UiHostPipeTests` 4。）
- 随机模型 **40 种子**全绿（`FILESYNC_MODEL_SEEDS=1..40`）。
- Architecture Gate **23/23**（`FileSync.Ui` 仍只依赖 `FileSync.Abstractions`）。
- `dotnet format --verify-no-changes` exit 0。

新增用例分布：UI 状态机与按键 19、Host 三段式与闸门 14、UI↔Host 协议一致性 7、真实管道往返 4。

### 69.5 明确没做的事

- **三个冲突策略没实现**（以 A 为准 / 以 B 为准 / 只同步新增）：Host 明确拒绝，理由见 69.3.4。
- **扫描阶段没有细粒度进度**：扫描器不报逐项进度，所以扫描中只能显示「扫描中」。
  计划与执行阶段有逐项计数。
- **没有做 UI 内存实测**：4–7 MB 的验收点是 **T4.6**；本刀只保证不做会超预算的事
  （差异页只留当前页、不做双缓冲、不在 paint 里建字体）。
- **没有回收区 / 冲突中心 / 日志**：那是 T4.4。
- **UI 仍是「自己连管道」**：没有装进 Host 常驻进程，也没有开机自启那条路。
- **`docs/` 下任何规范正文都没有改**：只改了 `docs/任务计划.md` 的状态框。
