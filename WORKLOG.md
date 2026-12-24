# FileSync 工作日志（断点 + 工程结论）

> 用途：新会话读这一份就能续上，不需要回读全部历史。
> 依据：`docs/v3-技术架构总览.md` §8 开发路线；规范文档（`docs/`）只读，实验结论写 `docs/experiments/`。
> **排期与任务卡以 [`docs/任务计划.md`](任务计划.md) 为准**（阶段 1–5 + 并行轨道 X/D + 门禁 G1–G5）。
> 规矩：每个增量 `dotnet build` 0 错 0 警告 + `dotnet test` 全绿 → 更新本文件 → `git commit`，
> 收工时 `git push origin main && git push gitee main`（GitHub 为主，Gitee 镜像）。
>
> **本文已于 2026-12-17 二次压缩**：§8–§72 只留「结论 / 数字 / 坑」三行，§1–§7 与 §73 保持全文。
> **二级章节号与三级标题编号全部保留**（`docs/任务计划.md` 与 `src/**` 注释里有 60+ 处 `WORKLOG §xx` 跨文档引用，编号不能指空）；
> 被删掉的原始叙述在 git 历史里：`git show <本次压缩前最后一个提交>:WORKLOG.md`（压缩前的完整版 = 提交 `48e40b9`）。

## 1. 当前状态（2026-12-15）

- **最新一轮本地门禁（2026-12-24，§147 隔离区 sidecar 崩溃修复）**：改了产品代码。
  Build 12 项目 0 错误 0 警告；Test **1971 项 = 1936 通过 / 35 跳过 / 0 失败**；
  `dotnet format` 干净。
  ★ **修掉了 §146.3 的缺陷**：端点只要发生过一次隔离，`sync --run` / `monitor serve` 就会在启动清理阶段崩
  （隔离记录 sidecar 被清理器当成孤儿临时文件 → 拿它的文件名当操作编号建隔离区路径 → `ArgumentException`）。
  修法四层：① 清理器跳过 `.filesync-trash`（与扫描器同口径）；② 操作编号合法性**只定义一处**
  （`TemporaryFileNaming.IsValidOperationId`，长度上限 64，两边对齐）；③ 临时文件名后缀不是合法操作编号
  → 判为「不是临时文件」；④ 单个候选出错降级为「保留 + 记账」，不再带走整轮同步。
  ★ **老用户的存量 sidecar 不用手动清**：保留目录被跳过后原样保留（它是审计记录）。

- **上一轮本地门禁（2026-12-23，§146 运行时内存占用实测）**：纯测量，未改产品代码；
  Build 12 项目 0 错误 0 警告；Test **1964 项 = 1929 通过 / 35 跳过 / 0 失败**（串行全量）；
  `dotnet format` 干净（并行全量偶发 4 项 `IpcSessionHostTests` 红 = §123.3 既有现象，串行全绿）。
  ★ **内存画像**（AOT 产物）：空闲常驻 2 进程合计 **WS 65 MB / Private 33 MB**；
  引擎 1 万文件稳态 WS 74.5 MB / 存活托管堆 1.9 MB；**10 万文件扫描 WS 60.2 MB / 存活堆 0.95 MB（有界）**。
  ★ **新发现（风险）**：journal 每轮同步 +1.15 MB/万文件，且**没有自动压缩**，
  常驻自动同步的峰值内存会随运行时长单向爬升（5.4 MB→51 MB，10.2 MB→70–87 MB）。
  ★ **新发现（缺陷，未修）**：隔离区 sidecar 被清理器当成孤儿临时文件 → `sync --run` / `monitor serve`
  在启动清理阶段崩溃（§146.3）。

- **最新本地门禁（2026-12-23，§145 UI 只读提示）**：Build 12 项目 0 错误 0 警告；
  Test **1964 项 = 1929 通过 / 35 SMB 跳过 / 0 失败**（无 NAS）；
  `dotnet format` 干净；随机模型 40 种子全绿。
  ★ **只读提示落地**：执行/预览因权限失败时，`RunProgress.ReadOnlyAccess` 带回「可访问但不可写」文件清单
  （`ReadOnlyEndpointInspector` 逐文件实读实写 + `Executor.DeniedFiles`），UI 用新模态浮层
  `Win32Window.ReadOnlyNotice.cs` 列出「路径 — 原因」，操作条同时给一行摘要。新增 13 项测试。

- **上一轮本地门禁（2026-12-23，§144 待办 #42 真 NAS 验收）**：Build 12 项目 0 错误 0 警告；
  Test **1951 项 = 1916 通过 / 35 SMB 跳过 / 0 失败**（无 NAS）；
  真 NAS 全量 **1951 项 = 1949 通过 / 1 跳过 / 0 失败**（跳过项 = 权限撤销，用户暂不做）；
  `dotnet format` 干净；随机模型 40 种子全绿。
  ★ **待办 #42 真 NAS 验收完成**：`SmbDirectoryMoveAcceptanceTests`（3 项真 NAS 用例）；
  顺手修掉阶段 2 目录整棵搬后 `PlanSummary` 的 `copyCount` / `itemCount` 漏扣计数 bug
  （`RenameMoveRewriter.ConvertedCopyCount` + 新增 `CoalescedCopyCount`、`SyncEngine.ItemCount` 公式）。

- **上一轮本地门禁（2026-12-23，§143 改名就地搬移阶段 2）**：Build 12 项目 0 错误 0 警告；
  Test **1948 项 = 1916 通过 / 32 SMB 跳过 / 0 失败**；`dotnet format` 干净；随机模型 40 种子全绿。
  ★ **待办 #42 阶段 2（目录级 Move）已落地**：整棵目录改名/挪动对端变成**一次目录改名**
  （`IFileSystemEndpoint.MoveDirectoryAsync` / `Directory.Move`，一次系统调用），不再逐文件搬；
  任意成员对不上 → 整组退回文件级（仍是改名不重传）。新增测试 14 项
  （`DirectoryMoveTests` 12 + `DirectoryMoveEndToEndTests` 2）。

- **上一轮本地门禁（2026-12-23，§140–§142 待办 #24 ①②③）**：Build 12 项目 0 错误 0 警告；
  Test **1934 项 = 1902 通过 / 32 SMB 跳过 / 0 失败**；`dotnet format` 干净。
  ★ **待办 #24 四条全部收口**：CLI 新增 `sync --run --i-confirm-delete-fuse`（§140）、
  `failures list|clear`（§141）、`recycle list|restore`（§142），加上 §139 的审计保留阈值可配。
  新增测试 14 项（`HostCliGapTests`）。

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
- **最新本地门禁（2026-12-23，§138 状态目录三阀可配）**：Build 12 项目 0 错误 0 警告；
  Test **1895 项 = 1863 通过 / 32 SMB 跳过 / 0 失败**（并行全量；首轮并行有 6 个红 = 2 个 UI 下标问题（已修）
  + 4 个 §123.3 既有偶发抖，重跑全绿）；`dotnet format` 干净。
  ★ **任务状态目录三个阀改成可配（§138，待办 #32）**：总量上限 4 GB / 年龄门槛 10 分钟 / 单轮 200 个文件
  从代码常量变成**每任务一份配置**（`StateDirectoryPolicy`）：CLI 三个选项
  （`--state-dir-max-mb` / `--state-dir-min-age-minutes` / `--state-dir-max-files`）+
  UI 三个字段（放字段列表最后，不挪别人下标）+ `status` 可见（新增 `stateDirectory` 段：
  当前占用 / 上限 / 门槛 / 单轮上限）。**安全纪律一点没放宽**（只删自己生成的、只删不在用中的、删了写审计）。
  新增测试 19 项（`StateDirectoryPolicyTests`）。
- **上一轮本地门禁（2026-12-23，§137 AOT 对照实验 + CI 门禁）**：Build 12 项目 0 错误 0 警告；
  Test **1876 项 = 1844 通过 / 32 SMB 跳过 / 0 失败**（串行全量；并行跑时 IPC/监控用例偶发抖，
  红的每次都不一样，是 §123.3 那个既有现象，不是本轮回归）；`dotnet format` 干净。
  ★ **AOT vs 自包含对照实验已落（§137，待办 #23）**：整包 zip **38.51 MB → 6.79 MB（小 5.67×）**、
  启动中位 **278.26 ms → 107.75 ms（快 2.58×）**、峰值 WS **−58.6 % ~ −61.0 %**、CLI 27 场景退出码全一致；
  **结论：不建议现在把 AOT 设为默认分发**（默认继续自包含，AOT 作可选轻量通道 + CI 门禁防腐化）。
  报告 `docs/experiments/30-AOT与自包含对照实验.md`；门禁 `.github/workflows/aot-gate.yml`。
- **上一轮本地门禁（2026-12-22，§136）**：Build 0 错误 0 警告；
  Test **1876 项 = 1844 通过 / 32 SMB 跳过 / 0 失败**（串行全量；并行跑时 3 个 IPC/监控用例偶发抖，
  红的每次都不一样，是 §123.3 那个既有现象，不是本轮回归）；`dotnet format` 干净；
  随机模型 **1..40 种子全绿**。
  （§124 加重命名识别 5 + 首次配置自动同步 1；§125 删升级提示 6、加列表列 3；
  §126 加端点可达性 6；§127 加刷新口径 4；§128–§136 改名就地搬移 **+28**。）
  ★ **改名就地搬移（Move）已落地**（§128–§136，待办 #42 阶段 1）：
  改名 / 挪文件 / 挪目录时，对端改为**原地改名**（不再重传内容）；真 NTFS 两端已验证
  「对端文件身份不变 = 确实没重传」。详案 `docs/experiments/29-改名就地搬移详案.md`。
  ★ 门禁口径：**并行**跑（默认）；本机并行时少数时间敏感用例会偶发抖
  （每次红的都不一样，都是文件占用/进程时序，见 §123.3）。
  判断「有没有真回归」时用串行复核：`dotnet test FileSync.sln -- xUnit.ParallelizeTestCollections=false`。
- **上一轮真 NAS 门禁（2026-12-20，§110 真 NAS = fnOS 192.168.1.101）**：
  **真 NAS 环境 1731 项 = 1730 通过 / 1 跳过 / 0 失败**（42 s；唯一跳过项 = 权限撤销，需 NAS 侧只读共享）；
  常规门禁 1731 项 = **1699 通过 / 32 跳过 / 0 失败**。
  **32 项跳过的 SMB / NAS 用例在真 NAS 上全部跑起来**（含 `MappedDriveEquivalenceTests` 3 项 ——
  夹具自己 `net use` 到真 NAS）。
  能力画像与 §04 历史真机实测一致（唯一差异：**这台 NAS 支持 ADS**，Samba 不支持）；
  诊断三档 = **Win32 67 / 3 / 5**，全退出码 6 且两端文件都保住；
  断联标定：远端消失 → exit 6，本地不删；远端回来但空 → **自动补齐远端**；
  第三方修改 → **零丢失**（旧版本进回收区）；非空目录删除 → 拒绝不递归。
  **本轮最重要的产出**：长驻监控在远端目录消失时**卡在 SMB 调用里**，
  **端点不可达延迟 64.4 秒才发现**，期间无任何诊断（fnOS 与 Samba 都复现）→ 新增待办 #34。
  报告：`docs/experiments/25-nas-live-fnOS真机验收.md`。
  **32 项长期跳过的 SMB / NAS 用例全部跑起来**（SMB 端点能力画像 8 · 变化通知 10 · 远端诊断 2 ·
  NAS 验收矩阵 6 · 映射盘等价 3 · 远端事件源接线 1 · 真机凭据 2，全绿）。
  能力探测结论与 fnOS 实测一致（`FileRenameInfoEx` 不可用 → 降级提交协议；USN / ADS 不支持）；
  诊断三档复核通过：共享名不存在 = **Win32 67**、目录不存在 = **Win32 3**、写权限被撤销 = **Win32 5**，
  三档都退出码 6 且**两端文件一个不少**。
  报告：`docs/experiments/24-nas-smb-lab-WSL-Samba等价验收.md`。
  **真 fnOS NAS 复测仍未做**（设备不在本机网段）。
- **上一轮门禁（2026-12-20，§108 回收区生效落点 + 清理器边界 + FOS_NOCHANGEDIR）**：Build 12 项目 0 警告 / 0 错误；
  Test **1731 项 = 1699 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净；随机模型 40 种子全绿；
  `-NativeAot` 三项目 publish 0 告警（Host 9.58 MB / Ui 5.16 MB / Launcher 2.38 MB）。
  `status --json` 新增 `effectiveStateRoots`（**只加不改**）：`stateRoots` 仍显示配置值（null = 默认落点），
  新字段显示**实际生效**的回收区落点（默认 `<root>\.filesync-trash`）；文本多两行说明是「默认」还是「显式配置」。
  回收区清理器边界补两条真文件系统用例：只删台账登记的条目，用户 / 第三方放进去的文件一律不动。
  `IFileOpenDialog` 补 `FOS_NOCHANGEDIR`（选完不许改进程当前目录）。
- **上一轮门禁（2026-12-20，§107 任务状态目录瘦身 = 待办 #31）**：Build 12 项目 0 警告 / 0 错误；
  Test **1727 项 = 1695 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净；随机模型 40 种子全绿。
  新增 `StateArtifactPruner`（Storage 层）：每轮开头删掉不再被使用的旧扫描索引，
  状态目录总量超上限（默认 4 GB）时按最旧继续清自己生成的产物（计划文件 / 溢写段）；
  三条纪律：只删自己生成的命名 / 只删不在用中的（续扫索引 + 刚写完的受保护）/ 删了写审计
  （新记录类型 `StateArtifactPruned`，压缩时永不丢）。
- **上一轮门禁（2026-12-19，§106 文件夹选择框换成现代 IFileDialog）**：Build 12 项目 0 警告 / 0 错误；
  Test **1714 项 = 1682 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净；随机模型 40 种子全绿；
  `-NativeAot` 三项目 publish 0 告警（Ui exe 5.16 MB）。
  `Win32FolderPicker` 换成现代 `IFileOpenDialog`（手写 COM vtable 槽位 + GUI 线程 STA），
  建不出来/配置失败回退旧 `SHBrowseForFolderW`；新增 `Win32FolderPickerTests`（3 项，含真 COM 不弹窗的配置读回）。
- **上一轮门禁（2026-12-19，§105 回收区落点进 root 内的 .filesync-trash）**：Build 12 项目 0 警告 / 0 错误；
  Test **1711 项 = 1679 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净；随机模型 40 种子全绿。
  端点级状态（回收区 / 隔离区）默认落在**各自同步 root 内**的 `.filesync-trash`（同卷 → 回收走原子改名）；
  F15 拆成两条（任务级仍禁重叠、端点级只许落在那个保留目录）；扫描器排除扩到任意层级（ScannerVersion 1.0→1.1）。
  用户最初那条「A 侧数据目录（C:）与 root（D:）不在同一卷」的报错**消失**。
- **上一轮门禁（2026-12-19，§104 回收区策略逐侧可配）**：Build 12 项目 0 警告 / 0 错误；
  Test **1703 项 = 1671 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净；随机模型 40 种子全绿。
  回收区三个阀（字节上限 / 保留天数 / 单轮条数）改成**逐侧可配**：UI 配置页六个字段 + CLI 六个选项，
  默认 **2 GB / 120 天 / 1000 条**（原 10 GB / 30 天，老任务也按新默认生效 = 行为变更）。
  新增 `RecyclePolicyTests`（16 项，含引擎逐侧生效）；`RecycleCleanupPolicy` 搬到 Abstractions（配置与运行时共用一个类型）。
- **上一轮门禁（2026-12-19，§103 AOT 发布落地）**：Build 12 项目 0 警告 / 0 错误；
  Test **1655 项 = 1655 通过 / 0 失败**（32 项 SMB 跳过）；Format 干净。
  `tools/release/publish-local.ps1` 新增 `-NativeAot`：AOT 产物落到 `Publish\Release-aot\`，
  zip `Publish\FileSync-0.1.0-win-x64-native-aot.zip` = **6,908,525 B（6.6 MB）**（自包含 zip 是 38 MB 的 1/5.8）；
  产物冒烟（启动器 / Host CLI / task add / sync preview+run / status / journal / recover / autostart）全过。
  **注意**：AOT 还不是默认分发形态 —— §7 对照实验未做（待办 #23 第 2 条）。
- **上一轮门禁（2026-12-19，§102 UI 交互优化：新建任务简化 / 文件夹选择 / 顶部工具条）**：Build 12 项目 0 警告 / 0 错误；
  Test **1687 项 = 1655 通过 / 32 跳过 / 0 失败**；Format 干净；Ui AOT publish 0 告警；
  真机截图复核主界面 + 新建任务对话框布局正常。
- **上一轮门禁（2026-12-19，§100 JSON 源生成 / NativeAOT 兼容）**：Build 12 项目 0 警告 / 0 错误；
  Test **1663 项 = 1631 通过 / 32 跳过 / 0 失败**；Format 干净；随机模型 40 种子全绿；
  src 8 个项目开 `IsAotCompatible=true`（反射式 JSON 回归直接变编译错）；AOT publish 三个 exe
  0 告警（Host 9.45 MB / Ui 5.07 MB / Launcher 2.38 MB）且产物 CLI + IPC + UI HostBridge 冒烟全过。
- **上一轮门禁（2026-12-19，§99 托盘图标修复）**：Build 12 项目 0 警告 / 0 错误；
  Test **1663 项 = 1631 通过 / 32 跳过 / 0 失败**；Format 干净。
  修两处 P/Invoke 声明错：`ExtractIconExW` 写到 `user32.dll`（应在 `shell32.dll`）、
  `LoadIconW` 兜底把 `MAKEINTRESOURCE` 传成了字符串 `"32512"` → 托盘槽位在但空白一枚。
  新增 `Win32EntryPointTests`（反射所有 DllImport + `NativeLibrary.TryGetExport`）。
- 上一轮门禁（2026-12-18，§98 发布目录改到仓库根 `Publish/`）：Build 12 项目 0 警告 / 0 错误；
  Test **1661 项 = 1629 通过 / 32 跳过 / 0 失败**；Format 干净。
  发布默认输出：`Publish/Release/`（三个 exe + 文档 + VERSION.txt）；`-Package` 的 zip 在 `Publish/`；
  旧的 `artifacts/publish/` 已删。
- 上一轮门禁（2026-12-18，§97 用户文档 / 已知限制 / 恢复手册 = T5.5）：Build 12 项目 0 警告 / 0 错误；
  Test **1661 项 = 1629 通过 / 32 跳过 / 0 失败**；Format 干净。
  新增 `docs/恢复手册.md`（按症状查的处置步骤：三条红线 + 12 类场景 + 诊断三连），
  发布包里 `docs\` 四份文档齐全；T5.4/T5.5 与待办清单 #1–#4、#6 均已收口。
- 上一轮门禁（2026-12-18，§96 打包发布与升级路径 = T5.4）：Build 12 项目 0 警告 / 0 错误；
  Test **1661 项 = 1629 通过 / 32 跳过 / 0 失败**；Format 干净。
  新增：`publish-local.ps1` 发布时拷用户文档 + 写 `VERSION.txt` + `-Package` 压 zip（自包含 38 MB / 框架依赖 1.2 MB）；
  启动器可直接跑 `FileSync.exe version / doctor / task …`（不用先敲 host）；
  升级路径与 .NET 8 生命周期决策记在 `docs/experiments/23-发布打包与升级路径.md`。
- 上一轮门禁（2026-12-18，§95 抽屉改成可交互 = 待办清单 #4）：Build 12 项目 0 警告 / 0 错误；
  Test **1655 项 = 1623 通过 / 32 跳过 / 0 失败**；Format 干净。
  新增：文件双列「任务配置」抽屉可交互（并发数 −/数值/＋、冲突策略循环、排除规则逐条编辑 / 删除 / 新增）；
  改动立即经 Host 校验保存（成功以 Host 应答为准，失败只显示 Host 原话）；几何与命中共用 `UiDrawerPanel.Place`。
- 上一轮门禁（2026-12-18，§94 排除规则在扫描层生效 = 待办清单 #6）：Build 12 项目 0 警告 / 0 错误；
  Test **1631 项 = 1599 通过 / 32 跳过 / 0 失败**；Format 干净；随机模型 40 种子全绿。
  新增：排除规则在**扫描层**生效（命中路径不算摘要、被目录前缀规则覆盖的目录不再枚举子树），
  被排除路径仍进索引并带排除标记（`ScanIndexFormat.ExcludedFlag`），判定层语义不变（绝不产生删除）；
  checkpoint 带规则签名（规则变了不续扫），观察指纹含排除标记。
- 上一轮门禁（2026-12-18，§93 单 exe 分流 + 托盘 + 隐藏主窗口）：Build 12 项目 0 警告 / 0 错误；
  Test **1614 项 = 1582 通过 / 32 跳过 / 0 失败**；Format 干净；架构门禁含新模块 `FileSync.Launcher`。
  新增可用形态：`FileSync.exe`（单文件启动器，双击即用）→ 拉起带**托盘图标**的后台服务 → 打开界面；
  界面单实例（双击两次图标不再开第二个窗口，改为把老窗口叫到前台）；
  管道名从「Host/UI 各算一份」收拢到 `FileSync.Abstractions/Ipc/DesktopInstanceNames.cs`。
- 上一轮门禁（2026-12-18，§92 UI 使用审计与异步加载修复）：Build 11 项目 0 警告 / 0 错误；
  Test **1589 项 = 1557 通过 / 32 跳过 / 0 失败**；Format 干净。
  UI 现状：面上不写键位文字，右侧常驻「快捷键与操作说明」板块（当前操作 + 本画面快捷键），
  底栏按钮可点（键盘仍 100% 可达）；文件双列已补全鼠标（工具条三控件 / 点行 / 滚轮 / 双击打开 / 手型光标）；
  配置页单击字段行即编辑 / 切换取值；日志页顶部「日志文件 / 完成项」标签可点 + 日志文件列表可点；
  命令栏有焦点环（同画面 + 同动作 + 同标签），点灰按钮只在说明板块解释、不执行；
  帮助浮层与板块同一内容源（当前操作 + 本画面快捷键 + 浮层与通用，两列 760×440）；
  **§92 起数据加载全部异步（启动先显示窗口、后台 IPC + PostMessage 回 UI 线程）**，
  任务列表列坐标修正到明细区（修左上角与概要栏重叠）、文件双列支持 Host 分页/滚动条/抽屉盖在说明板之上、
  确认框与说明文字按宽度单位换行、输入框支持 Ctrl+V / Delete / Home / End。
- 最新本地门禁：Build 0 warning / 0 error；Test **1322 项**（不设 SMB 时 **1289 通过 / 32 跳过 / 0 失败**；
  设上真机 SMB 则 1 跳过 = 权限撤销待管理员配合）；Architecture Gate 全通过。
  （§74 精简 UI 后旧画面用例移除、新配置/日志/完成项用例补齐；§77 真机验收补 10 项
  UI 互操作与排除规则计数用例；此前 1318 项 = 1284/32/2 的 flake 记录见 §73.8，
  §77.8 记了另一条已确认在基线复现的 flake。）
  （基线 779 = 767/12/0；阶段 3 五刀 +79；T2.6 空闲审计、T2.2 凭据、T2.5 首刀、T4.1 IPC +28 另计；
  T3.3 SMB CN +22；T2.7 验收矩阵 +5；X2 断联标定 +2；T2.2 凭据 CLI +28；T2.2 凭据端到端与过期诊断 +17；
  T2.4 Host 开关与心跳 +10。§64 量具零扰动不改用例数，只是让它不再偶发红；T2.6 后台定时 +18（§65）；
  T4.2 UI 骨架 +42（§66）；T3.4 常驻形态 +42（§67）；T3.4 开机自启注册物 +28（§68）；
  **T4.3 首次预览/进度 +44（§69）**；**T4.4 冲突/恢复/日志中心 +24（§70）**；
  **T4.5 设置与排除规则 +56（§71）**；
  **回收区查看/定位/还原界面 +43（§72）**；
  **UI 互操作四刀 +9（§73）**；**排除规则回显 +13（§73.7）**；
  §66.6 把「采样器按间隔采到样本」从时间假设改成等够为止，断言未放松。）
- **真实 NAS 状态**：2026-12-17 本轮曾连上（`\\192.168.1.101\filesync`，飞牛 fnOS），
  跑出 **1312 项 = 1311 通过 / 1 跳过** 的 NAS 验收结果（§77.7 之前的 §74.4 基线）。
  **2026-12-18 收尾时 NAS 又离线了**（ping 100% 丢包、445 不可达、Win32 错误 67）
  ⇒ 本轮的 SMB 用例跑不了，§77 的新改动（UI 层）不触及 NAS 路径，
  NAS 结论仍以 §59 / §62 / §63 的记录为准。
  凭据那一刀另有**两个真 SMB 服务端**的等价验证（本机 `\\localhost\C$` 真 1326 + WSL Samba 端到端成功，见 §62）。
  坑：在 Git Bash 里设这个环境变量必须写**四个**反斜杠，否则被折成单反斜杠、路径变 `E:\192...`，
  会伪装成 9 项 SMB 用例失败 —— 这就是先前误判「NAS 不可达」的同一个坑（§5 坑 20）。

## 2. 断点（2026-12-16）

**隔离区 sidecar 崩溃缺陷已修（§147，2026-12-24）**：§146.3 的缺陷按建议修法落地，另加两层兜底。
清理器跳过 `.filesync-trash`；操作编号合法性收口到 `TemporaryFileNaming.IsValidOperationId`（64 上限，两边对齐）；
临时文件名后缀非法 → 不再当临时文件；单个候选出错 → 保留 + 记账，不带走整轮同步。
门禁 1971 项 = 1936 通过 / 35 跳过 / 0 失败；真实 CLI `sync --run` 端到端退出码 0（老 sidecar 不用手清）。
**未做**：真 NAS 上复跑该缺陷、隔离区人工处理界面、§146.2 的 journal 自动压缩阈值。
**下一步**：journal 自动压缩阈值（需先在大规模数据上标定）；待办清单里 ⬜ 的条目。

**运行时内存占用实测 + 发现隔离区崩溃缺陷（§146，2026-12-23）**：纯测量（未改产品代码），
报告 `docs/experiments/31-运行时内存占用实测-2026-12-23.md`。空闲常驻（AOT）= 2 进程合计 WS 65 MB；
引擎 1 万文件稳态 WS 74.5 MB / 存活托管堆 1.9 MB；10 万文件扫描 WS 60.2 MB / 存活堆 0.95 MB（有界）。
**新发现**：journal 累积让同步峰值随运行时长单向爬升（5.4 MB→51 MB，10.2 MB→70–87 MB；每轮 +1.15 MB/万文件），
根因是 §41.6 明确「没做」的自动压缩阈值。
**新缺陷（已在 §147 修掉）**：隔离区 sidecar 被清理器当成孤儿临时文件 → `sync --run` / `monitor serve` 启动清理崩溃
（§146.3；修法见 §147）。
**下一步**：journal 自动压缩阈值（需先在大规模数据上标定）；待办清单里 ⬜ 的条目。

**UI 只读提示（§145，2026-12-23）**：新增 `ReadOnlyFileEntry` / `ReadOnlyAccessReport` +
`RunProgress.ReadOnlyAccess`；`ExecutionSummary.DeniedFiles`（AccessDenied 路径按侧别收集）；
`SyncRunManager.BuildDeniedReports` 合并 `ReadOnlyEndpointInspector.Inspect(root, side)`；
UI 新增 `UiReadOnlyNotice` + `Win32Window.ReadOnlyNotice.cs` 模态浮层（键盘/滚轮滚动，Esc/Enter 关闭），
在 `SyncNow.ApplySyncNowFailure/Success` 与 `FilePair.ApplyFilePreviewFailure` 弹出。
**未做**：真 NAS 只读共享端到端实跑、UI 浮层人工目视确认。
**下一步**：待办清单里 ⬜ 的条目（#41、#33、#35、#14、T2.5/T2.6/T3.4/X3/X4 等）。

**待办 #42 真 NAS 验收完成 + 阶段 2 计数修正（§144，2026-12-23）**：新增
`SmbDirectoryMoveAcceptanceTests`（3 项真 NAS 用例）并全部通过；修掉 `RenameMoveRewriter` /
`SyncEngine` 的 `CopyCount` / `ItemCount` 计数漏扣（新增 `CoalescedCopyCount`）。
真 NAS 全量门禁 1951 项 = 1949 通过 / 1 跳过 / 0 失败（跳过 = 权限撤销，用户暂不做）。
**未做**：权限撤销真 NAS 验收（暂时不做）、`docs/` 用户文档旧描述同步（`docs/` 只读）。
**下一步**：待办清单里 ⬜ 的条目（#41、#33、#35、#14、T2.5/T2.6/T3.4/X3/X4 等）。

**改名就地搬移阶段 2（目录级 Move）已落地（§143，2026-12-23）**：待办 #42 两阶段完成。
整棵目录改名/挪动对端 = 一次 `MoveDirectoryAsync`（`Directory.Move` 一次系统调用）；
目录组门（目录配对成员 + 根以下逐段一致 + 无被拒成员毒化 + 唯一新根）任一不满足整组退回文件级；
改写层吸收目录脚手架（新根 `CreateDirectory` / 旧根 `DeleteDirectory*`）；执行层失败不降级；
恢复层按「新在旧不在→补记 / 新旧都在→人工 / 新不在→重扫」判。门禁 1948 项 = 1916 通过 / 32 跳过 / 0 失败。
**未做**：真 NAS 验收、`docs/` 用户文档旧描述同步（`docs/` 只读）。
**下一步**：待办 #41（监控无触发源）等待办清单里 ⬜ 的条目；#42 剩余只差真机/文档。

**待办 #24 四条全部收口（§139–§142，2026-12-23）**：CLI 缺口已补齐。
① `sync --run --i-confirm-delete-fuse`（预览下拒绝，放行写进文本 + JSON + 审计报告）§140；
② `failures list|clear --key|--all`（台账坏了会明说，不装作清成功）§141；
③ `recycle list|restore`（搬移全转 `RecycleCenterService`，绝不覆盖，拒绝→退出码 5）§142；
④ 审计报告保留阈值 `--audit-retention-max-reports/--audit-retention-max-age-days` §139。
新增测试 14 项（`HostCliGapTests`）；门禁 1934 项 = 1902 通过 / 32 跳过 / 0 失败。
**下一步**：待办 #42 阶段 2（目录级 Move，详案 `docs/experiments/29-改名就地搬移详案.md`）。
**过时描述待同步**：`docs/已知限制.md` §1.2–1.4 / §4.1、`docs/恢复手册.md` §7/§8（`docs/` 只读）。

**审计报告保留阈值已可配（§139，2026-12-23）**：待办 #24 第 ④ 条收口。
`AuditReportRetentionPolicy`（Abstractions，可落盘，默认 30 份 / 90 天）+ `RetentionOptions.FromPolicy`（唯一换算点）+
`TaskDefinition.AuditReportRetention` → `SyncTask.AuditReportRetention` → `SyncCommand` 的清理；
CLI `--audit-retention-max-reports` / `--audit-retention-max-age-days`、UI 两个字段、`status` 新增 `auditReportRetention` 段。
安全纪律没放宽（只删自己产出的命名、先落 journal 再删）；新增测试 25 项。
**下一步**：待办 #24 的 ①–③ 已在 §140–§142 完成（整条收口状态见 §142.6）
→ 待办 #42 阶段 2（目录级 Move）。

**任务状态目录三阀已可配（§138，2026-12-23）**：待办 #32 收口。
`StateDirectoryPolicy`（Abstractions，可落盘）+ `StatePruneOptions.FromPolicy`（唯一映射点）+
`SyncTask.StateDirectory` → `TaskWorkspace` → 引擎；
CLI 三个选项（`--state-dir-max-mb` / `--state-dir-min-age-minutes` / `--state-dir-max-files`）、
UI 三个字段（**放字段列表最后**，不挪别人下标）、`status` 新增 `stateDirectory` 段（占用 + 上限 + 门槛）。
安全纪律没放宽；新增测试 19 项。**下一步**：待办 #24（CLI 四项缺口）→ 待办 #42 阶段 2（目录级 Move）。

**AOT 对照实验 + AOT 持续门禁已落地（§137，2026-12-23）**：待办 #23 收口。
报告 `docs/experiments/30-AOT与自包含对照实验.md`（AOT 整包 6.79 MB vs 自包含 38.51 MB，
启动快 2.58×/5.05×，峰值 WS −58.6 %~−61.0 %，CLI 27 场景退出码全一致）。
**结论：不改默认分发形态** —— 默认继续普通自包含，AOT 作可选轻量通道；用
`.github/workflows/aot-gate.yml`（AOT publish + 冒烟 + 体积门禁）持续防 AOT 通道腐化。
复评条件 5 条见 §137.4；**未做 11 项**见 §137.6（真 NAS / GUI / daemon 长跑 / AOT dump / 反射静态审计等）。
**下一步建议**：把「全仓反射依赖静态审计」与「`doctor` 运行时文案按 AOT 分别输出」补掉（见待办 #23 复评条件 ③④）。

**改名就地搬移（Move）阶段 1 已落地（§128–§136，2026-12-22）**：待办 #42 阶段 1。
详案 `docs/experiments/29-改名就地搬移详案.md` §8 分 8 步，步 1–7 已完成（步 8 文档待授权）。
已定板（监督者拍板）：失败回退落在**同一条 item 内**（执行器自己补做 Copy + 永久删旧路径）；
旧路径墓碑**顺手写**；**只做阶段 1（文件级）**，目录级 Move 不做；
**源端复核降级为元数据级**（§136：改哪一侧就对那一侧做内容级证明，只读的那一侧元数据就够）。
**三处与详案的偏差**（已在 §131 / §134 / §136 写清）：① 搬后不再重算一遍摘要（内容刚证明过，重复读不增信息）；
② 恢复的 Move 判据改成与复制行同口径（详案那两条「人工」会把一次断电变成**永久卡死**，随机模型种子 5 撞出）；
③ 源端复核从完整摘要降为元数据（省掉一遍全文读；目标端仍保持内容级复核）。
**未做**：阶段 2（目录级 Move）、真 NAS 验收、`docs/` 里的用户文档同步（`docs/` 只读）。

**UI 已按用户要求精简重构（§74，2026-12-17）**：只保留「任务配置 + 配置的日志/完成项」两个能力，
画面只剩 `TaskList` / `ConfigDetail` / `LogView`；预览/决策/进度、冲突中心、恢复中心、回收区界面已从 UI 移除
（能力仍在 CLI / Host IPC）。配置读写新增 `GetTaskConfig` / `SaveTaskConfig` / `DeleteTask`，
完成项新增 `ListCompletedItems`（IPC SchemaVersion 4，只加不改）。方案见 `docs/experiments/19-UI精简重构方案.md`。

**UI 优化第一步已落（§88，2026-12-19）**：去掉面上全部键位提示文字；新增常驻右侧「快捷键与操作说明」板块
（点按钮显示该操作说明）；底栏按钮化（4 屏）+ 浮层确认/取消/关闭可点；键盘映射全部保留。
**第二步已落（§89）**：文件双列鼠标补全 —— 工具条三个可点控件（类别 / 筛选 / 详细）、点行选中、
滚轮、双击行打开（`CS_DBLCLKS`）、手型光标；浮层开着时滚轮不再改动背后选中项。
**第三步已落（§90）**：配置页单击字段行即编辑 / 切换取值；日志页顶部「日志文件 / 完成项」标签可点 +
左侧文件列表可点；修两处绘制/命中坐标错位（列表区少算 26px 标题条；日志文件列表用右侧行号索引）。
**第四步已落（§91，四步收口）**：命令栏焦点环 + `IsCurrent`（同画面同动作同标签，修跨画面 Esc 串高亮）、
点灰按钮只在说明板块解释不执行、Tab 焦点区抽屉描边、帮助浮层与说明板块同一内容源（`UiShortcuts.Wrap` + 当前操作 + 两列目录 760×440）。
**UI 使用审计与修复已落（§92，2026-12-18）**：真机审计记录并修掉 Host 不可达时的 6–12 秒启动假死/每次 3 秒阻塞
（改异步加载）、任务列表列坐标错位（左上角文字重叠/点错行）、文件双列抽屉被说明板遮挡、加载态不自动刷新、
确认框/说明截断、文件双列分页与滚动条、输入粘贴等；完整数字与清单见 `docs/experiments/22-UI使用审计与修复.md`。

> 临时目录：`work-ui-build/`（已清；本机 `FileSync.Host.exe` 占默认 `artifacts/` 时用 `--artifacts-path` 绕开）。
> 剩余可选：真机验证（历史事故：WM_PAINT 抛异常会导致窗口纯黑、EndPaint 不执行）。

**待办清单 #6 已落（§94，2026-12-18）**：排除规则在**扫描层**生效 —— 命中路径不算摘要、
被目录前缀规则覆盖的目录不再枚举子树（本机 2000 文件实测 2.0 s → 0.57 s）；
被排除路径仍进索引（`ExcludedFlag`），判定语义不变（**绝不产生删除**）；
checkpoint 带规则签名（规则变了整轮重扫），观察指纹含排除标记。

**待办清单 #4 已落（§95，2026-12-18）**：文件双列「任务配置」抽屉可交互 —— 并发数（−/数值/＋）、
冲突策略（循环）、排除规则（逐条编辑 / 删除 / 新增）；改动立即经 Host `SaveTaskConfig` 校验保存，
失败只显示 Host 原话；抽屉展开时键盘焦点在抽屉上（↑↓ 选行、←→ 调整、Enter 编辑/切换、Delete 删规则、A 新增）；
测试 `tests/FileSync.Tests/UiDrawerTests.cs`（24 项）。

**下一批**：无可排的编码任务（用户 2026-12-18 拍板 #5 同步历史台账暂不做）；阶段 5 剩下的 T5.1/T5.2/T5.3
（内存、长稳、兼容矩阵）是测量/长稳类，需单独排期。

**T5.5 已落（§97）**：`docs/恢复手册.md`（症状 → 处置步骤），三份用户文档互链并进发布包；
**T5.4 已落（§96）**：发布包（zip：自包含 38 MB / 框架依赖 1.2 MB，含 docs\ 与 VERSION.txt）；
`FileSync.exe version / doctor / task …` 可直接跑；升级路径与 .NET 8 生命周期决策见
`docs/experiments/23-发布打包与升级路径.md`；**没做** MSI/Inno 安装程序、代码签名、自动更新。

**托盘图标不显示修复（§99，2026-12-19）**：用户报「程序在托盘运行的时候，没有图标」——
实测根因是两个 P/Invoke 声明错（`ExtractIconExW` 库名写成 user32、兜底 `LoadIconW` 传字符串）；
`Shell_NotifyIcon` 一直返回成功、槽位也在（`Shell_NotifyIconGetRect` 有 rect），只是 hIcon = NULL 什么都不画。
已修 + 新增 `Win32EntryPointTests` 门禁；重跑发布脚本，`Publish/Release/` 已更新。

**JSON 源生成 / NativeAOT 兼容（§100，2026-12-19）**：System.Text.Json 反射用法全部迁到源生成上下文
（`IpcJsonContext` 在 Abstractions 供 Host/UI 共用 + 各模块私有上下文），`JsonArray.Add<T>` 改
`JsonValue.Create` + 非泛型 `Add(JsonNode?)`，匿名载荷改具名 record；8 个 src 项目加
`<IsAotCompatible>true</IsAotCompatible>` 把反射式 JSON 变成编译错误。AOT publish 三 exe 0 告警，
实测 CLI（task/sync/journal/recover/monitor/audit/credential）、IPC 12 条应答、UI 侧 HostBridge
（Send / HostPreview）全通。**默认分发形态未改**（仍框架依赖/自包含）；`publish-local.ps1` 还没加
`-NativeAot` 开关，`docs/v3-低内存存储与扫描架构.md` §7 要求的「AOT vs 自包含对照实验」也还没落
`docs/experiments/`（采用 AOT 前必须先补）。

**UI 交互优化（§102，2026-12-19）**：新建任务从「17 个字段的配置页」改为轻量模态框（只选 A/B 两个目录，
任务名按路径自动生成，其余用产品默认值）；同步目录改为系统文件夹选择框（`SHBrowseForFolderW`，仅目录）——
任务列表和配置页的 A/B 端目录都点开选择框；操作按钮从底栏搬到顶部工具条（标题下），底栏只留状态行。
测试 1687 = 1655 通过 / 32 跳过 / 0 失败，真机截图复核主界面与新建对话框。

**文件夹选择框换现代对话框（§106，2026-12-19，待办 #30）**：`SHBrowseForFolderW` → `IFileOpenDialog`
（手写 COM vtable：GUID/槽位逐个对 SDK；`CoCreateInstance` → 选项 `FOS_PICKFOLDERS|FOS_FORCEFILESYSTEM|FOS_PATHMUSTEXIST`
→ `SHCreateItemFromParsingName` 设初始目录 → `GetResult`/`GetDisplayName` 取路径），失败回退旧实现。
测试 1714 = 1682 通过 / 32 跳过 / 0 失败（新增 `Win32FolderPickerTests` 3 项，含真 COM 不弹窗的配置读回）。

**真 NAS（fnOS）验收已跑通（§110，2026-12-20）**：32 项跳过的 SMB / NAS 用例在**真 NAS** 上全部跑起来
（1731 项 = 1730 通过 / 1 跳过 / 0 失败）；能力画像、诊断三档、断联标定、第三方修改零丢失、回收区语义全部通过；
**新发现**：长驻监控的端点发现延迟 **64.4 秒**（扫描 B 侧无 IO 超时）→ 新增待办 #34、#35。
**权限撤销那 1 项仍缺**：需要 NAS 管理员在 fnOS 上建一个只读共享。

**NAS 验收已在 WSL Samba 等价环境做通（§109，2026-12-20）**：32 项跳过的 SMB / NAS 用例全部跑起来
（NAS 环境全量 1731 项 = **1731 通过 / 0 跳过 / 0 失败**，44 s）；
能力探测与 fnOS 实测一致；诊断三档（Win32 67 / 3 / 5）复核通过，两端文件都保住；
报告 `docs/experiments/24-nas-smb-lab-WSL-Samba等价验收.md`。
**真 fnOS NAS 复测仍未做**（设备不在本机网段，差异逐条列在报告 §8）。
**顺带定位到一个既有 flake**：`HostCliMonitorTests.变化提示会触发一轮同步` 在高并发全量下偶发红，
A/B 证明**与本轮改动无关**（旧提交同样红）→ 新增待办 #33（本轮只定位、未修）。

**回收区生效落点可见 + 清理器边界已落（§108，2026-12-20，待办 #29 剩余）**：`status --json` 新增
`effectiveStateRoots`（**只加不改**；`stateRoots` 仍是配置值），文本多两行说明落点是「默认（跟着 root 走）」
还是「显式配置」；回收区清理器补真文件系统边界用例（只删台账登记的条目，用户 / 第三方放的文件不动）；
`IFileOpenDialog` 补 `FOS_NOCHANGEDIR`（选完不许改进程当前目录）。
测试 1731 = 1699 通过 / 32 跳过 / 0 失败。**规范文档同步仍未做**（`docs/` 只读，§108.4 列了要改的点，待监督者拍板）；
**`IFileDialog` 真机点选验收仍未做**（本轮没有桌面会话，如实记「未验过」）。

**任务状态目录瘦身已落（§107，2026-12-20，待办 #31）**：每轮开头删掉不再被使用的旧扫描索引
（`scans/<侧>/scan-<epoch>.idx` 从此不再无限堆积），状态目录总量超上限（默认 4 GB）时按最旧继续清
自己生成的产物（计划文件 / 扫描溢写段 / 剩余索引）。三条纪律：**只删自己生成的命名**、
**只删不在用中的**（被 checkpoint 指着的续扫索引 + 刚写完 10 分钟内的文件受保护）、**删了写审计**
（新记录类型 `StateArtifactPruned`，进 `JournalCompactor.NeverDrop`，压缩不许丢）。
接线：`SyncEngineOptions.StatePrune`（null = 不做）→ `TaskWorkspace` 默认装配 → 引擎在**轮次开头**调用
（末尾删会打断正在读索引的预览流程）→ `SyncRunResult.StatePrune` 可观测。
测试 1727 = 1695 通过 / 32 跳过 / 0 失败（新增 `StatePruneTests` 13 项）。


**精简版 UI 已做真机验收（§77，2026-12-18）**：起真进程 + 真 Host 走完整配置流程，
挖出并修掉**三个只有真机能暴露的缺陷** —— 原生标题栏只显示首字母 `F`
（根因：`DefWindowProc` 的 P/Invoke 漏写 `CharSet`，被 CLR 绑成 `DefWindowProcA`）、
按 A 新增排除规则变成 `a*.tmp`（触发键的 `WM_CHAR` 混进输入框）、
配置概要「排除规则 0 条」永远是 0（读了保存时才拼的 `Draft.Exclude`）。
新增 5 项互操作门禁 + 1 项真机标题门禁 + 1 项排除规则计数门禁。
**注意 `TranslateMessage` 没有 A/W 双版本**（user32.dll 只导出无后缀的那个）——
写错入口名编译期发现不了，已用 `GetProcAddress` 做成 7 ms 的门禁。

一句话：**阶段 1 已出闸；阶段 2/3 剩下的真机项现在都能做了**（**fnOS NAS 当前不在本机网段**，
本轮改用本机 `\\localhost\C$` 与仓库自带 WSL Samba 做等价真机验证，§62.5）。
下一步：**T2.2 凭据已彻底收口（§61 + §62）** —— 端到端跑通、真 1326 过期诊断、按侧凭据；
**T2.4 第三刀已收口（§63）** —— Host 侧 `--lease` 开关 + 心跳续租（能力门槛 ReliableLease）；
**T2.7 验收矩阵已跑完三类**（§59，权限撤销待管理员配合）；
**X2 断联标定已做**（§60）；
**T2.6 后台定时触发已落**（`audit daemon`，§65）—— 只剩空闲时段审计与分级限速；
**T4.2 UI 窗口骨架已落**（§66）—— 三区 + 底栏 + 全键盘可达就位，下一步 T4.3 接任务列表；
**T4.3 首次预览 / 决策 / 进度已落**（§69）—— 只读预览 + 观察指纹闸门 + 决策面 + 阶段级进度；
**T4.4 冲突中心 / 恢复中心 / 日志已落**（§70）—— 冲突按「当前策略下实际会怎么做」展示、
恢复中心只读 + 显式「立即恢复」、日志可读尾部；
**T4.5 设置与排除规则已落**（§71）—— 排除规则在**判定层**真生效（命中即「不存在」、
绝不产生删除结论、不改 Base）、排除项进预览「排除项」分类、设置页可增删；
**回收区查看 / 定位 / 还原界面已落**（§72，属 WORKLOG §2「界面类」债务，计划里无独立编号）——
看一眼只读、还原需二次确认且绝不覆盖；**已知限制 D9**：回收区只存 basename，还原目标是推定值；
**T4.6 UI 内存与隔离验收 —— 已被用户明确暂停**（§73）。已收的部分：
`6ecddd0` 修了**四个 P/Invoke 缺陷**（`FileSync.Ui.exe` 此前启动即崩、根本起不来），
新增 9 项门禁（6 项字节断言 + 3 项端到端）。**未收的部分**：内存量具实测不可复现
（同一档任务在 6.6 / 17.2 MB 之间跳变，根因是对照组单点采样，未验证）、
隔离验收（UI 强杀 Host 活 / Host 挂 UI 不崩）、G4 的 System.IO 断言。
量具已按指示撤出主工作区，**临时目录已清理**；重建方法与下一步要改的地方全在 §73.5（自带数字，不依赖已删目录）；
**配置文件驱动同步已实测可用**（实验 18，§73.6）—— 不靠 UI 也能跑同步；
顺手挖出并修掉**排除规则静默失效**（§73.7：`node_modules` 排不掉目录，需写 `node_modules/`）；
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
- **阶段 4/5**：T4.6（UI 内存与隔离验收）、T5.1–T5.5（内存达标、24h 长稳、兼容性矩阵、打包发布、用户文档）。
- **T4.3 的已知缺口**：冲突策略「以 A 为准 / 以 B 为准 / 只同步新增」**引擎尚未实现**
  （计划器不读 `ConflictPolicy`），Host 对这三种策略**明确拒绝**并说明原因；
  要落地它们需要先扩展判定表的语义（规范只读，需产品拍板）。
- **界面类**：回收区/隔离区的查看·定位·还原界面属阶段 4；排除规则过滤属 T4.5（当前 `task add --exclude` 直接拒绝，退出码 2）。
  **回收区那一半已落**（§71）；隔离区条目仍只在恢复中心计数里体现。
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
> 结论：新增 `PlanStoreTests` / `PlannerTests` 各 4 项，计划文件加 CRC 与 footer 条目数校验，Planner 只在两侧观察完整且判定明确时才生成删除动作。
> 数字：Build 0 warning / 0 error；Test 228 项（221 通过 / 7 跳过 / 0 失败）；Format Verify 通过（顺手修了 Planner / CommitProtocol / LeaseRaceCommand 的既有格式问题）。
> 坑/未做：`PlanReader` 读完长度前缀后又从流里重复读一次导致正文错位 → 复用已读前缀；Executor 错误分类独立断言、目录/空目录规则、分批等价、T1.4 目标 ≥250 项均未完成。
## 9. 2026-12-12 T1.4：Executor / BaseStore 安全收口与回归
> 结论：执行前复核目标完整指纹与可用 FileId，Base 只在存在已验证变更时推进（否则 `BaseAdvanced=false`），BaseStore 拒绝比较键冲突（大小写折叠后相同、原文不同的路径）。
> 数字：CI 曾报 254 项（246 通过 / 7 跳过 / 1 失败），失败因大小写冲突用例预期写错，已改为「验证拒绝冲突并保留原 Base」。
> 坑/未做：合并后替换正式 Base 报句柄错误 → 先释放旧 Base 读取句柄；`{side}` 占位符走 `string.Format` 抛 `FormatException` → 改显式替换。
## 10. 2026-12-12 接受建议后：T1.4 边界测试与可靠性修复
> 结论：用户确认不跳过可靠性门禁；merge-walk 三路 Head 实现 `IAsyncDisposable`、`ReconcileAsync` 用 `await using` 释放异步枚举器。
> 数字：CI #120（run `48947569391`）全绿；TRX 261 项 = 254 passed / 7 skipped / 0 failed；独立 Architecture Gate 23/23。
> 坑/未做：内存用例偶发红（10 倍文件数存活堆 +2.04 MiB）根因是三路 Head 未释放枚举器，2 MiB 阈值未放宽；空目录是否必须同步当时仍未定（→ §11）。
## 11. 2026-12-12：确认首版必须支持空目录同步
> 结论：用户明确首版必须支持空目录同步，新增 `docs/目录同步与事务语义.md` 定义目录三方判定、无指纹目录 Base、创建/删除顺序、类型冲突子树隔离、仅空目录回收、Journal 与恢复协议。
> 坑/未做：目录不伪造内容哈希；非空目录绝不递归删除或整体移动；文件先于目录、子目录先于父目录；目录删除需完整扫描且仅空目录。目录删除尚未进入可执行计划（留 T1.5/T1.6）。
## 12. 2026-12-12：T1.4 首批目录同步代码
> 结论：目录作为独立节点进入 Reconciler（无指纹），计划新增 `CreateDirectory` 动作，端点新增幂等 `CreateDirectoryAsync`，Executor 按 Prepared → Create → Verify → Completed → BaselineUpdated 写 journal 并只落 Kind=Directory / Length=0 / 无指纹的 Base 条目。
> 数字：run `48950303888` 全绿：Build 0 warning / 0 error；Test 278 项（271 passed / 7 skipped / 0 failed）；Format Verify 与 Architecture Gate 通过。
> 坑/未做：Architecture Gate 编译期误用不存在的 `ScanEntry.Exists` → 改查 `IsTombstone`；目录创建崩溃恢复依赖 T1.6、目录删除依赖 T1.5，不得宣称空目录同步已可发布。
## 13. 2026-12-12：目录同步首轮 CI 失败修复
> 结论：修两处 —— 目录删除候选方向写反（A 缺失而 B 仍有目录时应删 B）、内存测试计数口径未把每个目录节点算进去。
> 数字：前一轮 `f2e9d8a` Build 成功但 Test 276 项中 267 passed / 7 skipped / 2 failed；2 MiB 内存增长阈值未放宽。
> 坑/未做：修复提交 `cf699d7`（方向）与 `8184131`（计数口径）；目录删除仍不进 Planner 执行。
## 14. 2026-12-12：T1.4 目录创建与计划格式校验 CI 收口
> 结论：计划格式加防御性校验（拒绝不支持版本、校验 action / direction / retryClass 枚举值），目录侧已有独立判定、Directory Base、空目录创建计划、方向约束、类型冲突子树隔离。
> 数字：run `48950303888`（#202）全绿：Build 0 warning / 0 error；Test 278 项（271 / 7 / 0）。
> 坑/未做：7 项跳过均为 SMB 能力/协议测试，不能解释为真实商用 NAS 已验收；目录删除仍只是 Reconciler 候选。
## 15. 2026-12-12：T1.4 目录 Base 与计划格式边界加固
> 结论：BaseStore 目录条目不变量（`Kind=Directory` / `Length=0` / `FullHash=null`，非法条目不被后续同路径记录掩盖）；PlanFormat 严格解码（限定 payload、拒尾随字节、拒非 0/1 布尔、拒空 OperationId）；Planner 批次等价性扩到目录动作。
> 数字：run `48953699616` 全绿：Build 0 warning / 0 error；Test 295 项（288 passed / 7 skipped / 0 failed）。
> 坑/未做：内存用例在 push workflow 偶发红（3.1–3.7 MiB）根因是全进程托管堆采样受并行测试干扰 → 加预热 + 内存敏感集合禁并行，2 MiB 门槛未放宽。
## 16. 2026-12-12：T1.4 收口（目录模型 + 创建事务）
> 结论：目录专用三方判定只看「存在性 + 类型 + 观察可信度」；两个目录动作只进计划（`DeleteDirectory` 执行阶段一律拒绝、`RemoveDirectoryBase` 只写墓碑）；目录创建走幂等事务（已存在视为成功）；类型冲突把该路径及全部后代标 Unknown。
> 数字：本地门禁 Build 0 warning / 0 error；Test 321 项（314 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项；新增 26 项（295 → 321）。
> 坑/未做：目录删除段用磁盘段文件 + 栈改写成后序，内存不随目录数线性增长；不得宣称目录删除、目录删除崩溃恢复、端到端目录树、真实 NAS 验收。
### 16.6 收口状态与遗留项
> 结论：本地提交 `eadacec`（T1.4-1）、`5d7dd67`（-2）、`5d0b8b2`（-3）、`8b8ebc4`（-4）、`bfdaa68`（-5）、`84d6378`（注释），未推送。
> 数字：Build 0 warning / 0 error；Test 321 项（314 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项；新增 26 项（295 → 321）。
> 坑/未做：Format Verify 差异来自本地 SDK 8.0.406 对 3 个未改动历史文件（`EndpointDescriptor.cs` / `PathValidator.cs` / `CommitPrototype.cs`）的排版，为避免把 CI 翻红故不动它们。
## 17. 2026-12-12：T1.5 回收区与版本区（含空目录回收）
> 结论：回收区命名空间 `<yyyyMMdd>/<OperationId>/<原名>` 落在任务数据目录（F15：与同步 root 任一方向重叠即拒绝运行）；文件删除固定「入回收区 → `OperationRecycled` → 确认正式路径消失 → `OperationCompleted` → `TombstoneRecorded` → 推基线」；目录只允许仅空目录移入回收区（缺 `EmptyDirectoryRecycle` 直接拒绝，禁止用递归删除降级）；删除熔断双阈值（`MaxDeleteItems` 1000 + `MaxDeleteRatio` 0.3，比例下限 `MinDeleteItemsForRatio` 10）。
> 数字：Test 368 项（361 通过 / 7 SMB 跳过 / 0 失败）；Architecture Gate 23 项；新增 47 项（321 → 368）；分支 `wip/t1-5-recycle` 未推送。
> 坑/未做：删除执行序（文件先、目录后序）不是路径序，而基线合并要求严格递增 → Executor 先把变更送有界外部排序再合并；回收清理两遍流式、仍被在途操作引用的条目不删；未做 T1.6 恢复器、版本区多代保留、回收区界面。
## 18. 2026-12-12：T1.6 启动恢复器（Recovery）
> 结论：`RecoveryJournalIndex`（按记录块重建未完成操作，内存只与未完成操作数相关）+ `RecoveryEvidenceCollector` + 纯函数 `RecoveryDecider`（规范 §5 七行）+ `StartupRecovery` 编排；行 2 用产品自己的 `CommitProtocol` 重放（内部必然先「旧目标移入回收区」，旧版本不会被静默覆盖）。
> 数字：Test 394 项（387 通过 / 7 SMB 跳过 / 0 失败）；新增 26 项（368 → 394）。
> 坑/未做：崩溃注入用「标记文件 + 父进程强杀」，不用 `Environment.FailFast`（交互式 Windows 会弹对话框卡死）；恢复必须可重复执行（第二遍零动作、零写入）；恢复器尚未接入 Host 启动流程（T1.13）。
## 19. 2026-12-13：T1.7 孤儿临时文件清理与隔离区
> 结论：五个条件必须同时成立才删（文件名可解析 / 无有效操作引用 / 无有效租约或句柄 / 归属可证 / 可证孤儿），「无法判断」一律按不满足处理；归属存疑移入 `<state>/quarantine/`，附 `.quarantine-meta.json` 与 `TemporaryFileQuarantined` 审计记录；启动顺序固定「恢复 → 清理 → 监控/新计划」。
> 数字：Test 409 项（402 通过 / 7 SMB 跳过 / 0 失败）；新增 15 项（394 → 409）。
> 坑/未做：多客户端模式必须传租约提供方，否则可能删掉别的实例正在用的临时文件；隔离区文件永不自动删除；清理尚未接 Host（T1.13）。
## 20. 2026-12-13：T1.8 扫描 checkpoint 续扫 + T1.9 本地端到端
> 结论：checkpoint 三层复用（已完成前缀里子树走完的 / 旧索引里整棵子树严格早于归并边界的 / 未完成链与失败目录一律重走）；`ScanStreamMerge` + `ScanIndexSegmentMerger` 严格有序合并，索引格式 v2（v1 可读、更高版本拒绝）。
> 数字：Test 457 项（450 通过 / 7 SMB 跳过 / 0 失败）；T1.9 交付 11 个集成用例（预览零写 → 执行 → 基线 → 二次零差异）。
> 坑/未做：排序段文件泄漏（`DirectoryChildSorter` 落在局部变量无人 Dispose）→ 挂到 `Frame.Sorter` 由 `Frame.DisposeAsync` 统一收尾；checkpoint 同源校验用等号过严 → 改「严格早于归并边界」；一条用例手写期望 46 而该树实际 51 条。
## 21. 2026-12-13：T1.10 端到端随机模型（性质 1–6）
> 结论：真实 NTFS 双目录 + 真实端点，随机 A/B 操作与三类故障（扫描中断 / 写失败 / 断电），六条性质断言口径：不静默不一致、冲突两份可寻（用户后来改掉的除外）、扫描中断不丢文件、只在完全收敛时断言幂等、断电后要么收敛要么 `RecoveryBlockedException`、用户没删的内容必须仍能在某处找到。
> 数字：Test 466 项（459 通过 / 7 SMB 跳过 / 0 失败）；40 种子连续两轮全绿；默认种子 1..4（CI 约 15 秒）。
> 坑/未做：KeepBoth 副本命名无代数位导致同路径第二次冲突永远失败 → `ConflictFileName(name, side, ordinal)` 落点被占按 2、3、4… 递增，上限 64，绝不覆盖；未覆盖 SMB/NAS、目录级 KeepBoth、租约竞争。
### 21.3 收口状态
> 结论：六条性质在随机操作序列下成立，三类故障都能被安全承接、不产生静默不一致。
> 数字：Build 0 warning / 0 error；Test 466 项（459 通过 / 7 SMB 跳过 / 0 失败）；随机模型 40 种子连续两轮全绿。
> 坑/未做：永久失败的目录删除项每轮重复出现在计划里（能看到但反复重试）→ 遗留债转 §22。
## 22. 2026-12-13：T1.11 故障注入矩阵 F01–F16（本地部分）
> 结论：产出 `docs/故障注入矩阵.md`（一行一场景：注入点 / 用例全名 / 通过标准 / 结论 / 归属阶段）；三类注入全在测试侧（跨进程强杀、端点装饰器、文件系统事实注入），`src/**` 无任何测试专用钩子；F01 用字节级 `ProgressTripStream` 精确停在复制 P%；永久失败台账落独立 `failures.json`（不写 journal，否则恢复器会把 `OperationFailed` 当未完成操作反复接管），连续 3 次后降级为需人工处理、人工清账可恢复。
> 数字：Test 485 项（478 通过 / 7 SMB 跳过 / 0 失败）；F14 实测 1 千文件 +209 KB / 1 万 −123 KB / 10 万 +120 KB；随机模型 40 种子连续两轮全绿。
> 坑/未做：复制循环一次写 128 KiB，按「写完一个缓冲就停」实现实际已复制 6.25% → 必须精确到字节；测「扫描前后 GC 总内存差」时差值可能是负数（回收多于分配），报告必须说明；F04（NAS 侧）/ F05 / F10 / F13 / F16 归阶段 2/3，未用本地假端点冒充。
## 23. 2026-12-13：.NET 8 → .NET 11 迁移（Phase A–D）
> 结论：`global.json` 钉 SDK 11.0.101（`rollForward=latestFeature`）、TFM 单点落 `Directory.Build.props` 改 `net11.0`、`System.IO.Hashing` 升 11.0.1；跨版本夹具 `tests/FileSync.Tests/Fixtures/net8-state/`（47 KB，.NET 8 真实写出的字节）由 `CrossVersionStateTests` 4 项守存储格式向后兼容。
> 数字：Test 489 项 = 482 通过 / 7 SMB 跳过 / 0 失败（485 + 新增 4）；10 万条目扫描 WorkingSet 峰值 net8 83.7 / 84.3 / 86.1 MB vs net11 84.1 / 83.3 / 82.6 MB；随机模型 40 种子全绿（63 s）。
> 坑/未做：`-p:TargetFramework=net8.0` 不往 `ProjectReference` 传（NETSDK1005）→ 用 `git worktree add --detach` 造 net8 对照；`ScanIndexReader.IsVerified` 要读完才成立；TFM 未改 `net11.0-windows`、`DllImport` 未改 `LibraryImport`、发布形态未定、.NET 11 支持期未做产品决策。
## 24. 2026-12-13：T1.12 低内存验收（1 万文件单规模）+ 池化复核与真 bug 修复
> 结论：抓到一个真 bug —— `IncrementalHash` 池化在取消/IO 失败时把未复位的脏哈希器放回池（摘要 = 上一个文件半截 + 这个文件，会静默触发多余复制）→ 加 `reusable` 标志、只有走完 `GetHashAndReset` 才回池、异常路径直接 Dispose，`ConcurrentBag` 换带锁 `Stack`（上限 4）；端点 `bufferSize = 1` 实测无收益且语义误导 → 改命名常量 `NoInternalBufferSize = 0`。
> 数字：Test 501 项 = 494 通过 / 7 SMB 跳过 / 0 失败（497 + 4 项 `ContentDigestTests`）；随机模型 40 种子连续两轮全绿。
> 坑/未做：`.NET 11 的 FileStream 不按 bufferSize 预分配数组`（50 个 128 KB 档实例每次构造只分配约 310 字节）；「`bufferSize=1` 异步读慢 4 倍」是首次 JIT 的假象，热身 2 次 + 计时 5 次取中位后无差异。
### 24.3 本轮 1 万文件实测（唯一口径，只跑这一轮）
> 结论：`memory-acceptance --files 10000 --dirs 100 --deep-depth 100 --large-files 2`；相对池化前基线 `work-scan-10k`，GC 累计分配 −76%～−97%、GC 累计暂停 −95%～−98%、GC 次数 424 → 7，但 Working Set / Private Bytes 反升 3～8 MB（分配少了 → 回收次数少 → 两次回收间垃圾堆积更多）——省下来的是 CPU，交出去的是常驻内存。
> 数字：scan 56.3 MB / 25.6 MB / 1.1 MB、sync 69.4 MB / 35.0 MB / 1.3 MB、steady 70.3 MB / 36.4 MB / 1.9 MB（Working Set / Private Bytes / 存活托管堆）；引擎自身数据结构只占约 2 MB。
> 坑/未做：按 Working Set 判**不达标**、按 Private Bytes 判**达标** → 口径待拍板，本轮不宣布达标；只有 1 万一个规模点、Nonpaged Pool 未采集、稳态只跑 8.84 秒。
### 24.8 T1.12 的判定口径与签署（2026-12-13）
> 结论：产品负责人签署接受差距 —— 判据 = Working Set 峰值（Private Bytes 并列报告不作判据），「引擎稳态」= 不含 UI 的引擎进程（UI 的 4–7 MB 另计）；T1.12 按「完成 + 差距已接受」收口，不作为遗留债继续追。
> 数字：sync 69.4 MB（目标 < 50，超 19.4 MB）、steady 70.3 MB（目标 < 40，超 30.3 MB）；GC 已提交 19.7 MB 是最大且最可控的一块。
> 坑/未做：后续写内存数字一律同时给 Working Set 与 Private Bytes 并标明判据；继续池化不再降 WS（分配降 96.8%、WS 反涨 7.9 MB），下一步该压 gen0 预算而不是继续池化。
## 25. 2026-12-13：T1.13（Host CLI 完整化）实施计划 —— **待监督者确认后再动手**
> 结论：只出计划不动代码 —— `SyncTask` 直接持有两个端点实例、不可序列化，所以必须先补可序列化的任务定义 + 任务仓库；引擎侧能力（预览、恢复、F15 校验、能力探测）已齐，不改引擎。
> 坑/未做：退出码语义属对外契约需拍板（建议 0/2/3/4/5/6）；排除规则是「只校验」还是「真过滤」需拍板；`--json` 是否允许易变字段需分离稳定/诊断两段；UI 的退出码 8 不要和 CLI 混用。
### 25.2 计划改动清单
> 结论：新增 `TaskDefinition` / `TaskStore` / `CliOptions` / `ExitCodes` / `JsonOutput` / `EndpointFactory` 与 `Commands/*`（`TaskCommands` / `SyncCommand` / `StatusCommand` / `RecoverCommand`），全部落 `src/FileSync.Host/`。
> 坑/未做：明确不改 `src/FileSync.Engine/**`、`src/FileSync.Storage/**`、`src/FileSync.Platform.Windows/**`。
## 26. 2026-12-13：T1.13 Host CLI 完整化
> 结论：补齐 `task add/list/remove`、`sync --preview/--run`、`status`、`recover`、`doctor`；`status` 只读状态、不探测端点（NAS 掉线时仍可用）；新增文件全在 `src/FileSync.Host/`，引擎与存储层一行没改。
> 数字：Test 522 项 = 515 通过 / 7 SMB 跳过 / 0 失败（+21 项 `HostCliTests`）；随机模型 40 种子全绿；Architecture Gate 全通过。
> 坑/未做：`--exclude` 直接返回退出码 2 —— 静默存下一条不生效的 exclude 是数据事故级；实施中发现清理器把枚举失败当致命错误（→ §27）。
### 26.2 退出码表（对外契约）
> 结论：0 成功 / 2 用法错误（含「传了尚未实现的输入」）/ 3 配置校验失败（任务不存在、root 重叠、F15）/ 4 同步执行失败（有失败项或扫描不完整）/ 5 需人工处理（恢复未收敛、删除熔断、失败项降级）/ 6 端点或环境不可用。
> 坑/未做：落点 = `ExitCodes.cs` 常量 + XML 注释 + `help` 表格 + WORKLOG 本表；`docs/` 只读，未改规范正文。
### 26.6 门禁数字
> 结论：退出码 0/2/3/5/6 都是端到端跑出来的，4 由纯函数 `SyncExitPolicy` 的组合断言覆盖（真实造「扫描不完整」现场代价大且脆弱）。
> 数字：Build 0 warning / 0 error；Test 522 项 = 515 通过 / 7 SMB 跳过 / 0 失败；随机模型 40 种子全绿。
## 27. 2026-12-13：引擎健壮性缺陷 —— 清理器把「枚举失败」当致命错误（缺陷修复，非新任务）
> 结论：与扫描器对齐 —— 根目录枚举失败原样抛出（= 端点不可用），子目录失败只放弃该子树并记账；报告新增 `UnreadableDirectoryCount` / `UnreadableDirectories`（有界 256 条）/ `IsScanComplete`，看不见的子树一律不动。
> 数字：Test 527 项 = 520 通过 / 7 SMB 跳过 / 0 失败（522 + 5）；先红后绿证据：把 `TemporaryFileCleaner.cs` 暂存回旧版后 2 条用例都红。
> 坑/未做：C# 不允许在带 catch 的 try 里 `yield`（CS1631）→ 显式持有枚举器，只圈住 `GetAsyncEnumerator` / `MoveNextAsync`；根目录失败不能用 `throw ex`（丢栈），要 `ExceptionDispatchInfo.Capture(ex).Throw()`。
## 28. 2026-12-13：G1 收口 —— 数据安全不变量（测试策略 §5 六条）的自动化核对
> 结论：逐条读用例体核对「真的断言了这条」，唯一缺口（源端内容未被意外修改只有间接覆盖）补了一条真 NTFS 端到端用例；补完后六条全部有自动化核对，G1 门禁通过。
> 数字：Test 527 项 = 520 通过 / 7 SMB 跳过 / 0 失败；Architecture Gate 全通过。
> 坑/未做：名字最像的 `ExecuteCopy_RejectsSourceWhoseContentChangedAfterPlanning` 验的是拒绝条件、不是「源端未被写坏」，不能拿来充数。
## 29. 2026-12-13：T2.1 端点能力 → 行为判定表（阶段 2 开工）
> 结论：`CapabilityPolicy` 三档（Allowed / Degraded / Refused）把散落在调用点的 `HasFlag` 收成单一判定表，能力全无时等于「最保守的实机」；`doctor --probe` 打印整张表（文本 + `--json`）。
> 数字：Test 543 项 = 536 通过 / 7 SMB 跳过 / 0 失败（527 + 16）；本机实测 ClaimDurability / IncrementalScan / TrustChangeNotifications / TrustFileIdentityAcrossRestart 均 Degraded。
> 坑/未做：`MoveAsync` 仍自己读 `AtomicReplace`（原语层选择调不调 ReplaceFile，不是策略决策），故意不接策略层。
### 29.5 门禁
> 结论：13 项 `CapabilityPolicyTests` + 3 项 `doctor` 用例，新类型落在 Abstractions 未引入反向依赖。
> 数字：Build 0 warning / 0 error；Test 543 项 = 536 通过 / 7 SMB 跳过 / 0 失败；Architecture Gate 全通过。
> 坑/未做：新文件是 LF 被格式门禁抓到并转成 CRLF —— 写文件后要统一行尾。
## 30. 2026-12-13：T2.3 第一刀 —— 退避策略与端点可用性状态机（纯逻辑，尚未接入引擎）
> 结论：`RetryBackoff`（指数 + 封顶 + 抖动 + 预算，`IsRetryable` 成为单一事实来源）+ `EndpointAvailabilityTracker` 三态 `Healthy / Degraded / Unavailable`（只有 Healthy 才 `DestructiveAllowed`）；恢复必须实际读写确认，`TryConfirmRecovery(actualIoPerformed: false)` 一律拒绝。
> 数字：Test 573 项 = 566 通过 / 7 SMB 跳过 / 0 失败（+30 项 `RetryBackoffTests`）；预算按实验五实测（58 次 / 29.5 s）给到 60 s，累计等待 0.25 / 0.5 / 1 / 2 / 4 / 8 / 8 … 秒。
> 坑/未做：本刀不改任何现有行为 —— 引擎还没消费状态机、没有调度器、没有恢复后补偿对账（→ §31/§32）；长期断线要加大 `MaxElapsed` 而不是缩短间隔。
## 31. 2026-12-13：T2.3 第二刀 —— 把可用性接进引擎（外层退避重试 + 零破坏性保证）
> 结论：`RunAsync` 拆成外层可用性重试循环 + 内层一次完整编排；可用性丢失整轮作废 → 退避 → 重跑，路径局部错误（AccessDenied / NotFound / Locked / InvalidName）不重试，预算用尽直接抛原始端点异常（退出码 6，不做任何删除）。
> 数字：Test 577 项 = 570 通过 / 7 SMB 跳过 / 0 失败（573 + 4）；套件耗时回到 15 s。
> 坑/未做：加重试后 e2e 从 5 s 涨到 67 s（旧用例真睡完 60 s 预算）→ `TaskWorkspace.BuildEngineOptions` 增加 `retry` 参数、该用例显式 `MaxAttempts = 1`；跨轮证据仍未落盘（→ §32）。
## 32. 2026-12-13：T2.3 收口 —— 恢复后补偿对账（跨轮证据 + 强制全量 + 再下一轮才恢复删除）
> 结论：新增 `AvailabilityLost` / `AvailabilityRecovered`（不带 OperationId，恢复器按非操作记录跳过）；口径 B —— 健康轮自己仍禁删、再下一轮才恢复删除权限；`SyncRunResult` 暴露 `DestructiveAllowed` / `ForcedFullScan` / `CompensationPending` / `CompensationCleared`。
> 数字：Test 579 项 = 572 通过 / 7 SMB 跳过 / 0 失败（577 + 2）；T2.3 三项全部落地，只剩真机标定。
> 坑/未做：只把 `baseStore` 置空并不能阻止删除 —— 真正的门禁是 `Reconciler.CanDelete` + Planner 删除确认，必须另加 `SuppressDeletions` 并列入 `AttentionPaths`（不许静默丢弃）。
### 32.5 已知债务
> 结论：每轮起始重放整本 journal 找标记，与恢复器同量级，不引入新的数量级。
> 坑/未做：journal 压缩/快照落地后这里要改成读快照。
## 33. 2026-12-13：逐侧删除策略 —— 修掉「`--no-recycle` 存了不用」，permanent 变成显式且可审计
> 结论：`--no-recycle` 是「没实现但静默接受」的真 bug → 废弃（退出码 2），改 `--recycle-a/-b recycle|permanent`；permanent 必须显式 `--i-accept-unrecoverable-deletes`（否则退出码 3）；`PermanentDeleteRecorded` 审计在真正删除**之前**写入，报告单独点名 `PermanentDeleteCount`。
> 数字：Test 589 项 = 582 通过 / 7 SMB 跳过 / 0 失败（+10）；真 NAS `perm-demo` 实测删除 1 项永久删除、journal 30 处记录含审计。
> 坑/未做：`SyncAction.DeletePermanent` 早在枚举里但 `BuildItem` 的 `switch` 漏 case → 「计划 0 项，什么都不报」；两道删除门禁（计划层 `IsDeleteAction` + 熔断计数）必须一起覆盖新动作，否则 permanent 能绕过补偿对账。
## 34. 2026-12-13：真实 NAS 接入 —— 能力矩阵、7 个 SMB 用例首跑，并抓到一个数据破坏 bug
> 结论：真机（`\\192.168.1.101\filesync`）能力矩阵：原子替换不支持（Win32 87）、`CREATE_NEW` 支持、同目录改名 + 文件 ID 稳定支持、仅空目录回收支持、文件锁支持、原生长路径必须 `\\?\UNC\`、大小写不敏感、无 USN；7 个长期跳过的 SMB 集成用例首次真机全绿。
> 数字：Test 592 项 = 585 通过 / 7 SMB 跳过 / 0 失败（+3 空侧保护 e2e）。
> 坑/未做：`recycle` 模式下 NAS 侧删除的回收副本落在本地盘 = 跨卷「复制 + 删除」（非原子），需要端点级数据目录（→ §35），`permanent` 模式无此问题。
### 34.2 抓到数据破坏 bug：远端「完整但为空」= 用户删光了？
> 结论：NAS 上把同步目录改名后，枚举「成功返回空」→ 判定「B 侧删光了」→ 引擎把本地两个文件删了；新增「一侧完整但为空」保护：远端（`SmbUnc`）完整却 0 条目而另一侧有内容时整轮拒绝（退出码 5，`EmptySideGuardException`），`--confirm-empty-side` 才放行。
> 坑/未做：只保护远端（本地卷看不见数据时枚举会失败、不会伪装成空目录）；第一版不分远端/本地时 3 条既有 e2e 当场变红，正好证明这条边界存在。
### 34.3 断联模拟：方案 A 实测无效（如实记录）
> 结论：「客户端侧断会话」测不出端点不可达 —— `net use /delete` 报 2250（凭据管理器模式没有映射会话），凭据缓存让重定向器 0.07 s 内重连。
> 数字：配置指向不存在共享 → 退出码 6、零删除、2.1 s 快速失败；远端目录被改名 → 退出码 5、零删除。
> 坑/未做：真实断线（53/59）下的退避与恢复窗口仍未证明，需一次管理员会话（出站阻断 445）或物理断开。
## 35. 2026-12-13：端点级数据目录 —— 让回收区与它服务的 root 同卷
> 结论：新增 `--state-root-a/-b`（为空回落到任务数据目录），该侧走回收区时必须与同步 root 同卷（跨卷退出码 3 并给出「放到同一共享 / 改成 permanent」两条出路）；`VolumeIdentity` 判同卷（UNC 按 `\\server\share`、本地按卷根、UNC 与本地一律不同卷）。
> 数字：Test 609 项 = 602 通过 / 7 SMB 跳过 / 0 失败（+16：`VolumeIdentityTests` 10 + `PerEndpointStateRootTests` 3 + `HostCliTests` 3）。
> 坑/未做：真 NAS 验证回收副本落在 NAS 侧 `.filesync-state\recycle\…`、本地回收区为空；数据目录只在真正跑任务时创建（`task add` 不写用户目录）。
### 35.2 做法
> 结论：配置期硬校验（该侧数据目录不得与同步 root 重叠 = F15；走回收区必须同卷；`permanent` 不要求同卷）。
> 坑/未做：判错方向的代价不对称（多要一次配置 vs 非原子删除），所以同卷口径取保守。
### 35.5 观察到的偶发失败（已记录，未改断言）
> 结论：`Checkpoint_Size_Is_Bounded_And_Sublinear_In_Directory_Count` 偶发红，没有放宽断言，先记成待查项。
> 数字：40 轮复跑（20 轮空载 + 20 轮 CPU 压测）全绿，但字节数每轮都在变（small 2270–4949、large 2270–5887、比值 0.61–1.76）。
> 坑/未做：插桩抓到真因是 checkpoint 的 `File.Move(temp, path, overwrite: true)` 撞瞬时文件锁（Win32 5）→ 扫描在随机位置提前退出、留下半截 checkpoint；加 20 次 × 20 ms 重试后字节数完全确定（4949 / 9155，比值 1.85）——暴露的是产品健壮性缺陷，本轮只诊断不实施。
## 36. 2026-12-13 夜：T2.2 SMB 实机集成的三条语义（不可写诊断 / 映射盘等价 / 退出码矩阵）
> 结论：`EndpointDiagnostics` 按 `WindowsErrorClassifier` 给中文原因 + 原始 Win32 码（5 / 53·59·64·67 / 2·3 / 50·267），端点层失败一律退出码 6；探测层不再 `Directory.CreateDirectory` 替用户建目录（旧行为 = 路径写错却在 NAS 上建目录、文件复制进去、退出码 0）；`WindowsPathIdentity` 让映射盘 ≡ UNC（`WNetGetConnection`），修回「映射盘绕过的空侧保护」。
> 数字：Test 635 项 = 623 通过 / 12 SMB 跳过 / 0 失败（+26）；真机条件 635/635 通过 / 0 跳过；随机模型 40/40；监督者独立复测 `nosuchshare` → 6 + 67、`nosuchhost.invalid` → 6 + 53、缺失子目录 → 6 + 3 且目录没被建出来。
> 坑/未做：`DriveInfo.Name` 带尾斜杠而盘符根是 `"Z:"`（映射盘永远判不出）、`WNetGetConnection` 只认 `"Z:"`（带尾斜杠返 1200）、`WNetGetUniversalName` 返 124；PowerShell 5.1 按 ANSI 读无 BOM 脚本会把中文引号吃掉；这台 Samba 共享 `icacls` 改成功但完全无效。
## 37. 2026-12-14：Card D —— 状态文件原子替换的瞬时锁健壮性
> 结论：新增 `FileSync.Storage.AtomicFileReplace` —— 只对瞬时故障（`UnauthorizedAccessException`、带 Win32 5/32/33 的 `IOException`）有界重试，6 次 / 10-20-40-80-160 ms / 总 310 ms（≤ 400 ms 预算），耗尽抛有类型的 `AtomicFileReplaceException`；替换点共 11 处，端点层与能力探测的两处不动。
> 数字：Test 647 项 = 635 通过 / 12 SMB 跳过 / 0 失败（+12）；真机条件 647/647 / 0 跳过；那条 flake 用例连跑 20 轮全绿、字节数确定（4948~4949 / 9154~9155，比值 1.8497~1.8502，旧实现是 2270~5887 / 0.61~1.76 的噪声）。
> 坑/未做：`AtomicReplace`（端点原语）与 `AtomicFileReplace`（发布助手）不能混名；第一版误覆盖既有 `AtomicReplaceTests.cs` 冲掉 5 条用例；那 25 秒不是重试花的，是 2500 次持久化 checkpoint 写（每目录一次，`Flush(flushToDisk)` 约 10 ms）。
### 37.2 做法
> 结论：只给内部状态文件用 —— 端点与用户数据的替换语义由端点能力决定（SMB 上原子替换不可用 → Win32 87 → 降级提交协议），在那里重试等于把能力结论糊成瞬时错误。
> 数字：最多 6 次尝试，退避 10 / 20 / 40 / 80 / 160 ms，总等待 310 ms（≤ 400 ms 预算）。
## 38. 2026-12-14：Card E —— T2.6 第一刀：周期对账的「何时该审计」骨架
> 结论：`AuditSchedule.Decide` 纯逻辑（无 IO、无定时器、不读时钟）四条触发：从未审计 / 时钟回拨 / 轮数超限 / 满间隔；状态落 journal（`FullAuditPerformed` / `AuditDeferred`，不带 OperationId）；到期即走与补偿对账同一条通路（`ResumeEnabled = false` 强制全量）。
> 数字：Test 666 项 = 654 通过 / 12 SMB 跳过 / 0 失败（+19：纯逻辑 12 + 引擎级 7）。
> 坑/未做：`AuditScheduleOptions.Audit` 默认 null（不启用）—— 这一刀只交判定骨架；「间隔」与「最小间隔」语义容易写反；`MaxRunsBetweenAudits = 2` 的到期轮是第 3 轮；`null` 不能当默认值传（会写出永远绿的假用例）。
### 38.6 真机条件的补跑结果（监督者 t34 补记）
> 结论：没跑成，原因是 NAS 真的离线（`ping 192.168.1.101` 100% 丢包、共享不可达），与代码无关；本轮改动只在引擎层（判定 + journal 记录 + 结果字段），不碰端点与 SMB 路径。
> 数字：监督者补跑 build / test / format 全过：666 项 = 654 通过 / 12 跳过 / 0 失败；40 种子 40/40；变异「轮数超限」`>=` 改 `>` → 3 条变红。
> 坑/未做：这套代码最近一次真机全绿证据是 Card D 的 647/647、0 跳过；NAS 恢复后需补跑 `FILESYNC_PROBE_SMB_ROOT` 期望 666/666。
## 39. 2026-12-14：Card F —— 周期对账结论变成用户看得见的东西（+ 清 D2 弱口令）
> 结论：`sync --json` 增 `result.audit = { due, forced }`、`status` 增 `lastAuditUtc` / `runsSinceLastAudit`（只读 journal，不存在时返回 null 且不创建）；CLI 增 `sync --audit-interval`（只给 `--audit-max-runs` 是用法错误）；清 D2 —— `SmbFaultCommand` 去掉内置口令 `probe-pass-123`，改 `--smb-password` / `FILESYNC_SMB_PASSWORD`。
> 数字：Test 673 项 = 661 通过 / 12 SMB 跳过 / 0 失败（+7）；三个非法时长（`garbage` / `0h` / `24x`）→ 退出码 2。
> 坑/未做：执行者 t37 被服务端 529 挡住（0 次工具调用），由监督者 t34 直接实现；真机条件未跑（NAS 自 06:5x 起离线）。
## 40. 2026-12-14：Card H —— T2.6 第二刀：周期对账落地到 Host（配置持久化 / 可复核报告 / status 下次到期）
> 结论：`TaskDefinition` 增 `AuditIntervalTicks` / `AuditMaxRuns` / `AuditIntervalText`（Ticks 与 Text 都存，避免静默失效或回显成裸数字）；优先级 = 命令行显式 > 任务定义 > 不启用（`source` / `overridden` 可观测，命令行绝不改写任务定义）；到期那一轮写 `<stateRoot>/reports/audit-<UTC>.md`；`status` 报 `nextDueUtc` 且一律走 `AuditSchedule.Decide`。
> 数字：Test 695 项 = 683 通过 / 12 跳过 / 0 失败（+22：`HostCliTests` 14 + `AuditReportTests` 8）。
> 坑/未做：「没 journal」不等于「没启用」（配了 24h 但没跑过的任务最该看到「下次会强制全量」）；`--audit-max-runs 1` 的节奏是第 1/3/5 轮到期；同秒撞名会静默丢一份报告 → `PickAvailablePath` 递增后缀（上限 64）；`FormatDuration` 单位顺序反了会把 `24h` 回显成 `1d`。
## 41. 2026-12-14：Card G 第一刀 —— journal 压缩（重放证据不减，体积从 220 KB 降到 0.2 KB）
> 结论：`JournalCompactor` 两遍流式，只保留 `JournalCompacted` 头 + 标记类记录的**最后一条** + 未收敛操作的全部记录 + `NeverDrop` 集合，未知记录类型一律保留；序号从 1 重编号（`JournalStateStore.CompactAsync` 必须先丢掉旧 writer）；中间损坏的 journal 拒绝压缩。
> 数字：50 个 500 B 文件：450 条 / 219.9 KB → 1 条 / 0.2 KB，随后 `sync --run` 计划 0 项、基线未推进；Test 703 项 = 691 通过 / 12 跳过 / 0 失败（+8）。
> 坑/未做：2000 个 2 KB 文件 = 9.1 MB journal（≈4.5 KB/文件），全仓 7 处 `ReplayAsync(0)`，一轮同步要整本读 3–5 遍。
### 41.2 抓到的两个坑
> 结论：只认 `OperationCompleted` 会让压缩永远不生效 —— 实测每个操作最后一条是 `OperationBaselineUpdated`（`Completed` 在它之前），单测手造的记录顺序是 Completed 在最后，所以单测全绿而真实 50 文件 journal 一条都压不掉；对策是单测载荷顺序必须与真实写入顺序一致。
> 坑/未做：`JournalWriter` 自己开着 journal（`FileShare.Read`）→ 直接原子替换必撞 Win32 5（6 次重试 357 ms 耗尽），必须先 Dispose writer 再压缩。
### 41.6 明确没做
> 结论：不做自动阈值触发（> 200 MB 之类，要先在大规模数据上标定）、不做快照文件（要改全部 7 个消费者的读取路径）、不压缩分端点 state root 下的多份 journal（CLI 只处理默认那份）。
## 42. 2026-12-14：Card I —— T2.4 第一刀：`ILeaseProvider` 的文件实现（本地互斥，真机未验收）
> 结论：`FileLeaseProvider` —— `FileMode.CreateNew` 抢占；过期接管拆成「先 `File.Move` 把旧文件抢走（同一源文件只能成功一次 = 比较并交换近似）→ 校验内容 → `CreateNew` 写新租约」，配 4 次有界重试（只对并发竞争类失败重试）；过期判定带 5 分钟时钟容差，时钟全部注入。
> 数字：Test 729 项 = 717 通过 / 12 跳过 / 0 失败（+26）；并发用例连跑 10 次全绿、无中止。
> 坑/未做：二次确认 + 覆盖替换会让 4 个竞争者全赢（`Task.WhenAll` 下 `ValueTask` 同步 IO 被同一线程串行执行 → 假绿）；并发 rename 抛的是 `UnauthorizedAccessException` 不是 `IOException`；`Barrier` 会让参与者异常后其余线程永远等下去（测试进程「跑了 9/26 项就中止」）。
### 42.1 做法
> 结论：落点 `src/FileSync.Storage/Leases/FileLeaseProvider.cs`，构造收 `<stateRoot>/lease.json` 完整路径（不自己拼 stateRoot），相对路径直接拒绝；Renew/Release 严格比对 LeaseId（不匹配不改不删），Query 读不懂抛 `InvalidDataException`，Acquire/Renew/Release 读不懂则不接管、不改写、不删除。
> 坑/未做：`LeaseId` 用裸字符串序列化但不给它加契约层 `[JsonConverter]`；`ProcessInstanceId` 是静态只读字段（每进程一次），否则失活判定失去依据。
### 42.5 这个实现对「网络文件系统上 CREATE_NEW 是否原子」的依赖程度（**必须读到这一条**）
> 结论：**完全依赖，是互斥的唯一基石** —— 互斥只有一条腿 `FileMode.CreateNew`（外加接管路径假设 `File.Move` 对同一源只能成功一次）；刻意不降级成「删除再写」（会制造「租约文件不存在」的瞬间，两个客户端都可能拿到）。
> 坑/未做：可信范围目前只有本机 NTFS（SMB 上 rename 原子性同样未经本项目验证）；接进引擎前必须在真实 NAS 上验「N 个客户端恰好一个成功」，否则按规范强制单客户端并在 UI 明确告知。
## 45. 2026-12-14：Card L —— 用户文档（T5.5 首刀）：`使用手册` + `已知限制`
> 结论：新增 `docs/使用手册.md`（doctor → task add → sync → status → recover → journal --compact + 退出码表 + 常见失败对策）与 `docs/已知限制.md`（只写确实没做/没验的，每条给取证位置），只写新文件、不改既有文档。
> 数字：干净 worktree 门禁 729 项 = 717 通过 / 12 SMB 跳过 / 0 失败；两个新文件 497 / 257 行、CRLF 行数 == 总行数。
> 坑/未做：主树被并行卡污染（3 条红全落在别人正在写的 `journal --side` / `status.journals` 上）→ 门禁必须在 `git worktree` 干净树里测，只衡量本卡。
### 45.3 写文档时**核实到的、与任务卡措辞不一致**的地方（重要）
> 结论：任务卡把逐侧删除策略写成 `--delete-mode-a/-b`，仓库实际是 `--recycle-a/-b`（实测 `--delete-mode-a` 直接退出码 2），文档按代码实际行为写并显式点明「不是 `--delete-mode-a`」。
> 数字：实测退出码 —— `--recycle-a permanent` 无 ack 3、`--state-root-a` 落在 root 内 3、回收区跨卷 3、`--exclude` / `--no-recycle` / 单向方向 / 只给 `--audit-max-runs` 2、`--preview --run` 同给 2、未跑过任务 `journal --compact` 3、正常 preview/run/status/recover/remove 0。
### 45.4 「核实不到」或「核到与预期不同」而未写成"已实现"的条目
> 结论：12 条如实写成未实现 —— 无 `--delete-mode`、无后台定时器、租约未接引擎（`grep` 零命中）、`reports/` 保留策略当时未提交、`DeleteFuseConfirmed` 无任何命令行入口、USN 无取证、无真实断联标定、无回收区恢复命令（只能手工移回）、`PermanentFailureLedger.ClearAndSave` 在 Host 无调用、仓库无凭据管理、`net8-state` 夹具必须保留、回收区阈值（10 GB / 30 天 / 1000 条）不可调。
## 43. 2026-12-14：Card J —— journal 压缩第二刀（阈值跳过 + 分端点 journal + status 三份字节）
> 结论：`journal --if-larger-than <size>` 只是使用者给的**跳过条件**（低于阈值连 `JournalStateStore` 都不创建，仍不自动触发）；`--side a|b` 压该侧 `<state-root-{side}>/journal/state.log`，未配 state root → 退出码 3 且明说「不会退回去压默认那份」；`status` 新增 `journals: { default, a, b }` 且旧 `journalBytes` 一字不改保留。
> 数字：Test 745 项 = 733 通过 / 12 跳过 / 0 失败（+16）。
> 坑/未做：`journals.a` 用 `0` 还是 `null` 处置完全不同（「没配」vs「配了但没 journal」）；`--json` 模式下失败信息在 stdout 信封（`error.message`）不在 stderr；`--if-larger-than 64` 是合法纯字节数。
## 44. 2026-12-14：Card K —— 审计报告保留策略（`reports/` 双阈值清理，先落记录再删）
> 结论：`RetentionOptions` 双阈值任一满足即清（`MaxReports = 30` / `MaxAgeDays = 90`），只删名字与时间都认得出的文件（认不出计入 `Unrecognized` 不动）；`AuditReportPurged` 记录**整批先落、再删**（任一写失败则一份都不删），该记录进 `JournalCompactor.NeverDrop`；清理失败只 stderr 告警，退出码仍由同步结果决定。
> 数字：Test 752 项 = 740 通过 / 12 跳过 / 0 失败（+9）；`AuditReportTests` 15 项全绿。
> 坑/未做：「一条记录 + 一份删除」交替写会留中间态；默认 30 份靠跑 CLI 测不出来（份数/天数用例直接调 `PurgeAsync`）；`reports` 被同名文件占位时 `auditReportRetention` 是 `null`（「没有结论」）而不是 `0`（「看了，没删」）。
### 44.6 顺带观测到的一条 flake（不是本卡引入，转交 Card I 的后续）
> 结论：`FileLeaseProviderTests.并发接管过期租约_恰好一个成功` 间歇失败，失败信息是竞争者线程抛 `The file '…\lease.json' already exists.`（`FileMode.CreateNew` 的 `ERROR_FILE_EXISTS` 80 漏出方法边界）。
> 数字：本卡自测约 1/8（单跑 10 次全绿、全量 3 次红 1 次）；本卡门禁 752 / 740 / 12 / 0 是不含这条 flake 的那两次。
> 坑/未做：`src/FileSync.Storage/Leases/**` 属 Card I 所有权，本卡不改它的实现也不改它的断言（→ §46）。
## 46. 2026-12-14：Card M —— 租约「已存在」改为读错误码（消灭 47% 复现率的缺陷）+ 内存采样单次快照
> 结论：`catch (IOException) when (File.Exists(_leasePath))` 是**事后 stat**，接管路径上「异常已发生」与「stat 求值」之间文件可能已不在 → `IOException` 漏出边界；改为读 Win32 码（`LeaseFileErrors.IsAlreadyExists` 认 80/183、`IsPathNotFound` 认 2/3、`Win32Error` 认不出返回 null，两个判定认不出时一律 false = 继续上抛）；内存采样器删掉 `_process.Refresh()`、只读一次 `GetProcessMemoryInfo`（`Peak ≥ Current` 在同一结构里恒成立）。
> 数字：Test 779 项 = 767 通过 / 12 跳过 / 0 失败（+27）；变异检验：改回 `File.Exists` 版 14/20 失败（70%），码判定 0/20 失败。
> 坑/未做：既有用例只抓到 4/20、新增用例抓到 12/20；`TryAcquireAsync` 有界重试仍是 4 次、`TryReplace` 仍不区分失败原因。
### 46.6 门禁（本卡收口数字）
> 结论：净改动 2 处 catch 改判据，6 处 `File.Exists` 里只有 1 处是「判定依据」，已全部消灭（剩下 1 处是删除前的存在性检查，与竞争结论无关）。
> 数字：Build 0 warning / 0 error；Test 779 项 = 767 通过 / 12 跳过 / 0 失败（+27）；全量复跑 8 次：7 次全绿、1 次红（那次的 `[FAIL]` 全名没抓到，未定性）。
### 46.7 踩到的坑（都实际花了时间）
> 结论：`new Exception(...) { HResult = … }` 在 `IOException` 上设不上（会被换回 `COR_E_IO` 0x80131620、低 16 位 5664），伪造 Win32 码只能走 `Win32Exception`；`Win32Error` 第一版「无条件取 HResult 低 16 位」等于在认不出的地方**伪造**码 → 改成先认 `Win32Exception` 再认 FACILITY_WIN32 形状（`0x8007xxxx`）。
> 坑/未做：C# 方法名里不能有 `「」`（CS1056）；`dotnet test | grep | tail` 会吃掉 `[FAIL]` 行，要先把整段输出落日志再 grep；`Directory.CreateDirectory` 撞「父级是普通文件」抛 Win32 183，所以 `IsAlreadyExists` 只能用在 `CreateNew` 那个 catch 里。
## 47. 2026-12-14：阶段 3 第一刀 —— FSW 事件源（T3.1）+ 置脏 → 强制全量对账（T3.4）
> 结论：`ChangeHintQueue`（有界，满则 `TryEnqueue=false` + 置溢出 + 计数，出队时溢出提示优先）+ `FileSystemWatcherChangeSource`（真实 `ReadDirectoryChangesW`，溢出/失效转 `Overflow` 提示，UNC 明确拒绝并指向 T3.3）+ `DirtyFlag`（独立文件、代数 + CAS 清脏、读不出保守按脏、置脏合并保留最早原因）+ 引擎接线（脏 → `ForceFullScan`，两侧扫描都完整才清标记）。
> 数字：Test 803 项 = 791 通过 / 12 SMB 跳过 / 0 失败（+24）；变异检验 3 处各改一行共 6 条红；随机模型 40/40。
> 坑/未做：`JsonSerializer` 默认属性名大小写敏感 → 手工造标记文件读出来全是默认值、用例假绿（落盘定死 camelCase + 读时大小写不敏感）；「强制全量」= 不复用被打断那轮留下的 checkpoint，不是每轮重扫全树。
### 47.6 明确没做的事
> 结论：未做 USN 增量（T3.2，需管理员）、SMB Change Notification（T3.3）、Host 后台调度/常驻监控（→ §48）、F13 完整验收（→ §49）；监控层仍不产生删除结论（删除候选只能来自完整扫描）。
## 48. 2026-12-14：阶段 3 第二刀 —— Host `monitor` 命令（持续监控的用户可见面）
> 结论：`filesync monitor --task-id <id> [--interval 15m] [--poll-interval 1s] [--max-rounds n]`（`--interval 0` = 只在有变化时跑）；恢复未收敛 → 拒绝启动（退出码 5）；本地装 FSW 源、远端**不装**并明说「靠周期对账覆盖」。
> 数字：Test 814 项 = 802 通过 / 12 SMB 跳过 / 0 失败（+7）；随机模型 40/40。
> 坑/未做：`StopAsync` 不唤醒消费者 → 命令退不出来（测试挂死 15 分钟）；`--poll-interval 200ms` 与审计时长解析刻意是两份；「没有变化时 `--max-rounds` 永远跑不满」→ 加启动对齐轮。
### 48.2 一次监控的生命周期
> 结论：启动序列（恢复 → 清理，未收敛即退出码 5）→ 装事件源（远端不装）→ 启动对齐轮 → 循环（置脏触发一轮，否则看周期）→ 失败轮把「下一轮先做恢复」置真。
### 48.6 明确没做的事
> 结论：未做 T3.3 / T3.2 / T3.5 完整验收；监控不是服务（无开机自启、无崩溃重启、无日志轮转，→ §67）；空闲时段审计与限速未做。
## 49. 2026-12-14：阶段 3 第三刀 —— F13 验收：丢事件后仍然收敛（G3 门禁）
> 结论：四条验收 —— 队列溢出 → 置脏 → 强制全量 → 变化真被同步；事件全丢时靠**周期对账**兜住；接入/不接入监控功能等价；脏标记 CAS 收口后再次变化仍强制全量。
> 数字：Test 818 项 = 806 通过 / 12 SMB 跳过 / 0 失败（+4）；随机模型 40/40。
> 坑/未做：兜底「事件全丢」的不是监控而是周期对账，两张卡必须互相咬合；「功能等价」必须在同一个起点上比（第一版拿「已同步完的世界」比，必然不等）；覆盖 `ArtifactsPath` 必须带结尾斜杠，否则拼出 `artifactsbin\…` 造成 8 条假红。
## 50. 2026-12-14：阶段 3 第四刀 —— NAS 断开韧性（跨轮退避 + 退出码 + 修一个崩溃缺陷）
> 结论：查并修四个问题 —— `Directory.CreateDirectory` 未接异常导致 CLI 直接崩；轮与轮之间无节流（断一天 = 几千次无效 IO）；`monitor` 结束永远返回 0；不可达与「要人处理」混在一起。新增 `EndpointWaitPolicy`（跨轮退避）+ `MonitorLoop`（纯调度，轮次做什么由 `RoundRunner` 给）。
> 数字：Test 853 项 = 841 通过 / 12 SMB 跳过 / 0 失败（+35）；随机模型 40/40。
> 坑/未做：不可达 UNC 在环回地址上返回 3 而非 53（共享掉线与共享名写错在文件系统层分不开）；造「NAS 掉线」的任务定义时回收区必须放同一共享，否则先撞跨卷校验退出码 3；真机恢复行为仍未验证。
### 50.2 关键设计（`EndpointWaitPolicy`）
> 结论：没有次数/耗时预算 —— 封顶的是**等待时长**（默认 1 分钟）不是尝试次数（「用完预算就永远不再试」等于监控变僵尸）；只处理可用性丢失（`EndpointUnavailable` / `Timeout`），权限拒绝与磁盘满重试没有意义；恢复只能由「真的做成了 IO」确认。
## 51. 2026-12-14：T2.4 真机验收 —— 租约锁与「两个客户端同时持有」缺陷
> 结论：那不是 flake 是产品缺陷 —— 接管时「改名不校验内容」能把别人**仍然有效**的租约搬走，于是两个客户端都拿到租约；修法两件必须同时做：加 `lease.json.lock`（`FileShare.None` 独占，有界等待 2 s，只对 Win32 32/33 重试，锁文件永不删除）把「重读 → 确认过期 → 搬走 → 建新」串行化，并收紧判定（校验不符则尽力放回且**不重试**）。
> 数字：真机（5 轮 × 10 进程）首次抢占与过期接管每轮恰好 1 个成功、锁持有区间重叠 0 对；租约用例 33 项全绿；变异 `FileShare.None` → `ReadWrite` 3/3 变红；修前施压 12 进程第 1 波 2/12 红，修后 0 失败。
> 坑/未做：只做判定收紧不加锁会从「两个成功」变成「全输」（实测 0 成功）；一次 `edit` 里 6 处替换有一处不匹配则**全部不生效**；变异脚本按 `\n` 拼锚点撞 CRLF。
### 51.7 明确没做的
> 结论：未做跨机器验收（所有竞争进程同机，SMB 重定向器可能强化共享语义，结论不外推）、时钟漂移/服务端重启期间的锁行为、租约接进 `SyncEngine`（→ §52）；新建的 `lease.json.lock` 会长期存在且清理器不认它（无测试）。
## 52. 2026-12-15：T2.4 第二刀 —— 把租约接进 `SyncEngine`
> 结论：四个同步点 —— 开跑前 `AcquireAsync`（拿不到整轮不启动、一个字节都不读写）、每次尝试开头 `RenewAsync`、**执行破坏性动作之前 `VerifyAsync`**、`finally` 用 `CancellationToken.None` 释放（释放失败只吞 IO 失败）；预览不拿租约；`SyncEngineOptions.Lease` 默认 null、行为与阶段 2 完全一致。
> 数字：Test 854 项 = 842 通过 / 12 SMB 跳过 / 0 失败；`SyncEngine` 全套 32 项；变异 3/3 变红。
> 坑/未做：单轮扫描超过租约时长（默认 1 分钟）时别人可能接手 —— 表现是执行前复核失败、整轮放弃，不会双写但这一轮白跑；没做后台心跳定时器（阶段边界续租 + 执行前复核已保证「丢了之后不会再有破坏性动作」）。
### 52.5 坑：变异脚本还原后必须重新构建
> 结论：变异脚本最后一轮把「不续租」版本编译进 `artifacts/`，只还原源码忘了 `build`，随后 `dotnet test --no-build` 用的是**最后一次变异的二进制** → 刚全绿的用例突然红，差点被当成偶发 flake 去查。
> 坑/未做：变异检验的收尾动作是「还原 + 重建 + 复跑」三件，脚本里已补上重建。
## 53. 2026-12-15：T2.6 空闲时段审计（窗口判定 + 引擎接线验证）
> 结论：`AuditIdleWindow`（`[Start, End)`、支持跨午夜、`Start == End` 直接拒绝）**只拦「计划内」审计**，三个硬触发（从未审计 / 时钟回拨 / 轮数超限）不受窗口约束；新增 `AuditReason.OutsideIdleWindow` 与 `NotYetDue` 分开报，未到期时报的 `NextDueUtc` 也过一遍窗口。
> 数字：Test 871 项 = 859 通过 / 12 SMB 跳过 / 0 失败；Audit 相关 55 项；变异 `Contains` 改恒 true → 7 项变红。
> 坑/未做：构建失败与 `dotnet test --no-build` 用旧二进制跑出的「53 通过」同时出现时**必须先看构建**；Git Bash 对 UNC 只能读不能建目录（走 PowerShell）；PowerShell 5.1 按 ANSI 读无 BOM 的 .ps1。
## 54. 2026-12-15：T2.2 凭据部分 —— 凭据走 Windows 凭据管理器（不落明文）
> 结论：`WindowsCredentialStore`（`CredWriteW` / `CredReadW` / `CredDeleteW` / `CredFree`，通用凭据 + `CRED_PERSIST_LOCAL_MACHINE`）—— 目标名按**共享**归一且不含密钥材料、密钥块 UTF-16LE、超 2560 字节明确拒绝、不抛异常返回 `CredentialStoreResult`、`ToString()` 遮蔽密钥；不做任何自定义加密（自管密钥最后往往退化成配置里一串 base64）。
> 数字：凭据用例 15 项全绿；Test 886 项 = 874 通过 / 12 SMB 跳过 / 0 失败；`cmdkey /list` 无残留；变异让 `TryRead` 返回空密钥 → 2 项变红。
> 坑/未做：CLI 接线（`credential set|list|remove`）与过期诊断（1326 / 86）未做（→ §61/§62）；端到端要 NAS 在线才能验。
## 55. 2026-12-15：T2.5 首刀 —— 旧客户端恢复（F16）与时钟漂移的场景化验证
> 结论：把单点用例串成故事 —— F16（A 与 NAS 分区 → B 接管 → 分区恢复 A 续租返回 false、A 用自己过期的 LeaseId 释放不删文件、B 的租约完好）与时钟漂移（容差内不接管、越过容差才接管）；时钟全部用注入的 `MutableTimeProvider` 推进。
> 数字：租约用例 35 项全绿；Test 888 项 = 876 通过 / 12 SMB 跳过 / 0 失败；变异去掉 `IsExpired` 的容差 → 2 项变红。
> 坑/未做：多机矩阵（F10）、真实网络层分区注入、Host `--lease` 开关与真心跳都未做；目前用「两个时钟 + 同一份租约文件」模拟分区，覆盖逻辑不覆盖重定向器行为。
## 56. 2026-12-15：伪删除防线的最危险形态 ——「链路恢复了，但服务端数据还没回来」
> 结论：用假端点三态（断线 / 连上了但整体为空 / 连上了但只缺一部分）且**自称 `SmbUnc`** 复现「错误码先变、数据后回来」；顺带补 `monitor` 退出码第三档 —— `MonitorRoundOutcome.RequiresManualIntervention` → 纯函数 `ResolveExitCode` 给 6（端点自始至终不可达）→ 5（有轮次需人工处理）→ 0（正常结束）。
> 数字：Test 897 项 = 885 通过 / 12 SMB 跳过 / 0 失败（+9）；随机模型 40/40。
> 坑/未做：用本地端点测远端语义 → 空侧保护不触发，差点误判「防线有洞」；造「部分缺失」不能把远端删光（空侧保护会先触发）；格式门禁报的是缩进，别整体重排。
### 56.3 实测结论：三道防线接住了，但有一条语义边界
> 结论：断线后的补偿窗口内不删（进 `SuspendedDeleteCount`）；远端**整体为空**时本地文件一个不少并抛 `EmptySideGuardException` 要人工确认（补偿窗口关闭之后依然拦住 —— 防线不是「一轮宽限」）；远端**部分缺失** < 10 项删除照常传播但进回收区可恢复（与「用户在 NAS 上删了这几个」分不开），≥ 10 项触发 FR-05 熔断拒绝执行整份计划。
> 坑/未做：「断线恢复后连少量删除是否也该要求人工确认」是产品决策，未擅自改。
## 57. 2026-12-15：NAS 恢复可达 + USN 定位为「有权限才启用的加速器」
> 结论：先前的「NAS 不可达」是 Git Bash 折反斜杠造成的假红；USN 记录读不到不是卷不支持而是**权限不足**（非管理员只拿得到 80 字节元数据，`FSCTL_READ_USN_JOURNAL` / `FSCTL_ENUM_USN_DATA` 均 win32=5）→ USN 定位为可选加速器（opt-in），默认路径 FSW + 周期全量对账，功能等价只是慢；产品代码本刀一字节没动。
> 数字：设真机后 925 项 = 925 通过 / 0 跳过 / 0 失败（约 40 s）；不设时 925 = 913 通过 / 12 跳过 / 0 失败；`IncrementalUsn` 至今只在 `ScanEpoch` 里是枚举值。
> 坑/未做：在 Git Bash 里设 `FILESYNC_PROBE_SMB_ROOT` 必须写**四个**反斜杠，折成单个时伪装成 9 项 SMB 用例失败（`E:\192.168.1.101\filesync`）；管理员下的 USN 行为仍未取证；T4.1 IPC 两笔提交（`d5c6d46` / `1c801d1`）仍无对应章节。
## 58. 2026-12-15：T3.3 SMB Change Notification —— 远端变化进监控层（真机）
> 结论：`SmbChangeNotificationSource` + `DirectoryChangeWatcher`（`ReadDirectoryChangesW` 循环）+ 纯函数 `SmbChangeNotificationParser`；能力探测**真挂监视 → 真改文件 → 看通知到不到**才置 `ChangeNotification`；`Overflow ≠ SourceLost`（把 SourceLost 报成 Overflow 会制造「还在监听只是偶尔丢一点」的错觉）。
> 数字：Test 947 项 = 947 通过 / 0 跳过 / 0 失败（真机）；不设变量时 947 = 923 通过 / 24 跳过 / 0 失败；+22；NAS 为飞牛 fnOS、SMB 3.0.2、支持递归。
> 坑/未做：`OVERLAPPED` 中间成员是联合体（按三个独立成员写会让 `hEvent` 落错偏移 → 调用成功但事件永不响）；没跑本地对照组差点把「支持递归」写反；`ReadDirectoryChangesW` 是一次性的、必须重新武装；不能用 `GetLastError` 判挂起（拿到的是 0）。
### 58.6 复跑发现：仓库基线本身有偶发红测试（与本刀无关）
> 结论：同一台机器同一命令各跑 3 轮，基线 `5bc1723` 里 2 轮各红一个**不同**的既有测试（`ChangeMonitorTests.溢出提示单独计数`、`MemoryAcceptanceToolTests.采样器…峰值守卫`），本刀 2 轮红同一 `MemoryAcceptanceToolTests`。
> 坑/未做：本刀没让偶发红变多，但也没去修 —— 那是另一张卡的事，本刀不碰既有断言。
## 59. 2026-12-15：T2.7 真实 NAS 验收矩阵（四类验收，三类通过 + 一类如实记未做）
> 结论：四类验收各跑一遍并留可复核命令与数字；本刀只加测试、不改 `src/**` 生产代码、不改任何规范语义。
> 数字：Test 952 项 = 951 通过 / 1 跳过 / 0 失败（真机，1 跳过 = 权限撤销）；不设变量时 952 = 923 通过 / 29 跳过；+5。
> 坑/未做：报告编号 15 是因为 Card A 已占用 14；固件版本未取到（Web UI 需管理账号）。
### 59.1 四类验收的结论（一行一类）
> 结论：①NAS→本地 ✅ 退出码 0、1.904 s、计划 3 项（复制 2 / 删除 0）、64 KB + 嵌套目录逐字节一致；②本地→NAS ✅ 0、1.972 s、4 项、32 KB 一致；③断线恢复 ✅ 断线期间退出码 6、0.093 s、Win32 3、本地文件一个不少，恢复后 0、1.718 s、计划 0 项（6 项跳过）；④端点不可达 ✅ 6、0.180 s、Win32 67、零删除；⑤权限撤销 ⚠ 未做。
### 59.2 顺带拿到的一条真机数据（喂给 X2 / Card C）
> 结论：这台 NAS 上「共享不存在」的真码是 **67（`ERROR_BAD_NET_NAME`）**，「远端目录被移走」是 **3（`ERROR_PATH_NOT_FOUND`）**，诊断能分清「共享可达但目录没了」与「共享不可达」。
> 坑/未做：53/59 是从 Samba 外推的，**不能**当作这台 NAS 的结论。
### 59.3 「权限撤销」为什么未做（实测三条路都不通）
> 结论：`icacls` 对这台 Samba 共享「改成功但完全无效」（`/reset` 让 ACL 视图真的变了 → 说明 SetACL 到了服务端，但对本用户的 allow/deny 被丢弃）；换用户名连同一服务器被客户端直接拒（1219）；删凭据不可逆所以不做 → 只能由 NAS 管理员在 fnOS 界面改。
> 坑/未做：已留补做路径 `NasAcceptanceMatrixTests.权限被撤销_报明确诊断_两端文件都保住`，由 `FILESYNC_PROBE_SMB_DENIED_ROOT` 打开（未设置时跳过并写明理由）。
### 59.4 复跑发现（与本刀无关，但记下来）
> 结论：基线 `5bc1723` 本身有偶发红（`MemoryAcceptanceToolTests.采样器…峰值守卫`，本刀这轮也偶发红 1 次、复跑即绿）；本刀没动既有断言，也没为让门禁变绿去改测量口径。
## 60. 2026-12-15：X2 断联标定（真机）—— 真实错误码、恢复耗时与「错误码先变、数据后回来」
> 结论：真机标定出三件事 —— 断连的真实 Win32 码（目录移走 = 3、共享不存在 = 67）、恢复耗时（由退避封顶决定，不由 NAS 决定）、「错误码先变数据后回来」成立（远端整体为空 → 退出码 5 + 零删除，数据回来后零复制收敛）；顺手修掉扫描期裸 `IOException` 未翻译成 `EndpointUnavailable` 的分类缺口（枚举惰性，错误在第一次 `MoveNext` 才抛，原 `try/catch` 包的是工厂调用）。
> 数字：退避实测 5 / 10.1 / 20.0 / 40.3 s（封顶 60）与设计完全一致；NAS 在 t=45.2 s 恢复、监控 t=81.0 s 才察觉 → 滞后 35.8 s；Test 954 项 = 953 通过 / 1 跳过 / 0 失败（+2）；随机模型 40/40。
> 坑/未做：真正的 TCP 断链（53/59/超时）本会话做不到（非管理员，需阻断 445 或物理断网）；没动 NAS 全局配置；「远端部分缺失 < 10 项」这一档没在真机单独复现。
### 60.4 修完之后暴露的第二个缺口（**只记录，未改** —— 需要产品拍板）
> 结论：修完后监控在断线期间**彻底静默** —— 引擎的可用性跟踪会跳过不可用的一侧、本轮照常「成功」（失败 0、`unavailableWaits` 0、`recoveredAfterOutage` false、退出码 0），断线 40 秒在报告里看不见；这是「跳过不可用的一侧」这条既有设计的后果，经典 53/59 场景同样会静默。
> 坑/未做：两个选项 A（把「本轮有侧被跳过」计入 `unavailableWaits`，但退出码口径要重新定义）/ B（维持静默但至少记「最近一次不可用时间」）；建议先按 A 做可观测、退出码口径单独一卡。
## 61. 2026-12-16：T2.2 第二刀 —— 凭据 CLI 接线与过期诊断（夜间 t3g 开工，t34 接手补完）
> 结论：`credential set|list|remove`（密钥**只从 stdin 读**、输出与错误消息永不含密钥）+ `SmbCredentialConnector`（`WNetAddConnection2` + `CONNECT_TEMPORARY`，不抛异常返回 `SmbConnectResult`，1326 / 86 / 1219 / 85 / 53 / 64 各有文案）+ `task add --credential` 只落目标名；`EndpointFactory.Create` **先建会话再探测**（顺序反了就是拿当前登录用户身份去探测，报错指不到真因）。
> 数字：Test 982 项 = 981 通过 / 1 跳过 / 0 失败（+28）；压测连续 8 轮全量 7 绿 1 红（基线既有 `MemoryAcceptanceToolTests` flake）。
> 坑/未做：`DirtyFlag` 在原子替换窗口里读不到文件会保守返回「脏」→ 三处 `WaitForDirtyAsync` 要改成要求 `Generation > 0`；fnOS 对改名的新名有时报 Renamed 有时报 ADDED（断言改为「旧名 Deleted + 新名 Renamed 或 Created」）；真机「写入正确凭据 → 用该账号同步成功」端到端未做（没有第二个账号的密码）。
## 62. 2026-12-16：T2.2 收口 —— 凭据端到端跑通 + 过期诊断拿到真错误码（t34）
> 结论：端到端跑通（真 SMB 服务端：`credential set` → `task add --credential-b` → `sync --run` 退出码 0）+ 拿到凭据过期的真错误码 **1326（ERROR_LOGON_FAILURE）**；修掉「一个凭据同时套两侧」的致命 bug → 改 `--credential-a/-b` 按侧，`--credential` 简写自动落到唯一远端侧，两端都远要求分侧（退出码 2）。
> 数字：计划 258 项 / 复制 164 / 失败 0；Test 999 项 = 998 通过 / 1 跳过 / 0 失败（+17）；`tasks.json` 里没有 password/secret 字样。
> 坑/未做：1219（本机已有会话，身份对不上）与 1326（认证被拒，凭据不对）必须分开诊断，前者去改密码是白费力气；没做「自动顶掉既有会话」（属产品语义决定）。
### 62.5 环境变化：fnOS NAS 现在不在本机网段
> 结论：本机已换到 `10.63.201.0/24`、到 `192.168.1.0/24` 无路由（ping 100% 丢包、445 不可达），本轮改用本机 `\\localhost\C$`（真 1326）+ 仓库自带 WSL Samba（端到端成功）做等价验证 —— 认证是 SMB 协议层的，结论对 NAS 同样成立。
> 坑/未做：换回 NAS 只需把 `FILESYNC_PROBE_SMB_ROOT` 指到 `\\192.168.1.101\filesync` 并用该 NAS 的真实账号跑一遍。
## 63. 2026-12-16：T2.4 第三刀 —— Host 侧租约开关 + 心跳续租
> 结论：`task add --lease`（默认 false）+ `LeaseOptions` 能力门槛（任一端点缺 `ReliableLease` → 退出码 3，不假装互斥）+ 默认 20 s 心跳（= 1 分钟租约的 1/3）；`sync` 的 `LeaseNotHeldException` → 6、`LeaseLostException` → 4，预览不拿租约；`monitor` 新增轮次结局 `HeldElsewhere`（不算失败、不设恢复标志、节流 5 s）。
> 数字：Test 999 项 = 998 通过 / 1 跳过 / 0 失败（+10）；基线 989 → +10。
> 坑/未做：两个 agent 同时改同一工作区 → build 互相覆盖 + 半成品树 4 红（教训：分开文件所有权或用 worktree）；跨机验收仍缺第二台机器；心跳间隔不可配。
## 64. 2026-12-16：量具零扰动 —— 修「峰值 < 当前」那条既有 flake（窗格 dongfang-tasks）
> 结论：采样器读的是自己所在的进程，所以读数本身不能扰动 —— 内存计数改走 `GetCurrentProcess()` 伪句柄（旧实现 `Process.GetCurrentProcess().Handle` 每读一次新开一个句柄）、句柄数改走 `GetProcessHandleCount`、线程数改走 Toolhelp32 快照（`Process.Threads` 每次枚举全系统进程、分配原生缓冲约 5 MB，而 `PeakWorkingSetSize` 会**永久记住**尖峰，量具从此给被测进程记假账）。
> 数字：对照 A（分两次读）「峰值 < 当前」出现 13 / 21 / 21 次，对照 B（单快照）0 / 0 / 0；Test 全量连跑 2 轮全绿 999 项 = 998 通过 / 1 跳过 / 0 失败。
> 坑/未做：没有放宽任何断言、没有改测量口径（`Peak ≥ Current` 仍是硬断言）；全量里只有约 1/15 是因为绝大多数时间工作集是平/降的，饱和线程池把这个窗口拉成常态（7% → 100%）。
### 64.5 顺带发现（未修，已确认不是本刀引入）
> 结论：`HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去` 红过一次，与本刀无关（本刀只碰 `tools/FileSync.Experiments/Memory/**`；stash 回 HEAD 单跑 3 次全绿、本刀带着跑 6 次也全绿）。
> 坑/未做：机制是 `--max-rounds 2` + `changeRounds == 1` 的时间窗假设脆弱（监视器若在启动窗口里把两次提示都吃进前 2 轮就红）；改它要动测试语义，需监督者/产品确认，本卡未改。
## 65. 2026-12-16：T2.6 剩余项 —— 后台定时触发周期对账（`audit daemon`）
> 结论：`AuditDaemon`（每拍**重新判定**而不是一次睡到 `nextDueUtc`；判定的就是 `AuditSchedule.Decide`，Host 里没有一行时间比较）+ `audit daemon --task-id <id> [--interval 1m] [--max-cycles <n>] [--dry-run]`，到期就调 `SyncCommand.RunAsync(--run)`（不复制一轮对账的逻辑，避免分叉成两套行为）。
> 数字：Test 1017 项 = 1016 通过 / 1 跳过 / 0 失败（+18）。
> 坑/未做：三条纪律 —— 闹钟不写 journal（否则「审计已发生」的假记录会让真审计永远不再到期）、到期处理失败不终止闹钟、一轮对账的输出走 stderr。
### 65.5 坑
> 结论：`--json` 下复用主 `CliContext` 会把 sync 信封接在 audit 信封后面（脚本解析必碎）；`audit` 是两级命令要先剥子命令；`--dry-run` 必须进 `FlagOptions`（写进 `ValueOptions` 会报「缺少取值」）；journal 文件名是 `state.log` 不是 `journal.log`（写错不报错，只是「一条记录都没有」）。
> 坑/未做：不要给「只验判定一致性」的任务配 `audit-interval` —— 那次手动 sync 会按配置写一条 `AuditDeferred` 把状态悄悄动掉。
## 66. 2026-12-17：T4.2 UI 窗口骨架 —— 三区 + 底栏 + 全键盘可达（窗格 dongfang-tasks）
> 结论：`HostBridge`（命名管道，自写 4 KB 栈缓冲 `ReadLine` 而**不用 `StreamReader`**）+ `UiLayout`（纯几何 + 纯状态，无一行 Win32）+ 重写 `Win32Window`（三区自绘 + 底栏 + F1 帮助，字体建窗时建一次、`WM_DESTROY` 释放，不做双缓冲）；两条硬边界由门禁卡住：`ArchitectureTests` 允许依赖**精确等于** `["FileSync.Abstractions"]`，另加源码扫描门禁盯 `File.Write*` / `File.Delete` / `Directory.Delete`。
> 数字：Test 1059 项 = 1058 通过 / 1 跳过 / 0 失败（+42，全在 `UiSkeletonTests`）；连跑 3 轮一致。
> 坑/未做：`WM_ERASEBKGND` 必须返回 1；`FrameRect` 的 P/Invoke 声明改名 `FrameRectNative`；`InternalsVisibleTo` 不存在所以 `UiLayout` / `HostBridge` 做成 `public`；窗口只读第一页、无决策面、无内存实测（T4.6）。
### 66.5 一个自己挖的坑：那两条「莫名其妙」的失败用例
> 结论：一条是测试写错（`Load(90, 10, 100)` 的 `keepAbsolute` 默认 -1 = 选这一页第一行，要测「最后一行再按 ↓ 停住」得传 `keepAbsolute: 99`）；另一条是**真 bug** —— `UiSelection.Load` 里 `_tail = false;` 把「换页后该落在页尾」的意图一起清掉，`Load` 只该清 `NeedsPageReload`。
> 坑/未做：探针文件要「写一个、跑一个、删一个」，批量写再 build 会跟自己的脏文件赛跑（出现过「同一方法探针给 1、用例给 9」）；解 IL 要用 `System.Reflection.Emit.OpCode` 双字节表，别手搓。
### 66.6 顺手修的一条既有 flake（不是本刀引入）
> 结论：`采样器_按间隔采到样本_且时间单调递增` 红（`采样点太少：0`）的根因是 `new Timer(10ms)` 回调跑在线程池、被打满时几百毫秒轮不到，而用例 `Thread.Sleep(200)` 后直接数样本；改成「等到够用为止（上限 30 s）」。
> 数字：单跑 3 轮 8/8 全绿；断言一条没放松（仍要 ≥2 个样本、时间单调不减）。
## 67. 2026-12-17：T3.4 剩余项 —— 监控的常驻形态（`monitor serve`：崩溃重启 + 日志轮转）
> 结论：`MonitorSupervisor` 只做「拉起、等、看退出码决定要不要再拉起」（崩溃在进程内抓不住：栈溢出 / `AccessViolation` / OOM / 被杀都不抛可 catch 的异常）；重启按退出码判（0/2/3/5 不重启，4/6/崩溃重启），退避 2→4→8…封顶 2 分钟，跑满 1 分钟算一次健康运行并归零；`RotatingLog` 按大小轮转（默认 8 MB × 5 份，磁盘上限可算可预期）。
> 数字：Test 1101 项 = 1100 通过 / 1 跳过 / 0 失败（+42：`RotatingLogTests` 10、`MonitorSupervisorTests` 23、`MonitorServeCommandTests` 9）；Architecture Gate 23/23。
> 坑/未做：子进程拿不到 `--data-root`（会找不到任务或认错同 id 任务）；`Environment.ProcessPath` 不总是 Host（被宿主调用时退出码 2，日志里一切正常但从未同步过一次）；`ServeSpec` 的选项写进了开关位（报错信息把人引向错误方向）；日志 `FileShare` 必须带 `ReadWrite | Delete`，且读的一方也要声明共享（Windows 共享检查是双向的）。
## 68. 2026-12-17：T3.4 收官 —— 开机自启做成「可选项 + 用户自定义」（`autostart show`）
> 结论：产品口径落到代码 = 默认不装、形态由用户选、可检查可复制可撤销，所以 `autostart show` **只生成注册物、什么都不装**（任务计划 XML / 启动文件夹 / `sc create` 命令行，真正动作由用户执行）；推荐任务计划（用户登录后以该用户 `InteractiveToken` 跑）。
> 数字：Test 1129 项 = 1128 通过 / 1 跳过 / 0 失败（+28：`AutostartPlanTests` 16 + `AutostartCommandTests` 12）；Architecture Gate 23/23。
> 坑/未做：SCM 服务以 `LocalSystem` 跑**读不到**按用户存的 SMB 凭据 → 1326，而用户在凭据管理器里看得见那条凭据（所以这三条限制是 `BuildServiceCreateCommand` 返回值的一部分，不显示就编译不过）；`ExecutionTimeLimit` 默认 `PT72H` 会让常驻监控三天后被系统杀掉（必须 `PT0S`）；电池策略默认会在笔电上不启动/切电池就停。
### 68.4 门禁
> 结论：任务计划 XML 里那几个「最容易漏、漏了很难查」的项逐条断言（`InteractiveToken` / `PT0S` / 电池两项 / `AllowStartOnDemand` / `LeastPrivilege`）。
> 数字：Build 0 warning / 0 error；Test 1129 项 = 1128 通过 / 1 跳过 / 0 失败，连跑 2 轮一致。
> 坑/未做：跑全量时 `HostCliMonitorTests.变化提示会触发一轮同步` 红过一次（超时型），单跑与两条全量重跑都过 —— 是 §64.5 已登记的既有 flake，与本刀无关、仍未修。
## 69. 2026-12-17：T4.3 任务列表 / 首次预览 / 进度 —— UI 接 IPC 的三段式（窗格 dongfang-tasks）
> 结论：契约 `IpcRunContracts`（`IpcDecision` 五选项 / `PreviewCategory` 七类 / 四个新命令，`IpcProtocol` 升 v2 且旧字段一个没动）+ 引擎 `ObservationFingerprint`（只由路径/类型/长度/mtime/内容摘要决定，不含 epoch / 索引头 / fileId / 属性位）+ 过期闸门（扫描后执行前比对，不一致抛 `PreviewExpiredException`、一个字节都不写）+ `SyncRunManager`（后台任务跑，管道只负责启动与查询）/ `PreviewIndex`（JSONL 流式，UI 永远只拿一页）/ `PreviewClassifier`（每条判定落到且只落到一类）+ UI 三画面（进度 400 ms 轮询，不用事件推送）。
> 数字：Test 1173 项 = 1141 通过 / 32 跳过 / 0 失败（+44）；随机模型 40 种子全绿；Architecture Gate 23/23。
> 坑/未做：计划器根本不读 `ConflictPolicy`（`Planner.Map` 是静态映射），三种策略只「明确拒绝」不假装支持；判定要跑两遍 merge-walk（再读一遍索引、不再算哈希）。
### 69.3 踩的坑
> 结论：★ 客户端一断开 IPC 服务就死（真 bug）—— UI 读完应答就关连接，服务端 `StreamWriter.Dispose` 再刷缓冲抛「Pipe is broken」，异常从 `HandleConnectionAsync` 一路抛到 `RunAsync`，**整个 `ipc serve` 就此死掉**；修法是读循环与释放都放进连接级异常边界。这条坑 T4.1 之后一直存在，只是以前的测试都是进程内调用没碰到。
> 坑/未做：指纹第一版把 epoch / fileId 算进去 → 「同一份内容扫两遍」指纹不同，执行永远被过期闸门挡住（现在有两次预览指纹必须相同的回归用例）；UI 不自己判断策略能不能执行，由 Host 明确拒绝、UI 如实显示。
## 70. 2026-12-17：T4.4 冲突中心 / 恢复中心 / 日志 —— 三个只读中心 + 一个显式写动作（窗格 dongfang-tasks）
> 结论：冲突中心给**具体落点**（「B 侧旧版本改名为 `x.txt.filesync-conflict-b`、A 侧内容写到正式路径」，名字与计划器同一个 `ReservedPaths.ConflictFileName`）、抬头明写策略边界、**不摆策略按钮**；恢复中心只读（`RecoveryJournalIndex` 重放 journal 得出未完成操作，**不跑恢复器**），「立即恢复」跑的是与 CLI `recover` 同一段 `StartupRecovery`；日志列文件 + 读尾部（纯文件名 + 解析后仍在任务日志目录内，三道闸）；预览跑完额外写一份只含冲突的 `<runId>.conflict.jsonl`（避免每次翻页全量解析 10 万行）。
> 数字：Test 1197 项 = 1165 通过 / 32 跳过 / 0 失败（+24）；随机模型 40 种子全绿；Architecture Gate 23/23。
> 坑/未做：日志尾部第一版「逐字节倒着拼字符串」在 UTF-8 下中文全乱码（且 `\r` 留在行尾）→ 改成「读尾部一块字节 → 整块 UTF-8 解码 → 再按行拆」；恢复中心对不存在的任务不能回「0 个未完成操作」；用户按 `Esc` 离开预览要清掉「跑完去哪」的意图。
### 70.6 明确没做的事
> 结论：回收区的查看 / 定位 / 还原界面未做（阶段 4 界面债，**已在 §72 补做**）；恢复中心不显示回收区条目内容（只显示未完成操作与隔离区计数）；冲突中心不能直接处理冲突（策略语义没定 D8 之前做按钮就是假承诺）；日志只有尾部若干行；无 UI 内存实测（T4.6）。
## 71. 2026-12-17：T4.5 设置与排除规则 —— 规则真的生效了（窗格 dongfang-tasks）
> 结论：`ExcludeRules` 最小语法（`*` / `?` / `**` / 末尾 `/`，不做正则/取反/规则文件/大小写开关）+ 在**判定层**（`Reconciler`）生效 —— 命中即等价「不存在」，不产生任何动作、Base 原样保留，因此绝不可能因加规则多出删除结论，但仍如实报出（`PathDecision.Excluded`、`PlanSummary.ExcludedCount`、预览「排除项」分类）；Host 侧 `TaskValidation` 改校验写法、`--exclude` 可重复、`TaskSettingsService` 写前校验 → 写盘 → 回读确认；UI 设置页 + `UiTextInput`（这个自绘窗口第一次有文本输入）。
> 数字：Test 1253 项 = 1221 通过 / 32 跳过 / 0 失败（+56）；随机模型 40 种子全绿；Architecture Gate 23/23；全量连跑 5 轮 4 绿（第 2 轮红 2 条既有监控 flake）。
> 坑/未做：★ 预览分类那一遍自己 new 了 Reconciler 忘带 excludes → 「排除项」分类永远是 0（同一段判定出现两次必然漂移）；CLI 解析器对重复选项一律报错 → 给 `CommandSpec` 加 `MultiValueOptions`；两条既有断言跟着改（不是放宽）。
### 71.6 明确没做的事
> 结论：排除在判定层不在扫描层（被排除文件仍会被扫描并算哈希，NAS 上尤其明显）；规则不支持取反/正则/规则文件/大小写开关；`*` 不跨 `/`（要排任意层写 `**/*.tmp`）；UI 文本输入不支持 IME 组合；设置页只改排除规则（方向、冲突策略、删除落点仍只能在建任务时定）。
## 72. 2026-12-17：回收区查看 / 定位 / 还原界面 —— 一个只读画面 + 一个显式写动作（窗格 t36）
> 结论：`RecycleCenterService` 真分页（两侧流式枚举，只留当前页在内存，深度上限 20 万条且超了在 Note 里明说「更早的条目未纳入统计」）+ 四道闸（`RecyclePath.TryParse` → 目标非空 → 目标非绝对路径 → `RelativePath.TryCreate` 且不落进数据目录/回收区）+ 还原只**翻译**端点既有硬拒绝（`File.Exists(target)` → `PermanentIo`）不另写一套；UI 按 `T` 进回收区、画面内 `T` 在 A / B / 两侧间切，还原复用 §70 的确认层。
> 数字：Test 1240 项 = 1208 通过 / 32 跳过 / 0 失败（+43）；提交 `de231a3`（13 文件、+3015 行，其中测试 1642 行）。
> 坑/未做：★ 回收区只存 basename（`<state>/recycle/<yyyyMMdd>/<OperationId>/<原名>`），原始相对路径在删除那一刻就丢了 → 还原只能给推定目标（D9，见 72.5）；`MoveSelection` 起始 -1 让第一次按 ↓ 没反应；目录 mtime 不能做「什么都没变」的断言（`new FileInfo(dir).LastWriteTimeUtc` 返回父目录时间）。
### 72.8 明确没做的事
> 结论：不改存储格式（`RecyclePath` 一个字段没动，`Fixtures/net8-state` 原样；要修 D9 得加 sidecar `<原名>.origin` 并把「未知」做成一等公民）；隔离区界面、批量还原、「彻底删除」未做；UI 内存仍是 T4.6。

## 73. 2026-12-17：UI 互操作四刀 + 配置文件驱动同步的实测（T4.6 部分收口）

### 73.1 T4.6 只收了第一段：`FileSync.Ui.exe` 此前根本起不来

T4.6（UI 内存与隔离验收）的第一步就撞墙：`FileSync.Ui.exe` 启动即崩，
退出码 `0xC0000409`（STATUS_STACK_BUFFER_OVERRUN），stdout/stderr 全空。

用 Procdump + dotnet-dump 抓到崩溃栈：

    Win32Window.Paint(IntPtr)   [Win32Window.cs @ 1752]   ← 崩溃点
    Win32Window.UpdateWindow
    Win32Window.Run()           [Win32Window.cs @ 247]
    Program.Main                [Program.cs @ 42]

`rdi = 0xF` = `WM_PAINT` ⇒ 崩在**第一次绘制**。

### 73.2 四个互操作缺陷（全部实测，提交 `6ecddd0`）

| 缺陷 | 真实后果 |
|---|---|
| `PAINTSTRUCT` 少 32 字节（56 vs 72，漏 `rgbReserved[32]`） | `BeginPaint` 无条件写满 72 字节 → 每次 `WM_PAINT` 越界写 16 字节 → 踩 /GS 守卫 → `0xC0000409` |
| `DispatchMessage` 挂非法 `[return: MarshalAs(UnmanagedType.Bool)]`（声明却是 `IntPtr`） | 首次调用抛 `MarshalDirectiveException`。症状极具欺骗性：窗口已建出来（`FindWindow` 找得到），但消息循环在第一次 `DispatchMessage` 就炸 ⇒ **窗口存在但不可见** |
| `MINMAXINFO` 多一个字段（48 vs 40） | ① 「最小窗口尺寸 480×320」从来没生效；② `StructureToPtr` 往 40 字节缓冲区写 48 字节，越界 8 字节 |
| `WNDCLASSEX` 布局错位（11 字段带 cbSize、缺 `hIconSm`） | 探针实测：`RegisterClass` 成功、`CreateWindowEx` 也成功，但 `GetClassLongPtr(GCL_STYLE)` 读回 **0x0048 = cbSize 72**（期望 0x0003）⇒ `CS_HREDRAW\|CS_VREDRAW` 从未生效，图标/光标/背景刷同样各自错位一格 |

### 73.3 ★ 为什么四个任务都没发现

`tests/` 里**从来没有用例构造过 `Win32Window`**（`grep -rn "Win32Window" tests/` 零命中）。
T4.2–T4.5 的 165 个「UI 用例」全是纯逻辑（布局计算、状态机、HostBridge 管道协议），
**窗口一次都没真正创建过**。

**教训**：门禁绿 ≠ 功能可用。UI 这类「靠真实窗口才活起来」的东西，
纯逻辑用例再多也覆盖不到互操作层。

### 73.4 新增 9 项门禁

- `Win32StructLayoutTests`（6 项，**确定性**）：反射读 `Marshal.SizeOf` / `Marshal.OffsetOf`
  直接卡字节数与字段偏移，不依赖栈布局、不需要桌面、毫秒级。
  **这一组才是主防线**：实测把 `PaintStruct` 退回 56 字节，**进程级用例照样全绿**
  （越界写落进未使用的栈空间），只有字节断言能稳定抓到。四个缺陷逐个改回去，对应用例立刻红。
- `UiWindowStartupTests`（3 项，端到端）：起真实 `FileSync.Ui.exe`，断言进程不崩、
  窗口真建出来且可见、`GCL_STYLE` 等于 `CS_HREDRAW|CS_VREDRAW`、`WM_CLOSE` 能正常退出。
  无桌面会话时跳过而不是失败。

### 73.5 T4.6 的内存验收停在「量具不可复现」，未收口

UI 内存量具写了（`tools/FileSync.Experiments/Memory/UiMemoryAcceptanceCommand.cs` ~1085 行
+ 两个对照组探针），但**实测不稳定**，不能当验收结论：

| 轮次 | 任务 500 的「减空进程」 | 判定 |
|---|---|---|
| 第 1 轮 | 6.62 MB | 达标 |
| 第 2 轮 | 16.91 MB | 超预算 |
| 第 3 轮 | 16.92 MB | 超预算 |
| 任务 20,000 | 6.61 MB | 达标 |

**同一档任务数、同一台机器，结果在 6.6 / 17.2 MB 之间跳变。**

根因怀疑：对照组（空托管进程）**只测一次、固定 `Task.Delay(1500)` 后读一个采样点**，
而空托管进程的 Working Set 随 GC 在 20–23 MB 浮动 —— 基线一动，delta 就跟着动 10 MB。
**未验证**。

顺带修掉量具自己的两个测量缺陷（都在收口时发现，值得记）：

1. **`WorkingSetDelta` 曾用 `Math.Max(0, ...)` 夹断负值**
   → 「UI 比裸窗口还省 9 MB」被显示成 `0.00 MB`，而 `Verdict` 又拿这个 0.00 判「达标」。
   这不是「改测量口径凑达标」的本意，但**效果一样**：结论建立在被篡改过的数上。
2. **汇总表三处口径不一致**：列标题写「WS 增量（对标 4–7 MB）」，格子里填的却是**减空进程**，
   判定走的又是**减裸窗口**。

最终判定口径（有规范依据）：`docs/UI方案-自绘低内存.md` §1 档位表写「UI **额外**内存 **+4~8MB**」、
§6 预算表逐项列的全是窗口自己新增的部分 ⇒ **判定口径 = 减空托管进程**，
不是绝对工作集（那会把 20+ MB 运行时底噪算进 UI 的账）。
「减裸窗口」这个口径是加错的，实测得负数（那个探针比 UI 还重），已标注「仅供参考不参与判定」。

**未提交的量具按用户指示撤出主工作区，临时目录已按约定清理**（未入库，也不再存在）。

要继续做的话，按下面重建（这是当时的完整现场，不依赖任何已删目录）：

- **量具位置**：`tools/FileSync.Experiments/Memory/UiMemoryAcceptanceCommand.cs`，
  在 `Program.cs` 注册命令名 `ui-memory`，参数 `--tasks 1,500,20000` / `--pages N` /
  `--out <文件>`；报告由量具自己生成 Markdown（格式参照 `MemoryAcceptanceCommand`）。
- **两个对照组探针**（要一起重建）：
  `tools/UiMemoryBaseline/`（空托管进程，A组）、
  `tools/UiMemoryBaselineGui/`（最小 GDI 自绘窗口，369 行，B组：建窗 + `Microsoft YaHei UI`
  + `WM_PAINT` 里 `BeginPaint`/`FillRect`/`DrawTextW` 画 30 行）。
  两者都要加进 `FileSync.sln`，否则量具编不到它们、build 绿是假象。
- **测量方式**：父进程 `OpenProcess` + `GetProcessMemoryInfo` 从外面读，UI 进程**零插桩**；
  起窗后 2500 ms 才开始采样，间隔 100 ms。
- **报告必须同时给三个口径**：绝对 / 减空进程（判定用）/ 减裸窗口（仅供参考）。
- **下一步要改的地方（否则重做也一样不可复现）**：
  1. 对照组改成**多次采样取稳定值**（或窗口内取中位数），别读单点；
  2. 每组测量**重复 N 轮取中位数**，报告给出 min/max/median，而不是单次结果；
  3. 先跑一次**预热**把 JIT / 字体一次性成本吃掉，再正式测；
  4. 拿到稳定数字后再决定「达标」还是「记差距」——**不许调口径凑数**。
- **临时探针证据**（`work-t46-check/`，含 9 份原始输出与 Procdump/dotnet-dump 转储，8.2 MB）
  也已清理；本文 §73.1–§73.2 已把全部关键输出（崩溃栈、四个缺陷、`GCL_STYLE` 读回值）写进来了。

### 73.6 配置文件能独立驱动同步（实验 18）

用户要求验「不靠 UI、只靠配置文件能不能同步」。实测：**能**。
`FileSync.Host.exe --data-root <目录> sync --task-id <id> --run` 读手写 `tasks.json`，
双向同步 / 增量 / 幂等 / 删除进回收区全部正确，逐字节一致（含子目录）。
四条安全边界全部拒绝（退出码 3）：两侧 root 重叠、数据目录落在 root 内（F15）、
已废弃的 `useRecycleBin:false`、`Permanent` 未显式承认。

> 退出码要用 exe 直接跑才看得到 —— `dotnet run` 会吞掉真实退出码（显示 0）。

完整数据见 `docs/experiments/18-配置文件驱动同步.md`。

### 73.7 ★ 顺手挖出的坑：排除规则静默失效（提交 `8690814`）

验配置文件时发现：配置 `"exclude": ["node_modules"]`，`node_modules/pkg.js`
**被完整同步到了对端**。而 `status` 只显示「排除规则（1 条）」，看不出问题。

根因 `ExcludeRules.cs:185`：规则末尾**有 `/` 才按「目录前缀」**处理，
否则走逐段精确匹配、**段数必须相等**。于是：

| 写法 | 期望 | 实测 |
|---|---|---|
| `node_modules` | 排掉整个目录 | ❌ 不生效（1 段 vs 2 段） |
| `node_modules/` | 同上 | ✅ 生效 |
| `*.log` | 排掉所有 .log | ❌ 不生效（只匹配根下） |
| `**/*.log` | 同上 | ✅ 生效 |

**语义是对的，缺的是反馈**：语法合法、命令成功、退出码 0，实际全量同步。
这正是 `TaskDefinition.cs` 注释里担心的那类「数据事故级的坑」。

修法（不改语义，项目硬约束是最小语义）：`ExcludeRule.DescribeScope()`
在 `task add` 与 `status` 里逐条回显匹配范围，危险写法带 ⚠ 并给正确写法；
写法非法被跳过的规则明确报出条数。新增 13 项门禁，其中 8 项锁
**「匹配行为与说明一致」**（语义改了而说明没改就会红）。

### 73.8 门禁

- Build：12 个项目，0 错误 0 警告
- Test：**1318 项 = 1284 通过 / 32 跳过 / 2 失败**
  - 那 2 项是既有 flake（`MemoryAcceptanceToolTests` §66.6、`HostCliMonitorTests` §68.4），
    全量并发偶发红，单独跑 16/16 绿；**未放宽任何断言**。
- Format：`--verify-no-changes` 干净

### 73.9 明确没做的事

- **T4.6 未收口**：内存量具不可复现，隔离验收（UI 强杀 Host 活 / Host 挂 UI 不崩）与
  G4「UI 绕过引擎路径不存在」的 System.IO 断言**都没做**。
- **`6ecddd0` 尚未推送**（按项目约定由监督者统一推）。
- 隔离区界面仍没做（沿用 §72.8）。

## 74. UI 精简重构：只做任务配置 + 日志/完成项（2026-12-17）

### 74.1 背景

用户要求把 UI 功能尽可能简化：只完成「本系统文件同步的相关功能配置」，
界面只用于显示配置内容与配置的日志/完成项；**不需要**文件对比（差异预览）、冲突处理等复杂功能。
旧 UI（T4.2–T4.5 + 回收区界面）有 8 个画面、6300+ 行，与这个目标相反。

### 74.2 做法

**画面只留三个**：`TaskList`（任务列表 + 概览）→ `ConfigDetail`（17 个主字段 + 逐条排除规则）
→ `LogView`（日志文件尾部 / 最近完成项，C 键切换）。

- **配置**：新增 IPC `GetTaskConfig` / `SaveTaskConfig` / `DeleteTask`（SchemaVersion 4，只加不改），
  契约在 `FileSync.Abstractions/Ipc/IpcConfigContracts.cs`；Host 侧新增 `TaskConfigService`，
  与 CLI 共用 `TaskValidation`、审计解析、排除规则校验、凭据归一化，写盘走 `TaskStore` 原子写，
  写完回读逐字段比对；删除只删任务清单定义，**不删同步目录与状态数据**。
- **完成项**：新增 IPC `ListCompletedItems`，Host `TaskCenterService.ListCompletedItemsAsync`
  流式重放 journal 的 `OperationCompleted` 记录，环形队列只留最近 `limit` 条（上限 500），
  新 → 旧返回；载荷兼容 PascalCase / camelCase，损坏单条跳过。
- **UI 纯状态**：`UiConfigView`（草稿、枚举/开关循环、文本编辑、排除规则增删、数字格式转换、构建请求）、
  `UiLogView`（日志/完成项两模式、选择与滚动边界）、`UiTextInput`、`UiConfirm`；
  `Win32Window` 重写为三画面绘制 + 输入/确认浮层，保留全部 P/Invoke 字节布局门禁与低内存纪律。
- **移除**：`UiRunView` / `UiCenterView` / `UiRecycleView` / `UiSettingsView` 及其旧测试；
  新测试为 `UiConfigViewTests` / `UiLogViewTests` / `UiTextInputTests` / `HostTaskConfigTests`。
- **文档**：新增 `docs/experiments/19-UI精简重构方案.md`；`src/FileSync.Ui/README.md` 与根 README 链接同步；
  `docs/任务计划.md` 只改 T4.2–T4.6 状态格。

### 74.3 坑 / 决策

1. **旧契约不动**：`StartPreview` / `ListConflicts` / `ListRecovery` / `ListRecycle` 等仍在 Host 与 CLI 里，
   只是 UI 不再调用 —— 不删旧命令，避免 CLI 与既有验收测试失去能力；SchemaVersion 3 → 4 只加不改。
2. **配置保存后必须回读**：`SaveTaskConfig` 返回的是 Host 回读确认后的配置，UI 用它覆盖草稿，
   不保留本地猜测（路径归一化、审计间隔格式化、排除规则顺序都以 Host 为准）。
3. **删除语义写清楚**：`DeleteTask` 只删配置，返回文案明确「同步目录与任务状态数据没有被删除」。
4. **完成项空 vs 不存在**：任务不存在时报错而不是返回「0 条」，避免被读成「一切正常」。
5. **N 键歧义**：主画面 N = 新建任务，确认层 N = 取消；`UiKeyMap.TranslateConfirm` 单独一张小表，
   确认层独占键盘。
6. **配置页默认选中 Name 而非只读 TaskId**（否则一打开按 Enter 只能得到「只读」）。

### 74.4 门禁

- Build：`dotnet build FileSync.sln --nologo` 0 错误 0 警告
- Test：**1312 项 = 1280 通过 / 32 跳过 / 0 失败**（不设 SMB；旧画面用例移除 + 新用例补齐）
- Format：`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净
- 分层门禁：`ArchitectureTests` 继续通过（UI 引用集精确等于 `FileSync.Abstractions`）

### 74.5 明确没做的事

- 规范文档 `docs/PRD.md` FR-11 / `docs/UI方案-自绘低内存.md` 的旧画面集按项目约定只读，未改；
  新方案以 `docs/experiments/19-UI精简重构方案.md` 为准。
- 预览 / 冲突 / 恢复 / 回收区界面已移除（CLI 与 Host IPC 能力保留）。
- T4.6 内存与隔离验收仍未重测。

## 75. 被移出的 UI 完整画面整理为待开发文档（2026-12-17）

### 75.1 背景与做法

按用户要求，把精简时移出的 UI 功能整理到独立的待开发文档：
`docs/待开发-UI完整画面.md`。覆盖：首次预览 / 决策面 / 执行进度、冲突中心、恢复中心、
回收区界面（查看 / 定位 / 还原）、独立设置页（排除规则增删）。

文档逐项记录：

- 已有 IPC 契约与 Host 服务（均仍在，恢复 UI 不需要改契约）；
- UI 交互规格（布局、键位、确认层、只读/写边界、空状态）；
- 验收清单与已知限制（`PreferA/PreferB/NewOnly` 引擎未实现、回收区 D9 只存 basename、
  恢复中心写操作必须走 `StartupRecovery`、精简 UI 键位冲突、T4.6 内存待重测）；
- 当前代码接入点（`UiScreen` / `UiLayout` / `UiConfirm` / `Win32Window` / `HostBridge` / `SessionHost`）
  与旧实现/旧测试的取回方式（`git show d0fae88^:...`）。

同步链接：`README.md`、`src/FileSync.Ui/README.md`、`docs/experiments/19-UI精简重构方案.md`。

### 75.2 门禁

仅文档改动，未改代码：沿用 §74.4 门禁结果（Build 0 错 0 警；Test 1312 = 1280 通过 / 32 跳过 / 0 失败；
Format 干净）。

## 76. README 扩充：功能、技术方案与各项目作用（2026-12-17）

### 76.1 做法

按用户要求重写 `README.md`：

- 用通俗语言详细说明系统功能（任务管理、双向同步、首次预览/决策/进度、冲突处理、删除与覆盖保护、
  事务与崩溃恢复、多客户端租约、扫描与低内存、监控/审计/对账、状态/日志/完成项、精简桌面界面、
  凭据与安全、诊断/实验工具），并如实列出已知限制；
- 说明技术方案（宿主独占状态 + 命名管道 IPC、三方判定、扫描与低内存、先记账后动手、
  KeepBoth 命名、租约、Windows 能力探测、监控对账、零框架自绘界面、构建与测试门禁、数据目录布局）；
- 逐个说明每个项目的作用、类型、依赖方向与依赖图；
- 所有缩写首次出现均用括号写明英文全称与中文含义，并在文末附术语速查表；
- 修正旧 README「尚未开始功能编码」的过期状态，补充构建/运行命令与门禁现状。

### 76.2 门禁

仅 `README.md` 文档改动，未改代码：沿用 §74.4 门禁结果（Build 0 错 0 警；Test 1312 = 1280 通过 /
32 跳过 / 0 失败；Format 干净）。

## 77. UI 真机验收：三个真实缺陷（原生标题截断 / 触发键字符 / 排除规则计数）（2026-12-18）

### 77.1 背景

精简版 UI（§74）落地后做**真机**验收：起真实 `FileSync.Ui.exe`、连真实 Host、
用键盘消息驱动走一遍「新建 → 编辑 → 保存 → 排除规则 → 确认层 → 删除」的完整流程，
每步截图人工复核。纯状态层测试（`UiConfigView` / `UiLogView` / `UiTextInput`）
**测不出 Win32 层的问题** —— 这一节记的就是三个只有真机能暴露的缺陷。

### 77.2 缺陷一：原生标题栏只显示首字母「F」

**症状**：应用自绘的标题行正常显示「FileSync — 配置详情 ui-check-task」，
但 Windows 原生标题栏只有首字母 `F`。

**排查过程**（每一步都排除了一个猜测）：

1. 进程内诊断：`_title` 字符串本身**完全正确** —— 长度 15，码点
   `0046,0069,006C,0065,0053,0079,006E,0063,0020,2014,0020,4EFB,52A1,914D,7F6E`；
2. `GetWindowTextLengthW` 返回 **1**，原始字节是 `46-00` ——
   说明字符串在**原生窗口层**被截断，且恰好断在 `F` 后面那个 UTF-16 高位零字节处；
3. `IsWindowUnicode` = True（窗口本身是 Unicode 的）；
4. 改成 ASCII 标题后仍只显示 `Z` ⇒ **不是编码问题，是「按字节读 UTF-16」**；
5. 显式把 `CreateWindowEx` 绑到 `CreateWindowExW` 仍只显示 `F`
   ⇒ **不是创建窗口那一步的问题**；
6. 独立复现程序（`work-title-probe/repro`）逐步收窄：
   裸委托 / 手工 UTF-16 指针 / 多种 `CreateWindowExW` 调用都保留完整标题；
   只有「托管委托 → `DefWindowProc`**A**」这一条会截断成 1 个字符；
   换成 `DefWindowProcW` 后同样保留完整标题。

**根因**：`[DllImport("user32.dll")] extern IntPtr DefWindowProc(...)` **没写 `CharSet`**，
而 `DllImportAttribute.CharSet` 的默认值是 `CharSet.Ansi` ——
CLR 的探测顺序是「先找 `<名字>A`，找不到再找 `<名字>`（无后缀）」，
而 `user32.dll` 里 `DefWindowProcA` **存在**、`DefWindowProc`（无后缀）**不存在**
⇒ 它就绑上了 **`DefWindowProcA`**。窗口是 Unicode 创建的，
默认消息处理却走 ANSI 路径，UTF-16 标题按 ANSI 字节读，在第一个零字节处截断。

> **关键教训：「不写 `CharSet`」≠「不指定编码」—— 它等于主动选了 ANSI。**

**修复**：所有 P/Invoke **写死 `EntryPoint` + `ExactSpelling = true`**；
凡有 A/W 双版本的**一律绑 W 变体**（`DefWindowProcW` / `GetMessageW` / `DispatchMessageW` /
`CreateWindowExW` / `RegisterClassExW` / `GetModuleHandleW` / `DrawTextW` / `CreateFontW` /
`MessageBoxW` / `LoadIconW` / `LoadCursorW`）。

### 77.3 坑：`TranslateMessage` 没有 A/W 双版本

修 §77.2 时顺手把 `TranslateMessage` 也绑成 `TranslateMessageW` —— **编译通过、构建通过，
但运行时抛 `EntryPointNotFoundException`**，进程以 `0xE0434352` 退出、窗口一闪就没。

实测 `GetProcAddress`：

```
user32  TranslateMessageW   no
user32  TranslateMessageA   no
user32  TranslateMessage    YES
```

`user32.dll` **只导出无后缀的 `TranslateMessage`**。写错入口名这种错，
编译期与纯逻辑测试都发现不了 —— 只有真机能炸。

**因此补了第三道门禁**（见 §77.6）：用 `GetProcAddress` 把每个写死的入口点**当场验一遍**，
7 ms 就红。

### 77.4 缺陷二：按 A 新增排除规则，规则变成 `a*.tmp`

按 `A` 打开排除规则输入框后，Windows 紧接着送来**同一个 `A` 的 `WM_CHAR`**，
落进刚打开的输入框，于是 `*.tmp` 变成 `a*.tmp`。

**修复**（`UiTextInput`，纯状态层可离线断言）：

- `Open(string initial = "", char? triggerChar = null, bool selectAll = false)`；
- `_pendingSwallow`：吞掉「触发打开输入框的那个按键」产生的**那一个**字符
  （只吞一个，不误吞用户随后真正敲的同字母）；
- `_selectAll`：编辑既有值时初值全选，用户第一次输入**替换**整段
  （否则并发数 `1` 会被打成 `12`）；手动挪光标后退出全选态。

`Win32Window` 侧：`UiAction.AddRule` 传 `triggerChar: 'A'`；
编辑既有字段传 `selectAll: true`。

### 77.5 缺陷三：配置概要里「排除规则 0 条」永远是 0

截图复核时发现：右侧字段列表明明显示「排除规则 1」，左侧概要却写「排除规则 0 条」。

**根因**：`Win32Window.DrawConfigSummary` 读的是 `_config.Draft.Exclude.Count`，
而 `Draft` 的排除规则列表是**保存那一刻才拼出来的**（`TryBuildConfig` 里 `Exclude = [.. _excludes]`），
平时**恒为空数组**；真正编辑中的规则在 `UiConfigView._excludes` 里。

**修复**：`UiConfigView` 新增 `ExcludeCount`（读 `_excludes.Count`），概要改用它。

### 77.6 新增门禁

| 用例 | 抓什么 | 需不需要桌面 |
|---|---|---|
| `Win32UnicodeInteropTests.有AW双版本的API必须显式绑定W版本` | 又写回不写 `CharSet` 的 A/W 陷阱 | 否 |
| `Win32UnicodeInteropTests.所有互操作声明都要写死入口名` | 又写回「靠 CLR 自己探测」 | 否 |
| `Win32UnicodeInteropTests.DefWindowProc必须绑W版本` | §77.2 的直接根因单独钉一条 | 否 |
| `Win32UnicodeInteropTests.写死的入口点必须在DLL里真实存在` | §77.3 的「入口名根本不存在」 | 否（7 ms） |
| `UiWindowStartupTests.原生窗口标题是完整标题而不是首字母` | §77.2 端到端（从**另一个进程**读回用户真正看到的那一行） | 是 |
| `UiConfigViewTests.排除规则条数不能从草稿的Exclude里读` | §77.5 | 否 |
| `UiTextInputTests`（4 条新增） | §77.4 | 否 |

**反向验证**（确认门禁真的能红）：

- 把 `DefWindowProcW` 改回 `DefWindowProcA` ⇒ 标题用例红，
  报错「实际「F」（长度 1），期望「FileSync — 任务配置」」；
- 把 `TranslateMessage` 改回 `TranslateMessageW` ⇒ 入口点存在性用例红，
  报错「user32.dll 里没有导出「TranslateMessageW」」。

### 77.7 门禁

- Build：`dotnet build FileSync.sln --nologo` **11 项目 0 错误 0 警告**
- Test：**1322 项 = 1289 通过 / 32 跳过 / 0 失败**（不设 SMB；排除 1 项已知 flake，见下）
- Format：`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净
- 分层门禁：`ArchitectureTests` 继续通过（UI 引用集精确等于 `FileSync.Abstractions`）
- 真机 UI 脚本（`work-ui-check-20261217/run.ps1`）全绿：空配置被 Host 拒绝且不落盘、
  名称/A/B 路径/默认方向/默认冲突策略/默认删除模式/排除规则/Host 生成 TaskId 全部正确保存、
  重开配置后并发数改 2、方向枚举循环为 `OneWayToB`、新增第二条规则、
  Esc 放弃确认按 N 取消后仍可保存、Delete 删除规则、删除任务先取消再确认、Esc 退出码 0
- 真机截图复核：原生标题栏显示完整「FileSync — 任务配置」；
  排除规则字段显示 `规则 *.tmp`；配置概要显示「字段：17 项 + 排除规则 1 条」

### 77.8 已知 flake（与本次改动无关，已在基线上复现）

`HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去`
在全量并行跑时偶发红（单独跑必绿）。已 `git stash` 到基线复跑确认：
**基线同样红**，属既有 flake（60 s 内 FSW 事件没被收到），不是本次改动引入。
另有 `AtomicFileReplaceTests.目标一直被占用_在预算内抛出有类型异常`
偶发红（重试预算 310 ms × 2 + 500 ms 的时间断言，机器负载高时超时），单独跑必绿。

### 77.9 明确没做的事

- 本轮**没有**重测 NAS：NAS（`192.168.1.101`）在本轮收尾时**已离线**
  （ping 100% 丢包、445 不可达、Win32 错误 67），`FILESYNC_PROBE_SMB_ROOT`
  指向它时 27 项 SMB 用例红（全是「端点不可达」，不是功能失败）。
  **NAS 相关的真机结论仍以 §59 / §62 / §63 / §74.4 记录的为准**，
  本轮的新改动（UI 层 P/Invoke + 排除规则计数）不触及 NAS 路径。
- `docs/` 下的规范文档仍只读；本轮的 UI 行为调整只改了 `src/**` 与 `tests/**`。
- T4.6 精简 UI 内存与隔离验收仍未重测。

## 78. 应用图标：设计、生成与接线（2026-12-18）

### 78.1 背景

项目此前**没有任何图标资源**：窗口类挂的是系统的 `IDI_APPLICATION`（32512），
可执行文件也没有 `<ApplicationIcon>`。资源管理器、任务栏、Alt-Tab 里
FileSync 长得和随便一个 Win32 程序一样。

### 78.2 设计意图（都来自本项目的真实特点）

1. **两个一模一样的文件夹** —— 产品把 A / B 两端当作「**地位对等**」的两端（README 首句）。
   所以两端**完全相同**（同样大小、同样形状、标签都在左上）。
   ★ 刻意**不做镜像**：镜像会被读成「主目录 → 副目录」，与「对等」相悖。
   （设计过程中先画了镜像版，截图复核时自己否掉了。）
2. **中间两条反向箭头** —— 默认策略是 TwoWay 对等双向同步；
   KeepBoth（保留双方版本）意味着两个方向都要真正走一遍数据，不是单向复制。
3. **箭头画在文件夹之下** —— 箭杆从文件夹背后探出、箭头抵住对面文件夹，
   读起来就是「数据在两端之间来回搬运」。
   （前一版箭头画在文件夹之上，橙色戳在白块上，很脏。）
4. **扁平纯几何、无渐变** —— 与 UI 的零框架 GDI 自绘风格一致。

配色取自 UI 自身的常量：徽章 `#23262E`（深石墨）、文件夹 `#E9ECF1`（与面板灰 `#F7F7F7` 同族）、
箭头 `#D77800`（**UI 强调色** `ColorAccent`）。

### 78.3 产物

- `assets/filesync.svg` —— **矢量源文件**（唯一真相，可编辑）
- `assets/filesync.ico` —— 9 个尺寸（16/20/24/32/40/48/64/128/256），已接进
  `FileSync.Ui.csproj` 的 `<ApplicationIcon>`
- `assets/filesync-<n>.png` —— 各尺寸预览
- `tools/icon/make-icon.py` —— 生成器（Pillow，开发期工具，不参与 .NET 构建门禁）
- `assets/README.md` —— 设计意图、配色来源、重新生成的方法

**SVG 与 PNG 严格同构**：SVG 用的是和 PIL 绘制**同一组图元**
（圆角矩形 + 多边形），不是手工路径 —— 手工路径一旦写死就与实现分家。
校验方式：解析 SVG 的图元用 PIL 重绘，与 `filesync-256.png` **逐像素比对，0 差异**。

### 78.4 .ico 的格式：小的用 BMP、大的用 PNG（故意）

- PNG 压缩体积小（整个 `.ico` 约 55 KB）；
- BMP 是**未压缩像素**，测试侧可以**纯托管**解析
  （ICONDIR → ICONDIRENTRY → BITMAPINFOHEADER → BGRA），
  直接断言「图标里真的有那个品牌橙」—— 不用引 PNG 解码库，也不用跨进程读 GDI。

### 78.5 接线：窗口图标

.NET SDK 的 Win32 资源生成把 `<ApplicationIcon>` 的图标组放在
**RT_GROUP_ICON id=32512**（实测枚举 exe 资源得到 RT_GROUP_ICON id=32512 + RT_ICON id=1..9）——
正好是 `IDI_APPLICATION` 的值。所以窗口图标改成：

```csharp
var icon = LoadIcon(instance, (IntPtr)32512);   // 取本模块的资源
if (icon == IntPtr.Zero) { icon = LoadIcon(IntPtr.Zero, (IntPtr)32512); }  // 兜底，绝不传 NULL
```

★ 这依赖 SDK 的资源 id 行为（**外部假设**），所以配了门禁钉住。

### 78.6 踩过的坑

1. **跨进程读 GDI 图标会崩**：GDI 对象是进程内的，跨进程拿到的 `HICON`
   在本进程 `DrawIconEx` 直接 `AccessViolationException`；
   `LoadImageW` 从「以镜像资源方式加载的 exe」取图标也一样崩。
   ⇒ 只能**在测试进程里直接解析 .ico 的字节**。
2. **BMP 是 BGRA 不是 RGBA**：按 RGBA 读会得到「R=0x00, G=0x78, B=0xD7」这种反的结论，
   一开始以为图标里没有橙色。通道顺序写错，断言就永远红。
3. **缩放后精确色会消失**：64×64 的箭头被抗锯齿混合后，精确的 `#D77800` 只剩 **6 个像素**
   （32×64 那一帧是 0 个）。所以断言改成「品牌橙邻域」
   （R>0x90、0x40<G<0xA8、B<0x60），精确色值改在 **SVG 源文件**里查（那是字面值）。
4. **`ICONDIRENTRY` 字段偏移**：`dwBytesInRes` 在 **+8**、`dwImageOffset` 在 **+12**
   （不是 +4/+8）。写错就是「数据范围不对」。
5. `LoadIcon` / `LoadCursor` 的第二个参数类型从 `int` 改成 `IntPtr` ——
   Win32 签名是 `LPCWSTR`，资源 id 要用 `MAKEINTRESOURCE`（把 id 放进指针低位）。

### 78.7 新增门禁

| 用例 | 抓什么 | 需要桌面 |
|---|---|---|
| `UiWindowStartupTests.可执行文件里有应用图标组` | SDK 改了 RT_GROUP_ICON 的 id → 窗口图标静默变回系统默认 | 是 |
| `UiWindowStartupTests.图标资源里有本项目的强调橙而不是系统默认图标` | 图标资源被换过 / 配色改了 | 否 |
| `UiWindowStartupTests.图标源文件用的是UI强调色` | SVG 源文件的字面色值 | 否 |
| `UiWindowStartupTests.图标资源包含全部需要的尺寸` | 缺尺寸 → Windows 临时缩放、看起来发虚 | 否 |

### 78.8 验收

- 真机截图复核：原生标题栏显示完整标题 **且左侧挂着新图标**
  （16×16 下深色徽章 + 两个白色文件夹 + 橙色箭头，清晰可辨）；
- 真机 UI 脚本（`tools/ui-check/run-ui-check.ps1`）11 项全绿，退出码 0。

### 78.9 门禁

- Build：`dotnet build FileSync.sln --nologo` **11 项目 0 错误 0 警告**
- Test：**1326 项 = 1294 通过 / 32 跳过 / 0 失败**（不设 SMB）
- Format：`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净

## 79. UI 交互与视觉优化方案（专业 UI 设计师视角，2026-12-18）

### 79.1 触发与定位

用户反馈「现在的 UI 太朴素了，交互性不好」，要求**先制定方案**。

**本轮只出方案，不改产品代码**。方案落在 `docs/experiments/21-UI交互与视觉优化方案.md`。

### 79.2 核查方式（不凭印象写方案）

先做**证据化盘点**，再写方案：

| 核查 | 方法 | 结论 |
|---|---|---|
| 配色通道序 | 写脚本按 `COLORREF` 解码 7 个常量 + PIL 采样真机截图像素直方图 | **确认是 bug** |
| 鼠标能力 | grep `WM_MOUSEMOVE` / `WM_LBUTTONDBLCLK` / `WM_RBUTTONDOWN` / `WM_CONTEXTMENU` / `TrackMouseEvent` | **零命中** |
| 焦点可见性 | grep `_region` 全部使用点 | 只有 1 处渲染 |
| 枚举循环 | 读 `UiConfigView` 的 `conflictPolicy` 分支 | 4 值中 3 个「引擎未实现」 |
| 校验错误粒度 | 读 `TaskValidation` 全部 throw 点 | 全是单句 message，**无字段键** |
| 帮助浮层溢出 | **真机启动 UI + F1 + PrintWindow 截图** | **已复现溢出** |
| 滚轮穿浮层 | 对比 `OnLeftButtonDown` 与 `OnMouseWheel` | 滚轮**没有**浮层拦截 |
| 配置草稿丢失 | 逐行追 `_config.Close()` 调用点 | **初稿怀疑不成立**，草稿保留（已更正） |
| GDI 纪律 | 读 `DrawPanel` / `DrawFrame` | **违反自家规范 §4**（每帧建/销 brush） |

### 79.3 三个核心结论

1. **配色常量通道序写错**：GDI `COLORREF` 是 `0x00BBGGRR`（BGR），
   代码当成 `0xRRGGBB` 写。`0xD77800` 实渲为 **#0078D7 蓝**（注释写「强调橙」）、
   `0xE8F0FE` 实渲为 **#FEF0E8 浅粉**、`0x2A2ACD` 实渲为 **#CD2A2A 红**。
   截图采样确认 `#0078D7` 出现 1474 px、`#D77800` 出现 **0** px。
   **后果**：UI 强调色与刚入库的橙色应用图标**不是同一个颜色**，
   且 `assets/README.md:26` 那句「箭头 #D77800 = UI 强调色」目前**不成立**。
2. **任务列表不是列表**：一行被拼成 `"名称   [双向]   空闲   冲突 0   恢复 0"`
   的散文串，无列、无对齐、不可扫读。
3. **鼠标基本是坏的**：只有「点一下选中」+ 滚轮。
   无 hover、无双击、无右键菜单；**所有**真正的操作都绑在键盘上
   （点配置字段只选中，编辑还得再按 Enter）。

### 79.4 方案骨架

四层 + 七期：

- **L1 视觉基线**：`UiTheme` 单一颜色定义源（修通道序）、5 级字号层级、语义色板。
- **L2 信息设计**：任务列表**表格化**（表头/列对齐/状态色点/空状态/列宽纯函数）、
  配置页**字段分组**。
- **L3 鼠标补全**：hover / 双击 / 枚举点击 / 右键菜单 / 全区域滚轮
  （键盘路径全部保留，鼠标是**并行**入口）。
- **L4 表单与浮层**：字段级错误（**需动 Host，契约只加不改**）、浮层遮罩/圆角/真按钮、
  输入框增强、状态栏反馈闭环。

分期：**P1 配色+字号 → P2 列表表格化 → P3 鼠标 → P4 分组+字段级错误 →
P5 浮层 → P6 输入框 → P7 收口**，共约 7 人日。
**最小可行批次 P1+P2+P7 ≈ 2 人日**，即可明显改善观感。

### 79.5 顺手要修的既有缺陷

| ID | 缺陷 |
|---|---|
| B1 | 鼠标滚轮能穿过浮层，滚到底层列表 |
| B2 | `UiAction.Quit` 死枚举 |
| B3 | `UiAction.No` 主画面不可达（补注释） |
| B4 | 四个列表共用一条系统滚动条；日志文件列表另有一套无指示器的滚动 |
| B5 | `DrawPanel`/`DrawFrame` 每帧创建+销毁 brush，**违反自家规范 §4** |
| B6 | 帮助浮层内容溢出到浮层外（真机复现） |
| B7 | 帮助浮层边框是蓝色，与橙色图标冲突 |

### 79.6 边界（方案里已写明）

- 仍然**零 UI 框架**（Win32 + GDI）；不做深色模式；不引入动画/定时器；
- 内存纪律（字体建窗创建一次、`WM_ERASEBKGND` 返回 1、不做全窗双缓冲、
  不持全量清单、绘制路径不拼大字符串）**全部继续遵守**；
- `docs/UI方案-自绘低内存.md` 与 `docs/PRD.md` **只读**，方案是交互层增补。

### 79.7 待用户拍板（3 个产品选择）

1. 强调色统一成橙 `#D77800`（改 UI 适配图标）还是把图标改成蓝 `#0078D7`？
2. 要不要做 P4 的字段级错误（需动 Host 与 IPC 契约，只加不改）？
3. 要不要做鼠标右键菜单（自绘窗口里最费工的一块）？

### 79.8 门禁

本轮**无代码改动**，只新增一份方案文档；Build/Test/Format 门禁不变（仍全绿）。
临时探针目录 `work-uiplan-probe/` 已清理（保留了真机复现的结论）。

### 79.9 门禁与既有 flake 说明（本轮）

- Build：`dotnet build FileSync.sln --nologo` **11 项目 0 错误 0 警告**
- Format：`dotnet format FileSync.sln --verify-no-changes --no-restore` **干净（退出码 0）**
- Test：**1326 项 = 1294 通过 / 32 跳过 / 0 失败**

全量跑里偶发红的两项**都是已登记的既有 flake，与本轮无关**（本轮只改 `.md`，**0 个参与编译的文件被改动**）：

| 用例 | 登记处 | 本轮基线复核 |
|---|---|---|
| `MemoryAcceptanceToolTests.采样器_单点样本的六口径齐全_句柄与线程为正` | §66.6 | **干净 worktree（HEAD，无本轮改动）跑 10 轮同样复现**（`线程数不应为 0`）—— 量具自身在**全量并行负载**下 `CreateToolhelp32Snapshot` 快照里线程数偶发为 0；单跑 5 次全绿 |
| `MemoryAcceptanceToolTests.采样器_连续采样中峰值守卫恒成立_来自单次快照` | §66.6 | 同上，基线 10 轮内复现 |
| `HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去` | §68.4 | 基线 10 轮内复现 1 次（超时型） |

★ **复核方法**（不是"应该没关系"）：用 `git worktree add <tmp> HEAD` 开一个**不带本轮改动**的
干净副本，在里面跑 10 轮全量 —— 上述 flake **在基线上同样复现**。
本轮 diff 里 `.cs/.csproj/.props/.resx/.json` 改动数为 **0**，两棵树的 dll 差异仅为
PE 时间戳与 MVID（路径归一化后仅这些字节不同），行为完全等价。

**未修**：这两个 flake 本轮**没修**（不在本轮范围：一个是量具在并行负载下的
线程快照竞态，一个是监控测试的事件等待时序）。修它们需要单独的增量，
且按项目约定**不得为让门禁变绿去放宽断言或改测量口径**。

## 80. T4.7 P1：配色通道序修复 + 字号层级（2026-12-18）

### 80.1 拍板结果（用户定）

| 议题 | 决定 |
|---|---|
| 强调色 | ✅ **统一成橙色 `#D77800`**（改 UI 去适配图标） |
| 字段级校验错误 | ⏸️ **先不做**，规格转待办（`docs/experiments/21-UI交互与视觉优化方案.md` §11.1，任务计划 T4.8） |
| 鼠标右键菜单 | ⏸️ **先不做**，规格转待办（同上 §11.2） |

### 80.2 修掉配色通道序 bug（方案 §1.1 V1）

新增 `src/FileSync.Ui/UiTheme.cs`：**单一颜色定义源**，颜色一律用
`UiTheme.Rgb(r, g, b)` 构造 —— 通道序（BGR）**只在一个地方写**。

修之前的实渲（真机像素采样确认）：

| 常量 | 注释声称 | 修之前实渲 | 修之后 |
|---|---|---|---|
| `ColorAccent` | 强调橙 `#D77800` | **#0078D7 蓝** | **#D77800 橙** ✅ |
| `ColorSelection` | — | #FEF0E8 浅粉 | 选中行改用 `AccentSoft #FFF2E0` |
| `ColorWarning` | — | #CD2A2A 红 | #8A6D00 深琥珀 |

**修后真机像素采样**：`#D77800` 出现 1391 px（帮助浮层边框，之前是蓝色），
`#FFF2E0` 17355 px（选中行），`#1E7A3C` 433 px（成功状态）。

### 80.3 顺带发现并修掉的两个可读性问题

做配色时按 WCAG 算了对比度，发现**原方案里的颜色也不达标**：

1. **品牌橙当文字不够清楚**：`#D77800` 对白底只有 **3.19:1**（AA 正文要 4.5:1）。
   → 拆成两个：`Accent`（填充/边框/焦点环）与 `AccentText #A85F00`（文字，4.88:1）。
   ★ 确认框里的「[Y] 确认 [N] 取消」原来就是用强调橙画文字的。
2. **「更弱文字」不够弱反而读不清**：原 `#8A94A3` 对白底只有 **3.07:1**。
   → 改 `#6B7280`（4.83:1）。列头也是要读的字，不能放水。
3. **`Info` 蓝** `#1A73E8` 改 `#1668C4`（白底 5.51:1）。
4. **警告色与强调色都是暖色**：初版用 `#B26A00`，但正常视觉下两者对比只有 1.33:1，
   **绿色盲下 1.35:1、红色盲下 1.28:1** —— 分不出来。
   → 改深琥珀 `#8A6D00`：正常 1.54:1 / 绿色盲 1.68:1 / 红色盲 1.35:1，三种视觉下都分得开，
   且当文字对白底 4.92:1、面板底 4.59:1。

### 80.4 字号层级（P1 的另一半）

之前全 UI 只有 3 个字体且**全是 9pt**（`UI 常规 / UI 粗体 / Consolas`），
标题、正文、说明文字一样大。改成 **5 级**（仍**只在建窗 / DPI 变化时创建**，
不违反「字体建窗时创建一次」）：

| 角色 | 字号 | 用途 |
|---|---|---|
| `_fontTitle` | 12pt 粗 | 画面标题（「FileSync — 任务配置」） |
| `_fontHeading` | 10pt 粗 | 区块标题（「配置概要」「当前字段」「概览」） |
| `_fontUi` / `_fontBold` | 9pt | 正文、字段值 |
| `_fontCaption` | 8.5pt | 状态栏快捷键提示 |
| `_fontMono` | 9pt Consolas | 路径、日志、ID |

### 80.5 反馈分级（顺手做）

底栏之前只有「错误 / 非错误」两档，成功提示和普通提示长得一样。
现在：错误 = `Danger` 红、成功 = `Success` 绿、普通 = `Text`。
底栏边框从「浅蓝选中色」改成中性的 `Border`。

### 80.6 新增门禁 `tests/FileSync.Tests/UiThemeTests.cs`（31 项）

- `Rgb构造的颜色解码回来与原值一致`（14 组参数）；
- `强调色渲染出来是橙色而不是蓝色` —— **专门钉住当年那个通道序 bug**；
- `警告色与强调色可区分`（亮度差 ≥1.25:1）；
- `品牌橙当文字不够清楚_所以另有一个文字版`；
- `文字对背景的对比度达WCAGAA`（7 种文字 × 白底）；
- `文字对面板底的对比度也达WCAGAA`（6 种文字 × 面板底）——
  ★ 面板底比白底略暗，「白底刚好达标、面板底不达标」这种卡线最危险，两个底都钉；
- `强调色与应用图标的箭头色一致` —— ★ 把 `assets/filesync.svg` 的 `#D77800`
  与 UI 的 `Accent` **字面钉在一起**，防止两边再次漂移
  （两边各自都没写错时，这种漂移编译期和测试期都发现不了）。

### 80.7 门禁

- Build：11 项目 **0 错误 0 警告**
- Test：**1357 项 = 1325 通过 / 32 跳过 / 0 失败**（+31，来自 `UiThemeTests`）
- Format：干净（退出码 0）
- 真机复核：起真实 Host + UI，截 3 张图（任务列表 / 新建配置 / 帮助浮层），
  像素采样确认强调色已是橙色。

### 80.8 未做（本轮范围外）

- P2 起的任务列表表格化等：见方案 §5 分期表。
- 两个推迟项（字段级错误、右键菜单）：规格见方案 §11，任务计划 **T4.8**。

---

## 81. T4.7 P2：任务列表表格化（2026-12-18）

> 承接 §80（P1）。方案见 `docs/experiments/21-UI交互与视觉优化方案.md` §3.2（L2 信息设计）。

### 81.1 背景：任务列表本来是「散文串」

修之前一行任务是这么拼出来的：

```
ui-check-task   [双向]   空闲   冲突 0   恢复 0
```

三个空格拼起来的**散文串** —— 列不对齐、不能扫读、任务名一长就糊成一团，
数字列（冲突/恢复）左对齐、位数不同时根本数不清。也没有表头，
用户不知道第 4 个字段到底是「冲突」还是别的什么。

### 81.2 做法

**1）列布局抽成纯函数（`src/FileSync.Ui/UiTaskColumns.cs`，新增）**

- 6 列：`名称 / 方向 / 状态 / 冲突 / 恢复 / 上次扫描`；
- 列宽按「可用宽度 + DPI 缩放百分比」算，**名称列拿剩下的全部宽度**（固定列不随窗口变宽）；
- 窄窗口按**固定顺序丢列**：`上次扫描 → 恢复 → 冲突 → 状态 → 方向`；
  ★ **名称列永不丢**（任务名是这个列表里最重要的信息）；
- 数字列（冲突 / 恢复）**右对齐** —— 数字扫读靠右对齐，不靠空格。

抽成纯函数的意义：以前这些规则只能靠「起窗口 + 截图 + 人眼看」，
而人眼看不出「640px 时到底丢了哪一列」。现在能离线穷举断言。

**2）绘制层（`Win32Window.cs`）**

- `DrawTaskListHeader`：表头固定顶部不随内容滚动，`_fontCaption` + `Faint` 弱一档
  （它是标签不是内容），下边一道 `BorderStrong` 线；
- `DrawTaskRow`：每列落在自己的列边界里，`DT_END_ELLIPSIS` 截断**不换行**（一行一任务，行高固定）；
- `DrawTaskStateCell`：状态列 = **色点 + 文字**，色点占固定子宽度（14px @96DPI），
  文字从它右边起 —— 同列所有状态文字左边界对齐，扫读时眼睛不用重新找位置；
- `DrawEmptyTaskList`：空状态不再是「一行灰字」，而是**图标 + 主标题 + 副标题 + 操作提示**居中一块。
  图标用 GDI 矩形拼（方框 + 箭头），**不用 emoji 字体**（本机缺字会变豆腐块），也不引图片资源；
- 选中行：橙系浅底 + 左侧 **3px 强调条**（`ColorAccent`）。强调条是**颜色之外的第二条线索**，
  色觉障碍用户也看得出选中哪一行。它占掉的宽度算进名称列左边界，不会压到任务名上。

**3）状态色点语义（`StateBadge`）**

「颜色不是唯一线索」—— 在干活用**实心 `●`**、空闲/暂停用**空心 `○`**，
不管分不分得清橙/琥珀/红，都能看出「在忙」和「没在动」。三种线索叠加：字形 + 颜色 + 文字。

| 状态 | 字形 | 颜色 |
|---|---|---|
| Starting / Scanning / Planning / Executing | `●` | `Accent`（品牌橙，填充色不是文字色） |
| Recovering | `●` | `Warning`（深琥珀，§80.3 已验证三种色觉下与橙可区分） |
| Failed | `●` | `Danger` |
| Idle / Paused | `○` | `Muted` |

### 81.3 坑：表头吃掉一行，四处都要跟着改（漏一处就是真 bug）

表头固定在顶部 ⇒ 它**真的占掉一行高度**。凡是按「可见行数」算的地方全部要减 1，
这里一次改齐（新增 `UiLayout.TaskDataRows` / `HasTaskListHeader`）：

| 位置 | 不改会怎样 |
|---|---|
| `DrawTaskList` 数据行循环 | 最后一条任务画到列表区外面（看不见） |
| `EnsureTaskSelectionVisible` | 最后一条能选中但滚不进可视区 |
| `OnLeftButtonDown` 命中测试 | **整列点击错位一条**（点表头 → 选中第 0 条，点第 0 行 → 第 1 条） |
| `UpdateScrollBar` 的 `page` | 滚动条 thumb 大小与实际可视行数不符 |

★ **不能直接改 `UiLayout.PageSize`**：它是任务列表 / 配置字段 / 日志行 / 完成项**四个列表共用**的，
只有任务列表有表头。所以只给任务列表加了 `TaskDataRows`，其余三处继续用 `VisibleRows`。

列表区窄到只放得下一行（`VisibleRows == 1`）时**不画表头** —— 那种情况下任务比表头重要。

### 81.4 坑：DPI 与缩放百分比差一个因子 96 —— 真机整面全黑

`UiTaskColumns.Compute(width, scalePercent)` 的参数是**百分比**（100 = 96 DPI），
而窗口里的 `_dpi` 是**DPI 值**（96 / 120 / 144）。第一版直接传了 `_dpi`，
于是在 96 DPI 下 `96 < 100` → 抛 `ArgumentOutOfRangeException`。

后果比预想的严重：异常从 `WM_PAINT` 里逸出 → `EndPaint` 没跑 →
窗口**永远没完成一次绘制** → PrintWindow 截出来的是**整面 (0,0,0) 纯黑**。

更难看的是**当时的信号**：

- 全量单测 1400 项**全绿**（没有一条覆盖「96 DPI 走一次绘制链路」）；
- 构建 0 错 0 警、format 干净；
- 只有真机脚本在**第 12 步（step 5）** 红，而且报错文案是
  「maxTransferConcurrency updated to 2」—— 看起来像配置页字段导航坏了，与列表毫无关系。

定位方法（值得复用）：把「疑似坏掉那一刻的截图」按像素直方图统计，
发现 `06-tasklist-one.png` **1100×720 全是 (0,0,0)**；再把同一脚本跑到干净 HEAD 上
截图正常（底色 `#F7F7F7`/`#FFFFFF`） ⇒ 确定是本轮引入，不是脚本 flake。

修法：换算只写一次（`DpiToScalePercent`），并补两条门禁
`常见DPI缩放百分比都能算出布局` + `真实DPI下明细区宽度能算出不越界的列`，
把「96 DPI 这个最常见入参」锁在纯逻辑层 —— 不必起窗口也能红。

### 81.5 顺带收掉一处重复定义

`StateText` / `DirectionText` 原来在 `Win32Window` 里有一份、列表行还要再写一份，
而且**两边措辞不一致**（详情区 `A → B` 带空格、列表行 `A→B` 不带）。
现在只有 `UiTaskColumns` 一份实现（方向列窄，用不带空格的 `A→B`），
`Win32Window` 的私有方法改成**转发**。改措辞时不会再漏一处。

### 81.6 新增门禁 `tests/FileSync.Tests/UiTaskColumnsTests.cs`（45 项）

- `宽窗口下所有列都在且不重叠`（1100/820/1600）；
- `名称列在任何宽度下都不会被丢掉`（1100/640/400/240/100）；
- `窄窗口按固定顺序丢列` —— 从 2000px 扫到 100px，按「存活宽度阈值」反推丢列顺序，
  断言它等于设计意图（断言顺序而非某个具体宽度下的结果，后者会随列宽常量调整而失效）；
- `窗口变宽只加宽名称列`；`数字列右对齐而文字列左对齐`；`高DPI下列宽按比例放大`（120/144/192）；
- `状态色点的字形区分在忙与闲着`（8 个状态穷举）；`干活中的状态用品牌橙`；
  `恢复失败空闲分别是琥珀红灰`；`每个状态都有不重名的中文名`
  （两个状态映射到同一句话 = 色点成了唯一线索，不允许）；
- `扫描时间格式固定` —— `MM-dd HH:mm`，长度固定 11，**不随区域设置变**
  （列宽是按这个格式算的，格式一变就把列撑爆或截断）；
- `表头占掉一行数据行` / `只放得下一行时不画表头` / `刚好两行时表头出现且仍有一条数据行` /
  `数据行数永远至少一条`；
- `常见DPI缩放百分比都能算出布局` + `真实DPI下明细区宽度能算出不越界的列`（§81.4 的回归）；
- `非法参数被拒绝`（负宽度、百分比 < 100）。

### 81.7 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1405 项 = 1373 通过 / 32 跳过 / 0 失败**（+45，来自 `UiTaskColumnsTests`） |
| Format | 干净（退出码 0） |
| 随机模型 | 40 种子 **40 通过 / 0 失败** |
| 真机 UI 脚本 | `tools/ui-check/run-ui-check.ps1` **19 项全 PASS**（`ALL UI CONFIG CHECKS PASSED`） |

真机截图结构性复核（像素直方图，**不靠肉眼**）：

- 表头下边线 `#CDD4DE` 出现在 y=78、横跨 822px；
- 选中行强调条 `#D77800` 落在 x=270–272、y=79–100 —— 正好**一个行高 22px**，
  且紧贴表头线下方 ⇒ 表头 + 数据行的层级关系与设计一致。

### 81.8 未做（本轮范围外）

- P3–P7（鼠标补全 / 字段分组 / 浮层专业化 / 输入框增强 / 收口）：见方案 §5 分期表；
- 两个推迟项（字段级校验错误、鼠标右键菜单）：规格见方案 §11，任务计划 **T4.8**。
- 本轮的截图是**人工/像素复核材料**，不是像素断言基线（与 P1 口径一致）。

---

## 82. 修「UI 经常连不上 Host」（2026-12-18）

> 触发：用户反馈「经常在调试的时候出现 UI 连不上 Host」，并追问记录里有没有解决办法。
> **查过了：`docs/` / WORKLOG / 已知限制 / 使用手册 全都没有这一条**——这是空白，不是漏读。

### 82.1 先定位：三种情况报错一模一样

UI 只有一条数据通路：命名管道，默认名 `FileSync.Host.<用户 SID>`，
**UI 与 Host 各自算一遍**（UI 只能依赖 `Abstractions`，拿不到 `SessionHost`）。
实测复现（`work-pipe-diag/`，已清）：

| 场景 | 实测结果 |
|---|---|
| Host 用 `--pipe MyDebugPipe`，UI 用默认名 | `连不上 Host（管道 FileSync.Host.S-1-5-21-…-1001）：The operation has timed out.` |
| Host 根本没起 | **同上，一字不差** |
| 管道名拼错 | **同上，一字不差** |

★ 这就是「经常提示连不上」的体感来源：**三种完全不同的原因，报错完全相同**，
而最常见的那种（只给一边 `--pipe`）会被误判成「Host 没起来」，于是去查一个没坏的东西。

顺便排除掉的（都实测过，**不是**原因）：
UAC 提权**不影响**管道名（提权前后 SID 完全相同，elevated 客户端连非提权 Host 也 `CONNECT_OK`）；
并发多调用没问题（4 个并发全成功，短连接串行 accept 能顶住）。

### 82.2 挖出两个真缺陷

**缺陷 1：「已就绪」是假的。** `IpcCommand` 在调 `RunAsync` **之前**就打印
「IPC 服务已就绪」，而管道要到 `RunAsync` 里才 `new NamedPipeServerStream`。实测：

```
IPC 服务已就绪：管道 Dup1（Ctrl+C 退出）        ← 先说了这句
Unhandled exception. System.IO.IOException: 所有的管道实例都在使用中。
   at FileSync.Host.Ipc.SessionHost.RunAsync ... line 196
```

**缺陷 2：异常分类漏了一种，于是直接崩。** `SessionHost` 只 catch
`UnauthorizedAccessException`（转成「可能已有同名管道」这句人话），
而「名字已被占用」实际抛的是 **`IOException`（`ERROR_PIPE_BUSY` 231）**，
于是**未处理异常、只剩英文堆栈**，那句友好提示根本没机会出现。
这对应调试时的另一半：**上一轮的 Host 没退干净**，新 Host 起来就崩，
崩之前还打了假的「已就绪」，UI 连谁都不对。

### 82.3 修法

**Host 侧**

- 抽出 `SessionHost.CreateServer(pipeName)`：建管道 + 统一异常翻译；
  `RunAsync` 新增重载接受一条**预先建好**的流；
  `IOException`/`ERROR_PIPE_BUSY` 由 `IsPipeNameInUse` 认出来 → `InvalidOperationException`（人话）；
- `IpcCommand` **先** `CreateServer`，成功之后**才**打印「已就绪」；
  失败退**退出码 6**（EndpointUnavailable，与「NAS 掉线」同类）。实测第二个 Host：

  ```
  EXIT=6
  错误[endpoint_unavailable]：命名管道 'DupX' 已被另一个 FileSync.Host 占用。
  先结束那个进程（tasklist | findstr FileSync.Host），或给两边都加 --pipe <不同的名>。
  ```

**UI 侧**

- `HostBridge.DescribeConnectFailure`：连不上时把**实际尝试的管道名** + 该执行的命令
  一起说出来（默认名 vs 显式 `--pipe` 给不同提示）；
- `Win32Window.ReconnectIfUnavailable`：窗口拿回焦点（`WM_SETFOCUS`）时，
  若上次是错误态就**自动重试一次**。配置页有未保存修改 / 新建未保存时**不碰**（草稿优先）。

★ 为什么用焦点而不是轮询：`docs/UI方案-自绘低内存.md` §4 明确「无 hover 动画、**无定时器**」。
焦点事件正好就是「人回到窗口」那个该重试的时刻，空闲 CPU 仍是 0，也不会在编辑时偷刷新。

### 82.4 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1410 项 = 1378 通过 / 32 跳过 / 0 失败**（新增 5 项管道用例） |
| Format | 干净 |
| 随机模型 40 种子 | 40 通过 / 0 失败 |
| 既有真机脚本 `run-ui-check.ps1` | 19 项全 PASS |
| **新增**真机脚本 `run-ui-reconnect.ps1` | 6 项全 PASS |

新增单测（`UiHostPipeTests.cs`，+5）：
`连不上时的错误包含管道名和解决方法`、`默认名连不上时提示先确认Host在跑`、
`同名管道起第二个Host_给出可读错误而不是崩溃`、`CreateServer建出的管道可以服务_取消后不挂住`、
`CreateServer拒绝非法管道名`。

### 82.5 真机重连验收（`tools/ui-check/run-ui-reconnect.ps1`）

顺序照真实的调试顺序来：**先起 UI（Host 没跑）→ 起 Host → 只切焦点、不按 F5**。

判据用**像素**而不是「窗口还在」——错误文案是 `Danger #C0392B`，正常画面里不出现这个颜色：

```
danger pixels before host     = 657
danger pixels after focus-back = 0
```

★ **校准过这条测试真能分辨**：把同一脚本跑到**修之前**的代码上，
`danger pixels after focus-back = 500` → **FAIL**。所以它不是空转。（WORKLOG 里记这一条，
是因为写第一版时它「在旧代码上也通过」—— 那版用 `N`/`Esc` 做证据，
而空列表上 `Esc` 就是退出，把「重连失败」和「我把它按关了」混成了同一个现象。）

顺带记两个脚本坑：
- **PowerShell 5.1 读无 BOM 的 UTF-8 会按 ANSI 解析**，中文字符串直接语法错误 ——
  新脚本必须带 BOM（`run-ui-check.ps1` 本来就有，我第一版漏了）；
- `Add-Type` 里要用 `System.Drawing.Bitmap` 时得显式 `-ReferencedAssemblies System.Drawing`。

### 82.6 文档

- `docs/使用手册.md` §11.1「UI 提示『连不上 Host』」——面向使用者的排查表 + 三条规则；
- `docs/已知限制.md` §10 ——面向维护者的行为边界：不自动探测 Host、重连靠焦点、
  同一管道名只能有一个 Host。

### 82.7 没做的事

- **UI 不会自己找到 Host**：不做「枚举所有 `FileSync.Host.*` 管道挑一个连上」——
  那等于「连到一个不知道是谁的 Host」，与「只跟自己那个 Host 说话」的数据安全前提冲突。
  已写进已知限制 §10.1。
- 没加后台轮询（§4 纪律），也没给重连加退避/上限——单次焦点事件只发一条 IPC，无可退避。

---

## 83. 单实例 Host + 后台进程可辨认（UI 重构第一步）（2026-12-18）

> 背景：用户要求「UI 和后端打包成一个整体、统一运行」「Host 只能起一个」「后台进程名要
> 能一眼认出、能在 Windows 任务管理器里方便停掉」。
>
> 本刀只做**地基**（单实例 + 可辨认），A/B 双列主界面与抽屉在 §84 起。

### 83.1 先量清楚：任务管理器到底按什么显示名字

实测（`work-probe/`，已清）：

| 启动方式 | 任务管理器「名称」列 |
|---|---|
| `dotnet FileSync.Host.dll ipc serve` | **`dotnet`** ← 认不出来 |
| `FileSync.Host.exe ipc serve` | `FileSync.Host` |
| 进程有主窗口时 | 显示**窗口标题**而非 exe 名 |

结论两条，都很硬：
1. 名称列取自 **exe 文件名或主窗口标题**，**运行期无 API 可改**（`ProcessName` 来自文件名）；
2. 照 README 用 `dotnet …dll` 起服务时，任务管理器里根本找不到 `FileSync` —— 这就是
   「找不到后台进程」的真实原因，不是用户不会看。

★ 这与「单 exe 分流」有张力：分流后 UI 与 Host 共用一个 exe 名。解法见 §83.4。

### 83.2 单实例：命名 Mutex，不是文件锁

`src/FileSync.Host/Ipc/SingleInstanceGuard.cs`。

- 名字 **由 `SessionHost.DefaultPipeName()` 推导**（`Local\<默认管道名>.Single`），
  刻意**不再算一遍 SID**：锁与管道必须一一对应，两处各算迟早漂移成
  「抢到锁但管道名属于别人」这种没法解释的状态。
- 选 Mutex 不选文件锁：进程被强杀（任务管理器结束任务 / 崩溃）时句柄随进程消失，
  **不留需要人工清理的残留**。实测强杀后立刻能重启，见 §83.5。
- `ipc serve` 在建管道**之前**抢锁；抢不到 → **退出码 0**（不是错误码，是「已经有在跑」）
  + 一段人话。实测第二个实例**即使换了管道名**也被挡（它抢的是进程级锁）。

### 83.3 踩到并修掉的坑：Win32 Mutex 是可重入的

第一版 `TryAcquire` 直接 `new Mutex` + `WaitOne(0)`。测试 `已持有时第二次抢不到` **红了**：
**同一个线程**再 `WaitOne` 会成功并累加计数 —— 于是同进程内第二次调用**静默拿到第二把锁**，
把「本机只有一个 Host」这个保证变成谎言。

生产上每进程只抢一次，本来碰不到；但一个「保证」如果测不出来就是假的。修法：
加进程级标志 `_acquiredInThisProcess`（`Interlocked.CompareExchange`），
让 `TryAcquire` 成为真的一次性语义；抢不到时把标志退回（否则一个「先探一下」的调用
会把本进程永久锁死），`Dispose` 时也退回。

★ 顺带说明：这个坑**只有写测试才挖得出来**。手工点两次图标永远是两个进程，看不出问题。

### 83.4 可辨认性：三层，且不破坏内存纪律

| 层 | 做法 | 解决什么 |
|---|---|---|
| 1 | 后台进程拥有**隐藏主窗口**，标题 = `FileSync 后台同步服务` | 任务管理器「名称」列显示它而不是 `FileSync.exe` |
| 2 | 托盘图标 + 右键「打开主窗口 / 退出 FileSync 后台服务」 | 不用去任务管理器翻找 |
| 3 | **仍然产出 `FileSync.Host.exe`** | 任务管理器里那个就叫 `FileSync.Host`，跟 UI 名字不混 |

退出走已有的 IPC `Shutdown` 命令（干净收尾），不是 kill。

### 83.5 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1417 项 = 1385 通过 / 32 跳过 / 0 失败**（+7 单实例用例） |
| Format | 干净 |
| 真机：第二个 Host（换管道名） | 退出码 0 + 「已经有一个…在运行」，**不崩、不建管道** |
| 真机：强杀后重启 | `taskkill /F` 后立刻能起，**无残留锁** |

新增 `tests/FileSync.Tests/SingleInstanceGuardTests.cs`（7 项）。
其中「锁名由默认管道名推导」「锁名带 SID」两条是**防漂移**的：
将来谁改了默认管道名而忘了锁名，会在这里红。

### 83.6 没做的事（后续）

- 托盘图标与隐藏主窗口本体（§83.4 第 1/2 层）—— 要在 UI 侧重做窗口骨架时一起落，
  否则做两遍；
- 单 exe 分流（一个 `FileSync.exe` 按参数分饰两角）—— 依赖上面的窗口壳；
- **A/B 左右双列主界面 + 右侧抽屉 + 真控件（下拉框/复选框/筛选框）** —— 下一刀。

> 本节的遗留项已收进 [`docs/待办清单.md`](docs/待办清单.md) #1–#3。

---

## 84. A/B 双列「同一文件左右对齐」的数据层（2026-12-18）

> 用户原话：「同步文件 A 和 B 应该按照左右两列进行布局…更能体现出哪个进行了同步」
> 「双列是同一文件左右对齐，要加上次同步时间、方向」。
>
> 本刀只做**行的文本与筛选**（纯函数，可在无窗口机器上穷举断言）。
> Win32 绘制与抽屉在 §85。

### 84.1 数据源是现成的，不用新建存储（先说清楚这一点）

| 要显示的 | 来自 | 状态 |
|---|---|---|
| 左右两列的大小 | `PreviewEntry.LengthA / LengthB` | 已有 |
| 左右两列的时间 | `PreviewEntry.ModifiedA / ModifiedB` | 已有 |
| 中间方向箭头 | `PreviewEntry.Category` 推导 | 已有 |
| 哪些被排除了 | **`PreviewCategory.Excluded`**（枚举里本来就有） | 已有 |
| 上次同步时间 / 任务方向 | `TaskSummary.LastCompleteScanAtUtc / Direction` | 已有 |

★ 关键发现：`PreviewCategory` 里**本来就有 `Excluded`**，注释还写着
「必须如实列出来：用户得看见『这些我跳过了』」—— 与用户诉求完全一致，
所以「哪些被排除了」不需要新增任何东西。

### 84.2 方向必须按**行**推，不能按任务设置推

任务是 `TwoWay` 不代表这一行要双向同步：一个「只在 A 侧存在」的文件，这一轮实际动作是 A→B。

- `OnlyOnA` → `-->`；`OnlyOnB` → `<--`；
- **`Different` / `Conflict` → `<->`（标成冲突，不猜方向）**。

★ 为什么 `Different` 不选一个方向：往哪边走取决于冲突策略（KeepBoth 两边都留、
以 A 为准覆盖 B）。硬选一个就是在猜，而猜错的代价是**用户以为文件保持了他想的那个版本**。
把决定权留给人 / 留给 Host。

### 84.3 写测试时挖出的真 bug：选「全部」反而筛出 0 条

`Matches` 第一版直接把 `filter.Category` 和行状态做字符串比较，
于是下拉框选「全部」（字面量 `"全部"`）时**没有任何一行等于它** → 全被筛掉 →
「一打开窗口就空白」。

修法：把 `"全部"` 抽成 `UiFilePair.AllStates` 常量，
`Matches` 与 `IsActive` 与下拉框首项**共用同一个来源**。
这类 bug 的根因永远是同一件事：同一个语义在两处各写一个字符串字面量。

### 84.4 其他刻意做的取舍

| 取舍 | 理由 |
|---|---|
| 0 字节 ≠ 不存在（`0 B` vs `—`） | 否则用户把「空文件」误读成「缺失」，以为同步漏了东西 |
| 缺失侧时间是 `—`，不是 1970 | 假时间比没有时间更误导 |
| 时间是**本地时间** | 用户比较两个文件新旧，看 UTC 会算错 |
| 箭头只用 ASCII（`-->` `<--` `<->` `=`） | 中文字体缺箭头字形时 `←` 会变方块；语义由状态文字承担 |
| 状态文字不靠颜色单独表达 | 色盲用户和截图里都要能读出来 |
| 被排除的行**照样列出**并标注「已排除」 | 从列表消失就没法确认「我那条规则到底生效了没有」 |
| 空筛选 = 显示全部 | 见 §84.3 |

### 84.5 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1450 项 = 1418 通过 / 32 跳过 / 0 失败**（+33） |
| Format | 干净 |

新增 `src/FileSync.Ui/UiFilePair.cs`、`tests/FileSync.Tests/UiFilePairTests.cs`（33 项）。
其中「筛选选项覆盖全部状态」是防漏项的：`CategoryOptions` 由
`Enum.GetValues<PreviewCategory>()` 生成，将来枚举加一项，下拉框自动跟上。

### 84.6 没做的事

- **逐文件历史台账**（「历史上一共同步过哪些文件、各自什么时候」）：
  现有 `PreviewEntry` 描述的是**这一轮预览时两侧的差异**，不是「同步完成后的台账」；
  Host 重启或运行记录被清理后 `.jsonl` 会被删。要做历史需要新设计存储 + 清理策略，
  且 10 万文件规模下会压内存预算 —— 单独一刀评估，不混进布局改动。

> 已记为 [`docs/待办清单.md`](docs/待办清单.md) #5。
- Win32 绘制、抽屉、真控件（下拉框/复选框/筛选框）→ §85。

---

## 85. 主界面双列布局的几何（2026-12-18）

> 承接 §84（行文本与筛选）。本刀只算**矩形**，不画。

### 85.1 与旧布局并存，不改旧的

`UiLayout` 描述旧形状（左侧统计抽屉 + 右侧列表），1400+ 测试与绘制代码依赖它。
新主界面形状单独一个 `UIFilePairLayout`，两者并存：
任务列表继续用 `UiLayout`，文件双列用新的。**没有改旧结构的一个字节。**

新形状：

```
┌──────────────────────────────────────────────────────────┐
│ 工具条：任务名 · 上次同步 · 筛选框 · [详细]               │
├────────────────────┬───┬─────────────────────────────────┤
│ A 侧               │ → │ B 侧                            │
├────────────────────┴───┴─────────────────────────────────┤
│ 底栏                                                      │
└──────────────────────────────────────────────────────────┘
```

★ 抽屉**不占常驻宽度**：默认收起，展开时从右侧覆盖。这样「主界面只放主要信息」
不会因为一条常驻侧栏把双列挤窄 —— 而挤窄正是「左右对齐」失效的开始。

### 85.2 每条测试都在钉一个具体的失效方式

这一组的重点不是「正常尺寸算得对」（那种测试挡不住 §81 的全黑窗口），
而是把**会出事**的边界逐条钉住：

| 测试 | 钉住的失效 |
|---|---|
| `极端DPI不抛异常`（0 / 1 / -1 / 100000） | §81：算布局抛异常 → 逃出 `WM_PAINT` → `EndPaint` 没跑 → **窗口纯黑** |
| `极小窗口不出现负几何`（1×1 / 0×0 / 负数） | `FillRect` 画到客户区外 |
| `两列等宽` | 「左右对齐」本身——两列不等宽就是假的 |
| `横向不重叠也不留缝` | A 右边界必须 = 传输带左边界，否则中间出现一条白缝 |
| `底栏贴底` | 最后一行像素没主 → 窗口底部一条白边 |
| `可见行数不超出行区` | 最后一行被画到底栏上 |
| `负数行号安全` | 调用方算错下标时画到窗口外 |
| **`DPI语义是绝对值不是百分比`** | **§81 的直接根因：两种口径混用** |

### 85.3 又抓到一个「差不多」的坑

`DPI语义是绝对值不是百分比` 第一版**红了**：我写的
`Math.Max(96, dpi) / 96.0` 收到 100 时得到 1.041（4% 放大），而不是视同 96。

这正是一个人不会注意到、但会与旧代码行为不一致的地方 —— 4% 看起来「差不多」，
而 `.NET` 的 DPI 值在 125% 缩放下是 **120**（不是 125），100 根本不是合法 DPI。
已显式把 `100` 归一到 `96`，并在注释里写清「本类只认绝对 DPI」。

### 85.4 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1490 项 = 1458 通过 / 32 跳过 / 0 失败**（+40） |
| Format | 干净 |

### 85.5 还没做的事

- **Win32 绘制**（把这两列真的画出来）—— 下一刀，改 `Win32Window.cs`；
- 右侧抽屉的开关与内容；
- 真控件（筛选下拉框 / 复选框）；
- 单 exe 分流 + 托盘 + 隐藏主窗口（§83.4 的第 1/2 层）。

---

## 86. 主界面 A/B 双列真正画出来（2026-12-18）

> 承接 §84（行文本）与 §85（几何）。本刀把它画到屏幕上，并在真机上验证。

### 86.1 数据通路：先确认这条路存在

`GetPreviewPage(RunId, …)` 要 `RunId`，而 **Host 侧没有「查某任务最近一次预览」的接口**
（核查 `IpcRunContracts` / `SessionHost`）。所以 UI 想显示文件，**只能自己发起一次预览**。

新增 `HostBridge` 旁边的 `HostPreview`：`Start(taskId)` → `LoadPage(runId, …)`。
预览是只读的（`IpcRunKind.Preview`），F5 重发不改动任何文件。

用探针对真 Host 验过（`work-prev/`，已清）：四种分类一次到位 ——
`only-a.txt` → `-->`、`only-b.txt` → `<--`、`diff.txt` → `<->` 冲突、`same.txt` → `=`，
缺失侧显示 `—`。

### 86.2 拆文件而不是往 3000 行里再塞一个画面

`Win32Window` 改成 `partial`，新画面放 `Win32Window.FilePair.cs`。
理由不是好看：这个类已经 3000+ 行，再塞一整个画面，review 时看不出「这次改了什么」。

### 86.3 三个「编译过、测试绿、真机不对」的坑

**坑 1：`ReloadFiles` 从来没被调用。**
方法写好了、编译通过、40 项几何测试全绿 —— 但没有任何一处调用它，
于是 `_files` 永远停在 `Unavailable("正在分析差异…")`：**骨架画出来了，数据永远是空的**。
真机上表现就是「白底、有多行表头、零条数据」。
提示：新写的 `Reload*` 方法一定要在进入画面和刷新处各接一次。

**坑 2：`Limit` 被算成一个与窗口无关的数。**
第一版在 `ReloadFiles` 里**又重算了一遍** `UIFilePairLayout`，还用拼出来的宽高去算：
```csharp
var limit = UIFilePairLayout.Compute(colA + transfer + colB,
    rowsHeight + toolbar + header + actionBar, _dpi).VisibleRows;  // ✗
```
结果明明能放 27 行，却只取到 2 条。`_pairLayout` 本来就是权威，
直接用 `_pairLayout.VisibleRows` —— **重复计算几何只会制造第二个真相**。

**坑 3：Enter 的语义被我改掉了，旧真机脚本立刻红。**
`Enter` 原本 = 打开配置。我把它改成 = 进文件双列（用户要的主屏），
于是 `run-ui-check.ps1` 的 step 4 直接失败（`maxTransferConcurrency updated to 2`）。

★ 这条要记住的是**失败信息在撒谎**：脚本报的是「并发数没更新成 2」，
真因却是「Enter 现在进的是另一个画面，压根没到配置页」。
与 §81 那次全黑窗口报「并发数」是同一类现象 ——
**真机脚本的断言名往往会指错地方，先看截图/画面状态再改代码。**

处分决定：保留新语义（主屏理应是文件双列），把配置改到 `E`，
并**同步更新旧脚本**说明为什么按 `E`。不这么做就等于留一个「脚本绿但产品意图没落」的假象。

### 86.4 真机验收：判据从「有橙色」升级到「每行都对」

新脚本 `tools/ui-check/run-ui-pair.ps1`。它经历过一次自我修正：

- 第一版只断言 `accent 像素 > 20`。**这个判据是假的** ——
  一屏里只有工具条有橙色也会通过。第一次跑结果是 `accent=0`（真失败），
  改完以后再跑通过，但那个判据仍然证明不了「数据行画出来了」。
- 现在按 22px 行高切带，要求**至少两带**里有方向色/冲突色。实测：

```
row bands: 71 | 68 | 51 | 14 | 0 | 0 | 0 | 0
```

前 4 带有色 = 4 个文件 —— 与 Host 返回的 4 条差异**数量与顺序都对得上**。
其余断言还包含：背景不能是黑（`white > 1000` 且 `black < 一半`）、
表头下划线（`BorderStrong > 100`）、抽屉展开后仍能渲染。

顺带记两个 PowerShell 坑（已写进 `tools/ui-check/README.md`）：
- 新脚本必须带 **UTF-8 BOM**，否则 5.1 按 ANSI 解析，中文直接语法错误；
- `Add-Type` 里用 `Bitmap` 要 `-ReferencedAssemblies System.Drawing`；
- `Add-Type` 里**不能调用同类里其它 P/Invoke 的封装方法**（`Print`），
  要用底层导入名（`PrintWindow`）。

### 86.5 交互：抽屉与筛选

| 操作 | 行为 |
|---|---|
| `Enter`（任务列表） | 进 A/B 双列主界面 |
| `E`（任务列表） | 编辑配置（原 Enter 的行为） |
| `Tab` | 开关右侧详细配置抽屉（覆盖层，不挤窄双列） |
| `←` / `→` | 筛选下拉框循环（真枚举，不是假按键） |
| `空格` | 切换「隐藏已排除」 |
| `F` | 进入筛选输入态（独占键盘，`Enter` 生效 / `Esc` 丢弃 / 退格可改） |
| `F5` | 重新发起预览 |
| `Esc` | 先收抽屉，再回任务列表 |

★ 预览是 Host 异步算的，而规范 §4 禁止定时器，所以「算完没有」靠**用户按键**去探：
操作窗口时数据自然到位，不操作时 CPU 仍是 0。取到数据后该分支不再发 IPC。

### 86.6 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1490 项 = 1458 通过 / 32 跳过 / 0 失败** |
| Format | 干净 |
| 真机 `run-ui-check.ps1`（配置流程） | **全 PASS**（Enter→E 已同步） |
| 真机 `run-ui-pair.ps1`（双列主屏） | **全 PASS**，row bands 前 4 带有色 |

### 86.7 还没做

- 单 exe 分流 + 托盘 + 隐藏主窗口（§83.4 第 1/2 层）；
- 逐文件历史台账（§84.6，需单独评估存储与内存）；
- 抽屉里的**可编辑**控件（当前是只读展示 + 指向配置页）。

> 本节的遗留项已收进 [`docs/待办清单.md`](docs/待办清单.md)：
> 单 exe 分流 / 托盘 / 隐藏主窗口 = #1–#3，抽屉可编辑 = #4，历史台账 = #5。

---

## 87. 待办清单落库（2026-12-18）

> 触发：用户问「还有哪些没做，记下来」。

### 87.1 为什么单独建一份

这些遗留项原本散在四个地方：
`WORKLOG` §83.6 / §84.6 / §86.7、`docs/任务计划.md` 的 T4.8、
`docs/待开发-UI完整画面.md`、`docs/已知限制.md` 的十几节。
**散着就等于没有** —— 没人能把它们一次看全，包括我自己。

新建 [`docs/待办清单.md`](docs/待办清单.md)，22 条，分三级：

| 级别 | 含义 | 条数 |
|---|---|---|
| P1 | 用户明确要过、且是本轮重构的直接缺口 | #1–#6 |
| P2 | 用户明确要过但同意推迟 | #7–#8 |
| P3 | 历史遗留，与 UI 重构无关 | #9–#22 |

每条写四件事：**要什么（引用户原话）→ 现状 → 为什么没做 → 怎么做**。
另附一节「本轮已确认**不需要**做的」，记下来是防止以后有人（包括我）再提一遍。

### 87.2 整理时新发现的一条：#6

写清单时顺手核对了 README §3，发现一条以前没在意的事实：

> **排除规则在判定层生效，不在扫描层**：被排除的文件仍会被扫描并计算哈希，
> 只是在三方判定时等价于「不存在」；在 NAS 上这会多花一些扫描时间。

这直接冲淡本轮 UI 的承诺：主界面会把它们标成「已排除」（看起来像跳过了），
但**扫描与哈希照做一遍**。用户加排除规则的动机往往就是「别碰这些东西」，
而实际是「碰了但不算数」—— 在 NAS 上排除了大目录也不会更快。

★ 记这条的意义：**UI 显示得对，不等于底层行为符合用户的预期**。
以后凡是「界面上看得出某某生效了」，都该往下一层核一遍它是不是真的生效。

### 87.3 交叉引用补齐（否则清单找不到）

| 位置 | 补充 |
|---|---|
| `WORKLOG` §83.6 / §84.6 / §86.7 | 各加一行指向 `docs/待办清单.md` 的具体编号 |
| `docs/任务计划.md` T4.7 | 状态补 P3 已落地（§84–§86）+ 指向待办清单 |
| `README.md` §2.11 | 加一行指向待办清单 |

`docs/任务计划.md` 只改了 T4.7 的**状态框**，规范正文未动（项目纪律）。

### 87.4 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1490 项 = 1458 通过 / 32 跳过 / 0 失败** |
| Format | 干净 |

★ 中间红过一次：`UiWindowStartupTests.UI进程收到WM_CLOSE后_正常退出而不是崩溃`。
隔离跑 8/8 绿、全量重跑也绿 —— 这条会真的起一个 UI 进程并等 `WM_CLOSE`，
本身是时序敏感的，而我当时正在手工往 UI 窗口里发 `PostMessage`。
**不是本刀引入的**，但要记下来：这类「真起进程」的测试容易在有人手动操作桌面时抖。

### 87.5 本轮全部落地与遗留一览

| 已落地 | 提交 |
|---|---|
| 修「UI 经常连不上 Host」（管道占用分类 / 就绪时机 / 焦点重连） | `632b154` |
| 单实例 Host（命名 Mutex）+ 后台进程可辨认的地基 | `07bd416` |
| A/B 双列「同一文件左右对齐」的行文本与筛选 | `bcaa647` |
| 主界面双列布局几何 | `672ba07` |
| 主界面 A/B 双列真正画出来 + 抽屉 + 筛选 | `130bcf1` |
| 待办清单落库 | 本刀 |

| 遗留 | 编号 |
|---|---|
| 单 exe 分流 / 托盘 / 隐藏主窗口 | #1–#3 |
| 抽屉控件的可编辑化 | #4 |
| 逐文件历史台账 | #5 |
| 排除规则在扫描层不生效 | #6 |

---

## 88. UI 优化第一步：去掉面上键位文字 + 快捷键与操作说明板块 + 底栏按钮化（2026-12-19）

> 触发：用户要求「面上不要出现键盘操作的说明」「增加一个板块用于显示快捷键说明」
> 「点击某个按钮之后显示出这个操作的说明」「制定 UI 优化计划并逐步实施」。
> 键盘操作方式**全部保留**（`UiKeyMap` 不动，只加 3 个文件双列动作），只是不再把键名印在界面上。

### 88.1 优化计划（分四步，本次做第 1 步）

| 步 | 内容 | 状态 |
|---|---|---|
| 1 | 右侧「快捷键与操作说明」板块 + 底栏可点按钮（4 个画面）+ 浮层按钮（确认 / 输入 / 帮助）+ 删掉面上全部键位文字 | ✅ 本刀 |
| 2 | 文件双列 / 任务列表鼠标补全：点击行选中、滚轮滚动、双击打开、筛选框与类别控件可点 | 待做 |
| 3 | 配置页字段点击即编辑/切换；日志页顶部「日志文件 / 完成项」双 tab | 待做 |
| 4 | 禁用态/焦点态收尾：鼠标悬停不改色（守「无 hover 动画、无定时器」），帮助浮层与板块内容统一 | 待做 |

### 88.2 做法

**新增 `src/FileSync.Ui/UiCommands.cs`（纯逻辑，无 Win32）**：

- `UiRect` + `UiCommand(Label / Description / Shortcut / Enabled / Destructive / Primary)` + `UiCommandState`；
- `UiCommandBar.For(screen, state)` 每屏一份按钮目录（禁用态由状态算出：未选中任务时「打开/编辑配置/日志/删除」禁用、
  未选中排除规则时「删除规则」禁用、未保存过任务时「日志」禁用）；
- `UiCommandBar.Place(...)` 把按钮排进底栏：`返回`(Esc) 与`帮助`(F1) **钉在右侧**，其余从左往右排、排不下就停
  —— 实测 480×320 最小窗口下「帮助」仍在；`Hit(...)` 命中测试只看可点按钮；
- `UiShortcuts.For(screen)`：每屏快捷键目录（键 + 说明），是板块与帮助浮层的唯一内容源；
- `UiOverlays`：确认 / 输入 / 帮助浮层的区域与按钮矩形（绘制与命中共用）。

**布局**：`UiLayout` 与 `UIFilePairLayout` 各加右侧说明板块（`HelpLeft / HelpWidth`，期望 260px、最小 180px、
紧凑模式折半，绝不给明细区/两列算出 0 宽）。`UiLayout` 的不变量从「左栏 + 右栏 = 客户区」变为
「左栏 + 明细 + 说明 = 客户区」（`UiSkeletonTests` 同步收紧断言）。文件双列加 `BodyRight`（两列 + 传输带的右边界）。

**窗口（`Win32Window*.cs`）**：

- `DrawActionBar` 不再收 `hints` 字符串：一行状态 + 一行按钮；按钮配色区分主操作（强调色）、破坏性（危险色）、
  禁用（淡色）、最近一次操作（强调边框）；
- `DrawHelpPanel`：常驻右侧板块 = 标题 + 「当前操作」（最近一次动作的标签 / 说明 / 快捷键）+ 本画面快捷键目录。
  **点哪个按钮，上面就显示哪个操作的说明**；键盘触发的动作同样记录（`Dispatch` 里 `RecordCommand`）；
- `Dispatch(virtualKey, action)` 统一入口：键盘、底栏按钮、浮层按钮都走它 → 既有 `Handle*Key`，
  确认层 / Host 校验 / 副作用一条路，不新开第二套逻辑；
- `HandleOverlayClick`：确认层 `确认/取消`、输入层 `确定/取消`、帮助 `关闭` 都能点（浮层仍独占键盘，Y/N/Enter/Esc 照旧）；
- 删除面上所有键名文字：4 屏底栏提示、任务概要「按 Enter 打开配置 / 按 N 新建」、配置概要三行键位提示、
  空任务列表「按 N 新建任务」、文件双列工具条「（Tab）」、抽屉「Esc 返回列表 → Enter」、
  空态「按 F 清空筛选试试」、确认层「按 Y 确认，N 取消」、输入层「Enter 确认，Esc 取消」、
  以及 `UiConfigView` / `UiLogView` / 窗口状态行里的键名（一律改成不依赖键位的人话）；
- 补掉一个真 bug：**文件双列筛选输入态的 `WM_CHAR` 从来没被追加**（`OnChar` 只认 `_input.Active`），
  以前按 F 进输入态其实敲不进字；现在追加可打印字符（退格/回车/Esc 仍走 `WM_KEYDOWN`），
  筛选中的内容显示在底栏状态行。

### 88.3 坑

1. **文件双列行区原本画到底栏上**：`UIFilePairLayout.ActionBarHeightPx = 28`，而通用底栏是 72px。
   按钮化后底栏更高，必须把行区底边夹到 `_layout.ActionBarTop`，否则最后两行被按钮盖住。
2. 确认层正文行会与按钮行重叠 → 文本行循环以按钮上沿为界。
3. `Dispatch` 必须把 `virtualKey` 继续传给 `HandleFilePairKey`（`F` 是字母键，不在 `UiAction` 里）；
   点按钮时传 0，并先收掉筛选输入态，否则输入态会吃掉按钮动作。
4. 加 `VkSpace / VkLeft / VkRight → UiAction` 时不影响其它画面 —— 三个 handler 的 `default: break` 兜着。
5. **默认 `artifacts/` 被运行中的 `FileSync.Host.exe` 锁住**（拷贝 Host 输出失败），
   本轮改用 `--artifacts-path work-ui-build/artifacts/`（gitignore 已忽略 `work-*/`）。
   ★ 尾斜杠必须写：`CrashWorkerRunner` 的路径是 `$(ArtifactsPath)bin\...` 拼出来的，
   少了斜杠会拼成 `...artifactsbin\...`，8 项崩溃注入用例会误红（不是代码问题）。

### 88.4 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1537 项 = 1505 通过 / 32 跳过 / 0 失败**（新增 47 项 `UiCommandBarTests`） |
| Format | 干净 |

### 88.5 下一步

按 88.1 第 2 步：文件双列/任务列表的鼠标点击行与滚轮（当前 `OnLeftButtonDown` / `OnMouseWheel` 的 switch
**没有 `UiScreen.FilePair` 分支** —— 主界面点行选中、滚轮都不响应），以及双击行打开、筛选框可点。

---

## 89. UI 优化第二步：鼠标补全（文件双列工具条控件 / 行点击 / 滚轮 / 双击打开 / 手型光标）（2026-12-19）

> 承接 §88.1 第 2 步。目标：**界面上看得见的东西都能点**，键盘仍是 100% 可达的主路径。

### 89.1 做法

**纯函数几何（可穷举测试，画与点共用同一份）**

- `UiPairToolbar`（`UiPairLayout.cs`）：文件双列工具条上三个可点控件
  `类别：<当前>`（点一下循环下一个类别，≡ →）、`筛选` / `筛选：<文字>`（点一下进入输入态，≡ F）、
  `详细：展开/收起`（点一下开合抽屉，≡ Tab）。从右往左摆（详细 → 筛选 → 类别），
  **放不下就不画**（不画被切掉的假按钮）；`ContentRight` 供左侧标题 / 上次同步收边，不压控件。
- `UiPairHits`：`RowAt(...)` 回答「点在哪一行」（含滚动偏移、表头 / 说明板块 / 底栏 / 末行以下空白都返回 -1）；
  `InDrawer(...)` 判定点是否落在展开的抽屉覆盖层上。
- `UiAction.EditFilter` + `UiKeyMap.VkF → EditFilter`：筛选入口进了键位表，
  底栏多一个「筛选」按钮，工具条控件、底栏按钮、F 键三条路走**同一个动作**。

**窗口接线（`Win32Window*.cs`）**

- `OnLeftButtonDown` 在底栏按钮之后分流出 `HandleFilePairClick`：工具条控件（走 `Dispatch`）→
  抽屉覆盖层（吃掉，不穿透）→ 双列行（选中 + 滚动到位）。筛选输入态里点行先把输入收掉（点走即生效）。
- 文件双列补上**滚轮**（之前 `OnMouseWheel` 的 switch 里没有 FilePair 分支，主界面滚轮完全没反应）。
- 双击行打开：窗口类加 `CS_DBLCLKS`，`WndProc` 收 `WM_LBUTTONDBLCLK`；
  任务列表双击 = Enter（打开文件双列对比），配置页双击字段 = Enter（编辑 / 切换取值），
  都走 `Dispatch(0, UiAction.Confirm)`，不新开逻辑。
- 手型光标：`WM_SETCURSOR` + `IsClickableAt`（浮层按钮 / 工具条控件 / 底栏按钮）→ `SetCursor(IDC_HAND)`；
  只靠事件，不装定时器、不做 hover 重绘，空闲 CPU 仍为 0。
- 浮层开着时滚轮不再改动背后的选中项 / 滚动位置（以前确认框开着滚轮还能把列表滚走）。

### 89.2 坑

1. `UiWindowStartupTests.窗口类的CS_HREDRAW_CS_VREDRAW真的生效` 断言 `GCL_STYLE == 0x0003`；
   加 `CS_DBLCLKS` 后必须同步改成 `0x000B`（并把新需求写进失败文案）—— 这不是放宽断言，
   而是把「双击行打开」变成被门禁盯住的约束。
2. 文件双列自己的 `ActionBarHeightPx = 28`，窗口真正的底栏是 `UiLayout.ActionBarHeightPx = 72`；
   行命中与绘制一律用 `_layout.ActionBarTop` 夹边，否则会选中被按钮盖住的那两行（§88 同源）。
3. 抽屉从**工具条下沿**开始（`ToolbarBottom` 到 `ActionBarTop`）：点在工具条那一行不算点抽屉。
4. `VkF` 进了 `UiKeyMap` 以后，`HandleFilePairKey` 的 default 分支里那份「virtualKey == VkF」必须删掉，
   否则两条路各写一份，迟早漂移。
5. 新 P/Invoke（`SetCursor` / `GetCursorPos` / `ScreenToClient`）都**没有 A/W 变体**，
   仍必须写 `EntryPoint` + `ExactSpelling = true` —— `Win32UnicodeInteropTests` 会当场验导出名是否存在。

### 89.3 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1558 项 = 1526 通过 / 32 跳过 / 0 失败**（新增 21 项 `UiMouseTests`） |
| Format | 干净 |
| 真进程 | `UiWindowStartupTests`（真起 UI 进程）全绿：新 P/Invoke 与 `CS_DBLCLKS` 都在真进程里验过 |

### 89.4 下一步

§88.1 第 3 步：配置页字段点击即编辑 / 切换（现在点一行只是选中，还要再双击或 Enter），
日志页顶部「日志文件 / 完成项」双 tab 可点（C 键保留）。

---

## 90. UI 优化第三步：配置页单击即编辑 / 切换 + 日志页标签页与文件列表可点 + 修两处点击错位（2026-12-19）

> 承接 §88.1 第 3 步。目标：列表里看得见的东西，点一下就能办；顺手把鼠标补全时暴露的两处
> 「画一套、点另一套」的坐标错位修掉。

### 90.1 做法

**配置页：单击字段行 = 选中 + 执行**

- 点字段行等价于「选中 + Enter」：枚举 / 开关直接循环取值，文本与排除规则打开输入框，
  只读字段（任务 id）给提示。走的仍是 `Dispatch(0, UiAction.Confirm) → ConfirmConfigField`，没有第二条逻辑。
- 第二下（`WM_LBUTTONDBLCLK`）不再重复 Confirm，否则枚举会被连翻两步。双击仍只是第一次单击的那一个动作。
- 手型光标（`IsClickableAt`）覆盖配置字段行。

**日志页：顶部两个标签页 + 左侧日志文件列表可点**

- 新增 `UiLogLayout.cs`：`UiLogPanel.Compute` 把左侧面板分成「日志文件 / 完成项」两个等宽标签页 +
  下方内容区（`VisibleRows = Content.Height / RowHeight`）；`HitTab` 回答点了哪个标签，
  `FileRowAt` 回答点了哪个文件（含滚动偏移，标签页 / 空白 / 越界返回 -1）。
- `DrawLogSummary` 改成用 `UiLogPanel` 画标签页（选中 = 强调色底 + 强调色边框 + 粗体）与文件列表；
  点非当前标签 → `Dispatch(0, UiAction.ToggleCompleted)`（与 C 键同一个动作，不新增动作），点当前标签无操作。
- 点日志文件行 → `_logs.SelectLogFile` + `ReloadLogTail()`（与 ↑↓ 同一路径）。
- 日志页的 `OnLeftButtonDown` 提前分流到 `HandleLogClick`：可点的都在左侧面板，右侧日志正文不可点。

**修两处既有错位（绘制与命中各算各的）**

1. **列表区点击少算 26px 标题条**：绘制从 `DetailArea().Top = DetailTop + 26` 开始，
   点击却按 `_layout.DetailTop` 算行号 → 配置页点第 1 个字段选中第 2 个；
   任务列表靠「表头减一行」碰巧抵消了大半（行尾仍有 4px 错位）。
   现在统一走 `UiRowHits.RowAt / OnHeader`（基准 = `DetailArea()`），纯函数、可穷举单测。
2. **日志文件列表画在左侧、点击却查右侧明细区**：旧 `case UiScreen.LogView` 用明细区的行号去索引 `LogFiles`，
   点右侧日志正文会改选中文件，点左侧文件名却没反应。已删除旧分支，由 `HandleLogClick` 接管。

**可见行数统一**：`DetailFitRows()`（= `DetailArea()` 高 / 行高）与 `TaskFitRows()`（再扣表头一行）
替换掉全部 `_layout.VisibleRows / TaskDataRows` 的翻页 / 滚动到位 / 滚动条 page / 绘制循环 ——
以前绘制比滚动多画一行，末行能选中但被信息区压住看不见。

**顺手**：`UiLogView.ApplyLogFiles` 的状态文案还写着「↑↓ 选文件，PgUp/PgDn 滚动」，违反「面上不出现键盘操作说明」，改成「选中文件查看尾部。」（§88 的 grep 漏掉了 `UiLogView` 这一处）。说明板块 / 快捷键目录补上「点该行同效」「双击同效」「点顶部标签同效」。

### 90.2 坑

1. **点击几何必须与绘制几何同源**：凡是「绘制用了 `XxxArea()` 的 Top」的，点击就不能用 `_layout.XxxTop`。
   差 26px 在 22px 行高下就是整一行；「表头减一行」只是把偏差压到 4px，并不正确。
2. `WM_LBUTTONDBLCLK` 序列里**没有第二个 `WM_LBUTTONDOWN`**：单击已经执行了动作的控件，
   双击消息里必须**不要再执行一次**（枚举连翻两步）。
3. 标签页复用 `ToggleCompleted` 而不是新增动作：点「非当前标签」= 切到它，点当前标签 = 无操作；
   新增动作会让 C 键与标签页各写一份。
4. 日志页可点区域全在**左侧面板**，右侧正文区点下去什么都不该变 —— 分流要放在明细区门槛之前。
5. 可见行数三处（绘制循环 / 滚动到位 / 滚动条 page）必须用同一个数，否则末行「选得中但看不见」。

### 90.3 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1574 项 = 1542 通过 / 32 跳过 / 0 失败**（新增 16 项 `UiLogPanelTests`） |
| Format | 干净 |

### 90.4 下一步

§88.1 第 4 步：禁用态 / 焦点态收尾（守「无 hover 动画、无定时器」）；帮助浮层与右侧说明板块内容统一；
未选 / 空列表等状态下按钮与说明板块的呈现做一遍回归。

---

## 91. UI 优化第四步（收尾）：禁用态 / 焦点态、帮助浮层与说明板块统一（2026-12-19）

> §88.1 四步计划的最后一步。目标：把「看得懂能点 / 知道当前在哪个操作」收干净，
> 守「无 hover 动画、无定时器、空闲 CPU≈0」，并让帮助浮层和右侧说明板块说同一套话。

### 91.1 做法

**焦点态（命令栏）**

- 之前高亮只看 `_lastCommand.Action == command.Action`：从配置页按 Esc 回到任务列表后，
  任务列表的 Esc（「退出程序」）会被误点亮成当前操作 —— 两个画面都有 `UiAction.Escape`。
- 新增纯函数 `UiCommandBar.IsCurrent(screen, command, lastScreen, last)`：要求
  **同一画面 + 同一动作 + 同一标签**（动态标签「日志」↔「查看完成项」「详细配置」↔「收起详细」一变就不亮）。
- `Win32Window` 新增 `_lastCommandScreen`，`RecordCommand` 同时记下画面；`DrawCommandButton` 用它算高亮，
  并给当前操作的按钮套一圈 2px 内框（焦点环）—— 不只靠底色/字色深淡，不看颜色也认得出。

**禁用态**

- 灰按钮（无选中时的「打开 / 编辑配置 / 日志 / 删除」、非排除规则行上的「删除规则」、未保存时的「日志」）
  绘制本就是 `Panel` 底 + `Border` 框 + `Faint` 字，`Hit` 跳过它们（点不动）。
- 补上「点灰按钮有反馈」：新增 `UiCommandBar.HitAny`（含禁用按钮）；`Hit` 改为复用 `HitAny` + `Enabled` 过滤。
  点到禁用按钮不执行动作，只把它的说明记到右侧板块（告诉你这个按钮是干什么的、缺什么条件），手型光标仍只对可点按钮出现。

**焦点区（左侧概览）**

- `Tab` 切到左侧概览时，除了标题「▶ 概览」再给整个抽屉套一圈 `Accent` 框。

**帮助浮层与右侧说明板块统一**

- 说明文字换行从 `Win32Window` 的私有 `Wrap` 移到 `UiShortcuts.Wrap(text, columns)`（纯函数），
  右侧板块、帮助浮层、确认层、字段提示四处共用同一实现。
- 帮助浮层改为与右侧板块**同一份内容源**：
  - 上方「当前操作」：`_lastCommand` 的标签 + 说明（与板块同一段文字）；
  - 下方两列：左列「本画面快捷键」= `UiShortcuts.For(_screen)`，右列「浮层与通用」= `UiShortcuts.Overlay`；
  - 浮层最大尺寸从 520×320 提到 **760×440**（两列 + 当前操作在 1100×720 常见窗口下放得下）；
    靠近右下「关闭」按钮就停画（小窗口不溢出、不遮按钮）。

### 91.2 坑

1. **跨画面同动作串高亮**：`UiAction.Escape` 在任务列表是「退出程序」、在配置页是「返回」。
   只比 `Action` 会把回到任务列表后的 Esc 点亮；焦点高亮必须带画面（并比标签，动态标签也要算）。
2. **`Hit` 与 `HitAny` 分开**：前者是「能不能点」（执行动作、手型光标），后者是「点到的是哪个按钮」
   （禁用按钮只显示说明）。别把 `Hit` 改成返回禁用项，否则灰按钮又会被点出动作。
3. 帮助浮层宽高是固定常量（不随 DPI 缩放），高 DPI 下行高变大能显示的行数变少 —— 现在是「画到 `limit` 就停」，
   不是溢出盖住按钮；如果以后要高 DPI 显示全，需要给 `HelpArea` 加 DPI 参数（那会动既有常量语义，留待需要时）。
4. 本机 `FileSync.Host.exe`（PID 40120）占着默认 `artifacts/`，本步全部门禁用 `--artifacts-path work-ui-build/artifacts/` 跑；
   尾斜杠不能少（`CrashWorkerRunner.WorkerAssemblyPath()` 用 `$(ArtifactsPath)bin\...` 拼接）。

### 91.3 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1580 项 = 1548 通过 / 32 跳过 / 0 失败**（新增 6 项：禁用按钮命中 / 焦点高亮同画面同动作同标签 / 动态标签失焦 / Wrap 不丢字不超列 / Wrap 列数夹到 4 / 帮助浮层两列尺寸） |
| Format | 干净 |

### 91.4 四步收口状态

§88.1 的四步全部落地：① 底栏按钮 + 右侧说明板块 + 面上去键名（§88）→ ② 文件双列鼠标补全（§89）→
③ 配置页单击即编辑/切换 + 日志页标签与文件列表可点 + 修两处点击错位（§90）→ ④ 焦点态/禁用态与帮助浮层统一（本节）。
键盘 100% 仍可达，鼠标新增的操作与键盘走同一个 `Dispatch`；`docs/UI方案-自绘低内存.md` §4 的
「鼠标只做点击选中」口径已是旧描述，建议监督者把规范改成「键盘 100% 可达 + 鼠标按钮/点击，无 hover 动画、无定时器」。

---

## 92. UI 使用审计与修复：真机耗时、视觉问题、异步加载（2026-12-18）

> 承接用户要求：审计 `src/FileSync.Ui` 使用问题，用视觉模型调试，记录启动/连 Host 各环节耗时，
> 判断是否明显卡顿，并执行修复（含「主界面左上角文字重叠」）。完整报告见
> `docs/experiments/22-UI使用审计与修复.md`（含全部数字、问题清单与复测）。

### 92.1 审计结论（修复前）

- **Host 正常时没有明显卡顿**：UI 启动（Host 已就绪）窗口可见 105–126 ms、再到消息循环可响应 45–51 ms
  （合计 155–177 ms）；IPC `ListTasks` 中位 0.78 ms / p95 1.61 ms（首次 100.66 ms 预热）；
  F5 2.6–3.2 ms、上下移动 1.2–3.9 ms、E 31.1 ms、L 13.1 ms、Enter 40.7 ms、双列 Down 14.3 ms。
- **Host 未启动时明显卡顿**：UI 启动窗口 6102–6155 ms 才可见、12269 ms 才可响应；
  WM_SIZE 3011–3015 ms/次、WM_SETFOCUS 3015 ms、F5 3027 ms（根因：UI 线程同步等 3 秒连接超时）。
- **Host 后启动**：不动焦点 1.5 s 后仍停在错误态；WM_SETFOCUS 重连 128.4 ms 成功（焦点驱动，已知限制 §10.2）。
- **内存**：WS 45.9–56.8 MB、Private Bytes 12.4–19.0 MB、Private WS ≈14.2 MB，超出 4–8 MB 预算。
- **视觉/交互问题**：任务列表列坐标未加 `DetailLeft` 导致整张表压在左侧概要栏上（左上角文字重叠、
  选中底色错位、点可见行选不中）；文件双列抽屉被右侧说明板盖住、底边压住底栏；
  加载态显示「还取不到差异 / 预览运行不存在或尚未完成」且预览完成后不自动刷新；
  确认框 44 字符硬换行被 `DT_END_ELLIPSIS` 截断成孤立「」返回。」；右侧说明板快捷键截断；
  文件双列只取第一页且滚动条接日志数据源；缩放重置选中项；输入框无粘贴/Delete/Home/End；
  配置页过时提示「Enter 编辑 / 切换取值」；日志警告用成功绿；Host 错误文案被截断且混英文。

### 92.2 修复做法

1. **任务列表列偏移**：新增 `UiTaskColumns.Shift(deltaX)`，绘制前统一 `Shift(area.Left)`；
   测试补「列坐标平移到明细区后不越界也不压住概要栏」（含 144 DPI）。
   另给概要栏底部提示预留一行，避免小窗口下正文最后一行与提示重叠。
2. **UI 线程不再同步等 IPC**：新增 `Win32Window.Async.cs`（后台 `Task.Run` + `ConcurrentQueue`
   + `PostMessage(WM_APP_UI)` 回 UI 线程；**不使用定时器**）。
   - `Run()` 先 `ShowWindow/UpdateWindow`，再异步取第一页；启动不再被连接超时挡住。
   - `OnSize/WM_DPICHANGED` 只在页面已可用时异步重取，并传 `keepAbsolute` 保留选中项；
     任务列表同参数请求在飞时不重复发起（避免焦点事件把 3 秒超时重新等一遍）。
   - F5、`WM_SETFOCUS` 重连、配置刷新、日志/完成项读取、日志尾部切换、文件双列预览/取页全部异步。
   - 文件双列：打开立即切画面，后台轮询 `GetRunProgress`（250 ms，CTS 可取消），完成后自动取页刷新。
   - `HostBridge`：连接失败文案压成单行 + 中文超时原因；读取阶段后台任务 + 3 秒有界等待，防 Host 卡死无限挂起。
3. **文件双列抽屉**：绘制挪到 `DrawHelpPanel` 之后（覆盖层在说明板之上）；底边改用 `_layout.ActionBarTop`。
4. **文件双列加载态/分页/滚动条**：区分「正在分析（阶段进度）」与「预览失败」；
   实现 Host 页翻页（MoveFileSelection/Home/End/PageUp/PageDown 跨页）；
   `UpdateScrollBar`/`OnScroll` 增加 `FilePair` 分支；内容不足一页时隐藏滚动条。
5. **文案换行**：`UiShortcuts.Wrap` 优先在标点/空格/连字符断行并避免收尾标点行首；
   新增 `WrapByUnits` 按显示宽度换行，确认框/说明板/帮助浮层/字段提示按实际像素宽度换算单位；
   确认框最大高 180→240、帮助浮层 440→480；说明板键名列按最长键名动态宽度。
6. **其它**：输入框 `UiTextInput.Insert/DeleteForward/Home/End` + `Ctrl+V` 剪贴板粘贴（筛选框同样支持）；
   配置提示改为「单击字段行即可编辑 / 切换取值」；日志 `Status` 不再一律染成功绿、左侧补空态提示；
   任务列表不可用错误按宽度多行完整显示；底栏成功色只给真正的成功提示。

### 92.3 修复后复测（真机）

| 环节 | 修复前 | 修复后 |
|---|---:|---:|
| UI 启动（Host 已就绪）可见 / 可见→响应 | 105–126 / 45–51 ms | **57–77 / 49–74 ms** |
| UI 启动（Host 未启动）可见 / 可响应 | 6102–6155 / 12269 ms | **60–76 / 约 115–135 ms** |
| WM_SIZE（Host 未启动） | 3011–3015 ms | **0.3–1.8 ms** |
| F5（Host 未启动） | 3027 ms | **1.2–1.7 ms**（约 3 s 后异步显示错误） |
| WM_SETFOCUS（Host 未启动） | 3015 ms | **1.6–1.8 ms** |
| Enter 进入文件双列 | 40.7 ms | **1.8–8.6 ms**（约 1 s 内自动出数据） |
| 文件双列 PageDown / End / Home | 不支持跨页 | **0.4–1.3 ms**，实测 37 条差异：第 1–26 → 第 27–37 → 末行 → 回第一页 |
| IPC ListTasks（50 次） | 中位 0.78 / p95 1.61 ms | 中位 0.89 / p95 1.86 ms |
| 内存（交互后） | WS 55.8–56.8 MB / Private 18.2–19.0 MB | WS 60.3 MB / Private 21.3 MB（Private WS ≈17.9 MB） |

视觉复核（截图）：任务列表与概要栏不再重叠、点可见行正确选中；文件双列数据自动刷新、抽屉标签+值完整且不压底栏；
确认框长任务名完整（按连字符换行）；帮助浮层/说明板快捷键完整；Host 不可达错误在列表区多行完整显示。

### 92.4 坑

1. **绘制坐标与点击命中必须同原点**：`UiTaskColumns.Compute` 是相对列表区的坐标，
   绘制前必须 `Shift(area.Left)`；之前单测只断言相对宽度不重叠，所以全绿但真机全错。
2. **焦点事件会在启动加载期间触发重连**：异步请求若每次 `WM_SETFOCUS` 都作废旧请求重发，
   3 秒超时会重新从头等一遍（实测错误态被推迟到 6 秒）。同参数在飞时必须合并。
3. **抽屉/浮层绘制顺序**：文件双列抽屉是覆盖层，必须画在常驻说明板之后；底边要用真实底栏
   `_layout.ActionBarTop`，不能用 `UIFilePairLayout.ActionBarTop`（28px 假底栏）。
4. **文字截断不是“再加省略号”**：固定字符数换行在中英混排/长路径下会超像素宽，被 `DT_END_ELLIPSIS`
   静默吃掉后半句；确认框必须按实际宽度单位换行并去掉省略号兜底。
5. **异步回调要有版本号 + CTS**：离开画面/F5/切任务后旧结果必须丢弃；关闭窗口/离开文件双列要取消后台轮询。

### 92.5 未做 / 差距

- 内存仍超 4–8 MB 预算（未做内存优化，只如实记录差距，不改测量口径）。
- 显式动作 `E`（打开配置）、`S`（保存）、`D`（删除）仍同步 IPC：Host 在操作瞬间不可达时最多仍等 3 秒；
  启动/缩放/F5/Focus/Enter/L/日志刷新/文件双列已异步。
- 文件双列筛选仍只作用于当前 Host 页（底栏注明「仅当前页」）；帮助/确认浮层尺寸不随 DPI 缩放（§91 已知）。
- Host 后启动仍需焦点/F5 触发重连（§10.2 已知；本次只改为异步，不引入后台轮询）。

### 92.6 门禁

| 项 | 结果 |
|---|---|
| Build | 11 项目 **0 错误 0 警告** |
| Test | **1589 项 = 1557 通过 / 32 跳过 / 0 失败**（新增 10 项：列平移 3、换行/单位换行/箭头宽度 3、输入粘贴/Delete/Home-End 4） |
| Format | 干净 |


---

## 93. 单 exe 分流 + 托盘图标 + 隐藏主窗口（待办清单 #1/#2/#3）（2026-12-18）

> 背景：用户要「前端的 UI 和后端的进程能够打包成一个整个软件，然后统一的运行」，
> 并且「如果我想通过 Windows 管理系统来停止这个后台进程的话，能够方便的找到它」
> （待办清单 #1/#2/#3）。§83 已经把**地基**打好（单实例 Mutex、名字可辨认），
> 这一刀补上本体。

### 93.1 做了什么

| 待办 | 落点 | 做法 |
|---|---|---|
| #1 单 exe 分流 | `src/FileSync.Launcher`（产出 **FileSync.exe**） | 启动器按参数分流：`FileSync.exe`（双击）→ 确保后台服务在跑（没有就带托盘拉起来）→ 打开界面；`FileSync.exe ui …` / `FileSync.exe host …` 转交另两个入口点 |
| #2 托盘图标 | `src/FileSync.Platform.Windows/Shell/TrayIcon.cs` + `src/FileSync.Host/Shell/BackgroundShell.cs` | `Shell_NotifyIconW` + 右键菜单「打开主窗口 / 退出 FileSync 后台服务」；退出走**干净收尾**（取消服务循环 → 关管道 → 退出码 0），不是任务管理器那种强杀 |
| #3 可辨认 | 同上 | 托盘提示、控制台标题、隐藏消息窗口标题都写着「FileSync 后台同步服务」；exe 名仍是 `FileSync.Host.exe`（任务管理器里那一行叫 `FileSync.Host`，跟界面进程不混） |

顺带落地三件早就该有的事：

1. **管道名不再各算一份**：原来 Host（`SessionHost.DefaultPipeName`）与 UI
   （`HostBridge.DefaultPipeName`）**各写一遍**前缀与过滤规则 —— 漂移的症状是
   「UI 连不上 Host，而 Host 明明在跑」（WORKLOG §82 修的正是这类症状）。
   现在统一到 `FileSync.Abstractions/Ipc/DesktopInstanceNames.cs`，两边取同一份。
2. **界面单实例**：双击两次图标以前会开**两个窗口**（各连各的 Host、各自轮询）。
   现在第二个实例不报错退出，而是广播「激活」消息把老窗口叫到前台（跨进程用
   `RegisterWindowMessage` 注册的消息名，不是写死的 `WM_APP+n`）。
3. **`ipc serve --tray`**：托盘做成**显式开关**。CI / 脚本 / 单元测试里起托盘是纯噪音
   （测试进程会真的往任务栏塞图标），所以默认不开，启动器用 `--tray` 起后台服务。

### 93.2 坑（都是实测踩的，不是推演）

1. **`Shell_NotifyIconW` 在 shell32.dll，不在 user32.dll**。
   写错库的报错是 `EntryPointNotFoundException`，而且它发生在**托盘线程**里 ——
   未处理异常会**直接杀掉整个后台服务进程**（后台服务就这么没了）。
   修法两处：库名改对；托盘线程的 `finally`（收尾）也包 try/catch，
   **任何**异常都不许逃出线程。
2. **「托盘起没起来」必须说人话**：`ipc serve --tray` 现在往 stderr 打一行
   「托盘图标：已就绪 / 不可用」。否则用户看到「任务栏里没有那个图标」却不知道原因。
3. **开发形态下三个 exe 不在一个文件夹**：产物分散在
   `artifacts/bin/<项目>/<配置>/`。所以 `DesktopShell.FindSiblingExecutable` 有两级：
   先取程序集所在目录（发布形态），再往上找 `FileSync.sln` 到 `artifacts/bin` 里
   按**同名配置目录**找（开发形态）。
4. **启动器不能是 GUI 子系统**：命令行模式（`FileSync.exe host task add …`）需要
   输出落在用户当前终端里。做法是**控制台 exe + 图形模式下把控制台窗口藏起来**
   （`ShowWindow(GetConsoleWindow(), SW_HIDE)`），命令行模式不藏。
5. **PowerShell 5.1 读 .ps1 按 ANSI 解码**：脚本里有中文就必须存成 **UTF-8 with BOM**，
   否则解析器在中文处报错（`tools/release/publish-local.ps1` 已按 BOM 存）。
6. **构建前要先停掉在跑的进程**：Host/UI 正跑着时 exe 被占用 → 编译报「文件被另一进程使用」。

### 93.3 真机验收（本机实测）

| 项 | 结果 |
|---|---|
| 发布形态（`tools/release/publish-local.ps1` → 当时是 `artifacts/publish/Release/`；§98 起改为 `Publish/Release/`） | `FileSync.exe` 双击 → 后台服务起来（**托盘图标已就绪**）+ 界面窗口起来；退出码 0 |
| 开发形态（`artifacts/bin/FileSync.Launcher/debug/FileSync.exe`） | 同上（走开发形态兜底路径找同级 exe） |
| **第二次双击** | **不**再开第二个窗口（仍是同一个 UI 进程 PID），改为把老窗口叫到前台；退出码 0 |
| 隐藏主窗口 | 后台服务进程里存在一个**不可见**窗口，标题「FileSync 后台同步服务（右键托盘可退出）」 |
| 托盘图标 | `ipc serve --tray` 回报「托盘图标：已就绪」 |

### 93.4 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1614 项 = 1582 通过 / 32 跳过 / 0 失败**（新增 25 项：名字漂移防线 6、界面单实例 3、启动器参数 6、托盘菜单 4、架构门禁 +1 模块 ×3） |
| Format | 干净 |
| 分层门禁 | 新增模块 `FileSync.Launcher` 纳入依赖方向门禁：只允许依赖 `Abstractions` + `Platform.Windows`，**不允许**自己 P/Invoke |

### 93.5 没做的事（本轮范围外）

- 托盘图标**长什么样**没做美术设计（现在用的是 exe 里的应用图标）；
- 界面**不自动探测 Host**（仍靠焦点重连，待办清单 #19/#20）；
- 「同步历史台账」（待办清单 #5）与「抽屉可交互」（#4）未动；
- 安装包 / 开机自启 / 系统服务仍只有**注册物**（`autostart` 命令），没有真正的安装程序。

---

## 94. 排除规则在扫描层生效（待办清单 #6）（2026-12-18）

> 背景：用户加排除规则的动机是「别碰这些东西」，而实现长期是「碰了但不算数」——
> 判定层把命中的路径当「不存在」，但**扫描与哈希照做**（README §3 自己写着）。
> 在 NAS 上排除 `node_modules/` 这类大目录不会让扫描快一秒。
> 本刀把排除真正下移到扫描层（`docs/待办清单.md` #6）。

### 94.1 做了什么

| 落点 | 改法 |
|---|---|
| `Abstractions/Paths/ExcludeRuleSet` | 新增 **`CoversSubtree(path)`**（只有**目录前缀规则**才算「整棵子树都排除」——普通规则只匹配那一个路径，剪它会让子项凭空消失→删除结论）与 **`Signature()`**（规则集稳定签名：写法排序后 + 比较规则，SHA-256 前 16 位） |
| `Abstractions/Scans/ScanEntry` | 新增 `IsExcluded`（被排除规则排除）。**仍要写进索引**——否则判定层以为「它不存在了」 |
| `Engine/Scan/ScanOptions` | 新增 `Excludes`（默认 `ExcludeRuleSet.Empty`＝行为不变） |
| `Engine/Scan/Scanner.BuildFrameAsync` | 命中 `Excludes.Matches(raw.Path)` → **不算摘要**，`IsExcluded = true` 进排序段 |
| `Engine/Scan/Scanner.WalkAsync` | 目录 `IsExcluded && Excludes.CoversSubtree(...)` → **不再枚举子树**（真省时间） |
| `Engine/Scan/Scanner.TryBuildResumePlanAsync` | checkpoint 的 `ExcludeSignature` 与当前规则不一致 → **不续扫**（整轮重扫） |
| `Storage/Index/ScanCheckpoint` | 新增 `ExcludeSignature`（空签名＝老 checkpoint → 一律重扫） |
| `Storage/Index/ScanIndexFormat` | 记录 flags 新增 bit1 `ExcludedFlag = 2`，编码/解码对称；老读取器只看 bit0（墓碑），向后兼容 |
| `Engine/Scan/ObservationFingerprint` | 排除标记参与指纹：规则变了→指纹变→预览过期闸门不再放行旧决策 |
| `Engine/Sync/SyncEngine.ScanBothAsync` | 扫描选项带上 `task.Excludes`（与判定层 `Reconciler` 同一份规则） |

语义不变的部分（**排除绝不产生删除**）：判定层照旧「命中即在三方判定里不存在」，
Base 里那条记录原样保留；两侧都被剪掉的子树在判定时仍按「排除」出 `Excluded=true`、
不进计划（`Planner` 计入 `ExcludedCount`），**不产生任何删除结论**。

### 94.2 坑

1. **普通规则不能剪枝**：`node_modules`（无末尾 `/`）只匹配 root 下那一个路径，
   子项不在排除范围内。对这类目录剪枝 → 子项「凭空消失」→ 判定「另一侧删了它」→ **误删**。
   只有 `CoversSubtree` 为真（目录前缀规则）才剪。
2. **剪掉的目录本身仍要进索引**：不进 → 判定层以为「路径不存在」→ 删除结论。
   被剪后**子树里的文件一条都不在索引里**（根本没被观察），所以排除项计数 = 目录本身 1 项。
3. **checkpoint 续扫要带规则签名**：规则变了旧观察不能复用（旧观察里被剪的子树在新规则下
   可能不再被剪），否则「本轮没观察到」被当「不存在」→ 错误删除。
4. **指纹要含排除标记**：否则「预览时排除、执行时没排除」（或反之）会被指纹闸门放行。
5. 老 checkpoint 的 `ExcludeSignature` 是空串 → 与任何规则签名都不等 → 老状态一律整轮重扫（安全侧）。

### 94.3 真机验证（CLI，本机 NTFS）

| 场景 | 结果 |
|---|---|
| `build/` 下 2000 文件 + `keep.txt`，带 `--exclude build/` 预览 | 0.57 s（同机不带排除扫+哈希 2000 文件约 2.0 s）；计划 1 项（只复制 `keep.txt`） |
| 执行后 B 侧 | 只有 `keep.txt`（`build/` 不在 B） |
| 摘掉规则再同步 | 计划 2002 项（复制 2000 + 目录），B 侧 2000 文件齐 |
| 再加回 `build/` 同步 | **计划 0 项、删除 0**，两侧 2000 文件都在（排除没变删除） |

### 94.4 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1631 项 = 1599 通过 / 32 跳过 / 0 失败**（新增 17 项：`ExcludeScanLayerTests` —— 子树覆盖语义 6、签名 2、扫描层 4、续扫 1、引擎真跑 4） |
| Format | 干净 |
| 随机模型 | 40 种子全绿 |

### 94.5 没做的事

- **排除项计数**：扫描层剪枝后被排除目录报 1 项（目录本身），子树里的文件不再各自计数——
  这是剪枝的必然结果，UI「已排除」列表里也只能看到目录本身。
- **UI 里的排除项列表**仍以索引扫描到的为准（未改 UI）：只影响「排除目录下的文件名还会不会显示」。
- 「扫描层剪枝后 `IsComplete`」语义未变：被剪掉的子树不是「扫描不完整」（`FailedDirectoryCount` 不加）。

---

## 95. 抽屉改成可交互控件（待办清单 #4）（2026-12-18）

> 背景：文件双列主界面的「任务配置」抽屉（`Tab` 展开）原来是**只读卡片** ——
> 能看同步方向 / 上次同步 / 差异总数 / 当前筛选 / 隐藏已排除，但改不了；
> 用户要改个并发数得退回任务列表按 `E` 进配置页。用户说的是「配置」，配置天然隐含可改。
> 本刀把抽屉里最常用的三项做成真控件（`docs/待办清单.md` #4）。

### 95.1 做了什么

| 落点 | 改法 |
|---|---|
| `src/FileSync.Ui/UiDrawerSettings.cs`（新） | 纯几何 + 纯状态：`UiDrawerPanel.Area/Content/Place/Capacity/ClampScroll/Hit`（行模型 `UiDrawerRow` / `UiDrawerControl`）、`UiDrawerSettings`（配置编辑状态：`StepConcurrency` / `CycleConflictPolicy` / `AddRule` / `RemoveRule` / `ReplaceRule` / `BeginSave` / `ApplySaved` / `SetProblem`） |
| `Win32Window.FilePair.cs` | `DrawFileDrawer` 用 `Place` 画行（标题 / 分组 / 并发数三控件 / 冲突策略 / 规则行 / 新增行 / 只读信息 / 底部消息 2 行）；新增 `HandleDrawerClick`、`HandleDrawerKey`、`AdjustDrawerRow`、`ConfirmDrawerRow`、`RemoveFocusedDrawerRule`、`StepDrawerConcurrency`、`OpenDrawerInput`、`SubmitDrawerInput`、`ToggleDrawer`、`DrawerRows`/`DrawerContent`/`DrawerFacts`、`RestartFilePreview` |
| `Win32Window.Async.cs` | `RequestDrawerConfig`（打开任务 / F5 时异步 `GetTaskConfig`）、`SaveDrawerConfig`（异步 `SaveTaskConfig`；成功以 Host 应答为准，失败只显示 Host 原话；排除规则变了自动重新分析差异） |
| `Win32Window.cs` | 输入框加了「主人」：`InputOwner`（配置页 / 抽屉），`SubmitInput`/`CancelInput` 按主人分派；`IsClickableAt` 补抽屉控件（手型光标） |
| `UiCommands.cs` | 文件双列快捷键目录补「抽屉内 ↑↓ / ←→ / Enter / Delete / A」五条（描述带「抽屉内」前缀，免得和双列自己的键混淆） |
| `tests/FileSync.Tests/UiDrawerTests.cs`（新） | 24 项：行模型 / 控件几何（DPI 96/144/192、不重叠、不出行、不出抽屉）/ 命中（−、数值、＋、冲突策略、规则文本、删除、新增、标题行无部件、行区外 null、滚动后滚出行不命中）/ 极端尺寸不抛 / 状态（并发夹到 1、冲突策略正反循环、规则增删改、成功以 Host 为准、失败保上一份、重置） |

交互（鼠标 + 键盘，走同一套方法）：

| 控件 | 鼠标 | 键盘（抽屉展开时焦点在抽屉上） |
|---|---|---|
| 并发数 | 点 `−` / `＋` / 点数值 | ↑↓ 选行；←/→ 减/加；Enter 输入框改任意值 |
| 冲突策略 | 点整行循环 | ←/→ 循环，Enter 循环 |
| 排除规则 | 点规则文本编辑；点 `删除` 删除；点 `＋ 新增排除规则` 新增 | Enter 编辑；Delete 删除；A 新增 |
| 回配置页完整编辑 | 无（抽屉只放常用三项） | — |

### 95.2 坑

1. **抽屉里没有「草稿」态**：每次改动构造一份完整 `TaskConfig` 立即发给 Host；成功才用应答覆写本地，
   失败只显示 Host 原话、本地保持上次认可的那份。「保存中被点」直接不接（`Busy`），否则两份候选都基于
   同一份旧配置会互相覆盖（并发数连点 1→2→3 会变成两次「1→2」）。
2. **排除规则改了要重新分析差异**：不重算的话文件列表上的「已排除」标记与「隐藏已排除」筛选还是旧的
   （预览是 Host 侧按任务配置算的）。
3. **输入框是配置页与抽屉共用的**：必须带「主人」（`InputOwner`），否则抽屉里在输入框按 Enter
   会把文字塞进配置页草稿（`_config.ApplyEditText`）。
4. **抽屉展开时 ←/→ 不能再切筛选类别**：抽屉吃掉方向键（`HandleDrawerKey` 返回 true），
   只有 Tab / Esc / F5 / F1 等仍交给画面本身。
5. **焦点行只能是可交互行**：`NextInteractiveRow` 跳过分组标题与只读信息行；
   行数变少（删掉规则）时 `EnsureDrawerFocusVisible` 把焦点夹回范围内。
6. **绘制与命中共用「整行都在行区里」这一个条件**：半截被裁掉的行既不画也不响应点击。

### 95.3 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1655 项 = 1623 通过 / 32 跳过 / 0 失败**（新增 `UiDrawerTests` 24 项） |
| Format | 干净 |
| 架构门禁 | UI 仍只引用 `Abstractions`（`ArchitectureTests` 全绿） |

### 95.4 没做的事

- 抽屉里**不放**完整配置（路径 / 凭据 / 删除策略等）：仍去配置详情页（抽屉底部写着）；
- 抽屉的并发数只有输入框任意改（没有上限校验，Host 只要求 ≥ 1，与配置页一致）；
- 冲突策略可循环到引擎尚未实现的三种取值（与配置页一致 —— 保存能过，执行时 Host 会明确拒绝并说明原因，不静默退化）。

---

## 96. 打包发布与升级路径 + .NET 8 生命周期决策（T5.4）（2026-12-18）

> 背景：§93 已把「单 exe + 托盘 + 隐藏主窗口」做出来，但**发布只是一堆文件**：
> 没有版本信息、没有用户文档、没有 zip；「怎么升级 / 回滚 / 会不会读坏旧状态」
> 一个字没写；.NET 8 已停止支持这条风险也一直挂着没决策。
> 本刀把 T5.4 收口：可分发的包 + 升级路径 + 决策记录（`docs/experiments/23-发布打包与升级路径.md`）。

### 96.1 做了什么

| 落点 | 改法 |
|---|---|
| `tools/release/publish-local.ps1` | 发布后拷用户文档（README / 使用手册 / 已知限制）到 `docs\`、写 `VERSION.txt`（版本 + 提交 + 构建方式 + 升级步骤）；`-Package` 把目录压成 `FileSync-<版本>-win-x64-<kind>.zip`（放 OutputDir 上一级）；注释里的旧路径 `tools/publish/` 改正为 `tools/release/` |
| `src/FileSync.Launcher/LauncherPlan.cs` | 后台服务的命令（`version` / `--version` / `-v` / `doctor` / `task` / `credential` / `sync` / `status` / `journal` / `monitor` / `audit` / `ipc` / `recover` / `autostart`）可以**直接跑**：`FileSync.exe version` 不用先敲 `host`（发布后用户手里只有 `FileSync.exe`） |
| `src/FileSync.Launcher/Program.cs` | 帮助文字补 `version` 与「直接转交后台服务」说明 |
| `tests/FileSync.Tests/LauncherPlanTests.cs` | +6 项：四个命令直跑、`--version`、以及「每个后台服务命令都认识」防漏 |
| `docs/experiments/23-发布打包与升级路径.md`（新） | 发布形态 / 实测大小 / 升级步骤 / 回滚 / 状态兼容边界 / .NET 8 生命周期风险决策记录 |
| `docs/使用手册.md` | §0.1 补发布包命令与产物；新增 §0.1.1 升级；§0.2 说明 `FileSync.exe <命令>` 可直跑 |
| `docs/已知限制.md` | §3.2 与 §11 的「没有安装包」改成事实：**zip 包已有**（自包含不需要预装 .NET），没有的是 MSI / Inno Setup / 代码签名 / 自动更新 |
| `README.md` | 发布命令补 `-SelfContained -Package` 与升级一行 |

### 96.2 实测数字

| 形态 | 目录 | zip | 是否要 .NET 运行时 | 验证 |
|---|---:|---:|---|---|
| 框架依赖 `-Package` | 2.7 MB | 1,154,701 字节（1.2 MB） | 要（.NET 11） | `FileSync.exe version` → `FileSync 0.1.0+972fbbd…`（直跑通了） |
| 自包含 `-SelfContained -Runtime win-x64 -Package` | 87 MB | 39,785,713 字节（38 MB） | **不要** | `FileSync.exe version` / `doctor`（`.NET 11.0.1` / `net11.0`） |

### 96.3 坑

1. **PowerShell 5.1 写脚本必须 UTF-8 BOM + CRLF**（§93.2 踩过）：脚本里全是中文，没 BOM 直接解析失败。
   本机没有 `pwsh`，只能用 `powershell -File`（5.1）跑 —— 正好把这条门禁又过了一遍。
2. **`Set-Content -Encoding UTF8` 在 5.1 会写 BOM**：`VERSION.txt` 改走
   `[System.IO.File]::WriteAllLines(path, lines, new UTF8Encoding($false))` 才是干净 UTF-8。
3. **启动器不认识 `version`**：发布后用户手里只有 `FileSync.exe`，`FileSync.exe version` 原来报「未识别的参数」
   （要走 `FileSync.exe host version`）。把 Host 的命令名做成白名单直通，并加「每个命令都认识」的门禁。
4. **自包含包 38 MB 是三个 exe 合起来的**（每个项目各自带一份运行时到同一目录，共享同名文件），
   不是三倍 85 MB —— 实测展开 87 MB。裁单文件 / R2R / trimming 没开（会打破「不引入新构建魔法」的约束）。

### 96.4 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1661 项 = 1629 通过 / 32 跳过 / 0 失败**（新增 6 项 `LauncherPlanTests`） |
| Format | 干净 |

### 96.5 没做的事（如实记录）

- 没有 MSI / Inno Setup 安装程序、卸载程序；发布形态是 zip 解压即用；
- 没有代码签名 / SmartScreen 信誉 / 自动更新器；
- 自包含包没做裁剪（单文件 / R2R / trimming）；
- `.NET 8 EOL` 的后续升级评估（下一次 TFM 升级）单独立项，不在本刀。

---

## 97. 用户文档 / 已知限制 / 恢复手册（T5.5）（2026-12-18）

> 背景：T5.4 把「可分发的包」做出来了，但文档层面一直缺一份**出事时照着做**的东西：
> `使用手册.md` 讲的是日常用法，`已知限制.md` 讲的是边界，**没人告诉你「退出码 5 了怎么办」**。
> 本刀补 `docs/恢复手册.md`（按症状查的 runbook），并把三份用户文档互链 + 塞进发布包。

### 97.1 做了什么

| 落点 | 改法 |
|---|---|
| `docs/恢复手册.md`（新） | 0 三条红线（别手编 journal/snapshots/manifest、别删状态目录、熔断没有 CLI 放行入口）；1 症状 → 节号对照表；2–13 逐场景：`recover` 退出码 5（需人工恢复）、删除熔断（退出码 5，**确认真实意图**而不是绕过）、远端「完整但为空」保护（`--confirm-empty-side`）、扫描不完整 / 失败项（退出码 4）、端点不可用（退出码 6，按消息对号入座）、永久失败台账（`failures.json`，人工清账 = 删条目/整文件）、回收区手工回捞（仅空目录可回收、只存原名、`10 GB/30 天/1000 条`清理）、冲突副本（`.filesync-conflict-A/B` 与 `…-2`）、版本不匹配（升级 / 回滚 / 别改 `schemaVersion`）、journal 压缩（`journal --compact [--if-larger-than 64MB] [--side a]`）、UI 连不上 Host（焦点重连 / 托盘 / `doctor`）、诊断三连（`version` / `doctor [--probe]` / `status [--json]`） |
| `docs/使用手册.md` | 抬头指向恢复手册；§0.1 发布包与升级；§0.2 `FileSync.exe <命令>` 可直跑 |
| `docs/已知限制.md` | 抬头互链恢复手册；§3.2/§11 改成事实：zip 包已有、没有的是 MSI / Inno / 签名 / 自动更新 |
| `README.md` | 文档索引加第 12 条「恢复手册」 |
| `tools/release/publish-local.ps1` | 发布包里拷的文档加上 `恢复手册.md`（`docs\` 四份），`VERSION.txt` 文档行同步 |
| `docs/任务计划.md` | T5.4/T5.5 状态与证据；§1 数字；§9 断点（本批全部收口） |

### 97.2 事实核对（写到手册里的每条都回对了源码）

| 手册说法 | 取证 |
|---|---|
| 冲突副本名 `<原名>.filesync-conflict-A/B`，代数后缀 `…-2`，上限 64 | `ReservedPaths.ConflictSuffixFormat` / `ConflictFileName`、`Executor.MaxConflictCopyOrdinal` |
| 连续永久失败 3 次降级为需人工处理；台账是 `failures.json`（旁路，坏了自己降级成空） | `PermanentFailureLedger.DefaultMaxConsecutiveFailures`、`StateLayout.FailureLedgerPath` |
| journal 路径 `<state>/journal/state.log`；`--compact` 必须显式给；阈值单位 `512KB / 64MB / 1GB` | `JournalCommand`、`SizeOptions.UnitsHint`、`StatusCommand` |
| 回收区落点 `recycle/<yyyyMMdd>/<OperationId>/<原名>`；清理 10 GB / 30 天 / 1000 条 | `RecycleLayout`、`RecycleCleanupPolicy`（使用手册 §6.1） |
| 审计报告保留 30 份 / 90 天 | `AuditReportWriter.Purge`（已知限制 §4.1） |
| 删除熔断**没有** CLI 放行入口 | 全仓 `DeleteFuseConfirmed` 只在引擎内部；已知限制 §11 |
| 升级后旧版本打不开（`schemaVersion` 不匹配拒绝加载） | 已知限制 §8.2；`docs/experiments/23` |

### 97.3 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1661 项 = 1629 通过 / 32 跳过 / 0 失败**（本刀无代码改动，数字未变） |
| Format | 干净 |
| 发布脚本复跑 | `publish-local.ps1 -OutputDir <scratch>` 后 `docs\` 下四份文档齐（README / 使用手册 / 已知限制 / 恢复手册） |

### 97.4 没做的事

- 没有截图教程 / 界面分步图解（界面本身右侧有「快捷键与操作说明」板块 + F1 帮助）；
- 恢复手册里的「找人」没有具体联系方式（仓库没有维护者信息可写）；
- §97 之后：待办清单 #5（同步历史台账）用户明确暂不做；阶段 5 的 T5.1/T5.2/T5.3（内存、长稳、兼容矩阵）是测量/长稳类，需单独排期。

---

## 98. 发布目录改到仓库根的 `Publish/`（2026-12-18）

> 用户要求：「现在的程序发布是放在了 artifacts 这个文件夹下面的，我希望是在项目目录下单独创一个
> Publish 文件夹，用来放发布的程序」。`artifacts/` 是构建中间产物（bin/obj/实验输出都在里面），
> 发布程序混在里面不好找。

### 98.1 改了什么

- `tools/release/publish-local.ps1` 默认输出目录：`artifacts\publish\<Configuration>` → **`Publish\<Configuration>`**；
  脚本帮助注释同步（含「默认发布到仓库根的 Publish\…，不是 artifacts\」）。
  `-Package` 的 zip 落在 `Publish\`（OutputDir 的上一级），即 `Publish\FileSync-<版本>-win-x64-<kind>.zip`。
- `.gitignore` 在既有的 `publish/` 旁边显式加上 `Publish/`（Windows 下本来就大小写不敏感能忽略，
  显式写出来免得跨平台/看的人疑惑）。
- `README.md` / `docs/使用手册.md` / `docs/experiments/23-发布打包与升级路径.md` 里的产物路径改成 `Publish/Release/`；
  顺手把 `23` 的发布目录清单补上 `恢复手册.md`。
- 重新跑了一遍发布：**`Publish/Release/`** 已生成（三个 exe + 全部 dll + `VERSION.txt` + `docs\` 四份文档）；
  旧的 `artifacts/publish/`（§93 的旧产物，2.6 MB）已删除。
  `Publish/Release/FileSync.exe version` → `FileSync 0.1.0+c854a0b…`。

### 98.2 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告**（无代码改动） |
| Test | **1661 项 = 1629 通过 / 32 跳过 / 0 失败**（无代码改动） |
| Format | 干净 |
| 发布脚本复跑 | 默认输出落到 `Publish/Release/`，`docs\` 四份齐，`VERSION.txt` 在 |

> 诚实记录：本轮四次全量 `dotnet test` 里有**一次** 1 项失败（1628/1629），随后三次均全绿（1629/1629）。
> 失败那次的详细输出被命令截断没留下用例名 —— 与本刀（纯文档/脚本改动）无关，疑似既有的时序敏感类 flake
> （§73.8 / §77.8 记过同类）；若再复现需要抓用例名。

## 99. 托盘图标不显示修复（2026-12-19）

> 用户原话：「程序在托盘运行的时候，没有图标」。

### 99.1 症状与取证（真机实测）

- 起 `Publish/Release/FileSync.Host.exe ipc serve --tray`：控制台报
  「托盘图标：已就绪（右键图标可「打开主窗口 / 退出后台服务」）」→ 说明 `Shell_NotifyIcon(NIM_ADD)`
  **返回了 TRUE**，`Start()` 也认为成功。
- `HKCU\Control Panel\NotifyIconSettings` 里有 `FileSync.Host.exe` 的条目（Explorer 认了这个图标）。
- 用 `Shell_NotifyIconGetRect(hwnd=FileSync.TrayHost, uID=1)` 返回 **S_OK**，rect=(1547,935)-(1587,975)
  —— 位置就在 Windows 11 的「显示隐藏的图标」浮层里，但那一格**是空白**（放大截图对比确认）。
- 结论：不是「没注册」，是 **hIcon == NULL**（槽位在了但没图可画）。
  另外 Windows 11 默认会把新托盘图标收进溢出浮层，用户一眼看不到 —— 手册里补了说明。

### 99.2 根因（两处 P/Invoke 声明）

1. `ShellNative.ExtractIconEx` 声明成了 `[DllImport("user32.dll", EntryPoint="ExtractIconExW")]`
   —— **`ExtractIconExW` 实际导出在 `shell32.dll`**。运行时 `EntryPointNotFoundException`
   被 `TrayIcon.LoadTrayIcon()` 的兜底 `catch (Exception)` 吞掉 → 走 fallback。
2. fallback `ShellNative.LoadIcon(IntPtr.Zero, ShellNative.IdiApplication.ToString())`
   —— `LoadIconW` 第二参是 `MAKEINTRESOURCE`（指针位当整数用），传字符串 `"32512"` 会被当**资源名**
   去查、查不到返回 `NULL`；签名写成 `string name` 本身就把这类错误变得「能编译」。

（工程注释原本写着「库写错会 EntryPointNotFoundException，实测踩过（WORKLOG §93）」——那是
`Shell_NotifyIconW` 写 user32 时踩过，修了那条但这条没一起核对。）

### 99.3 修法

- `src/FileSync.Platform.Windows/Shell/ShellNative.cs`：
  - `ExtractIconEx` 的库改成 **`shell32.dll`**（注释写清）；
  - `LoadIcon` 第二参改成 `IntPtr name`（`MAKEINTRESOURCE`），调用点改
    `ShellNative.LoadIcon(IntPtr.Zero, new IntPtr(ShellNative.IdiApplication))`。
- `src/FileSync.Platform.Windows/Shell/TrayIcon.cs`：fallback 调用改 `new IntPtr(IdiApplication)`。
- `docs/使用手册.md`：补「Windows 11 默认把新托盘图标收进「显示隐藏的图标」（⌃），
  可拖到任务栏或 设置→个性化→任务栏→其他系统托盘图标 打开」。
- 新增 `tests/FileSync.Tests/Win32EntryPointTests.cs`（2 项 Theory，按程序集参数化）：
  反射 `FileSync.Platform.Windows` 与 `FileSync.Ui` 里**每一个** `[DllImport]`，用
  `NativeLibrary.TryLoad` + `TryGetExport` 校验「库 + 出口名」能解析到（`ExactSpelling=false`
  时按 CharSet 试 `W/A` 后缀再试原名）。这类错误不崩溃不报错、只表现为「图标空白」，
  靠跑一遍抓不住，这条门禁把它变成秒级红灯。

### 99.4 门禁

| 项 | 结果 |
|---|---|
| Build | 12 项目 **0 错误 0 警告** |
| Test | **1663 项 = 1631 通过 / 32 跳过 / 0 失败**（新增 2 项 Theory 用例） |
| Format | 干净 |
| 真机复验 | 重跑 `publish-local.ps1` → `Publish/Release/` 更新；起 Host `ipc serve --tray` → 打开任务栏 ⌃ 浮层：**FileSync 深色双文件 + 橙箭头图标正常显示**（此前同位置是空白） |

## 100. JSON 去反射：System.Text.Json 源生成 + NativeAOT 兼容（2026-12-19）

**背景**：为 NativeAOT 发布做条件核查时发现：环境齐（SDK 11.0.101 + ILCompiler 11.0.1 + MSVC 14.44 + WinSDK 10.0.26100），
但 `src` 里 23 个文件全走反射式 `System.Text.Json`，AOT 分析告警 **184 条**（IL2026 ×87 / IL3050 ×97），
且 AOT 产物运行期直接崩：`task add` → `Reflection-based serialization has been disabled`；
`doctor --json` → `No metadata for type 'System.String'`。本轮把 JSON 全部迁到源生成（AOT 干净），
**不改默认分发形态**（仍框架依赖 / 自包含）。

### 100.1 做法

- **源生成上下文**（12 个，除 `IpcJsonContext` 外都 `internal` —— 生成器给每类型的 `JsonTypeInfo` 属性是 public，
  public 上下文里放 internal 载荷类型会 CS0053）：
  - `FileSync.Abstractions/Ipc/IpcJsonContext.cs`：IPC 全部具体契约（45 个请求/应答/事件根类型 + 传递闭包），
    camelCase + 枚举写字符串 + `DefaultIgnoreCondition.Never`；Host 与 Ui 共用（Ui 只依赖 Abstractions，分层门禁不动）。
  - Host：`HostIpcJsonContext`（`IpcRequestEnvelope` / `ErrorResponse`）、`HostEnvelopeJsonContext`（`RecoveryReport`）、
    `TaskStoreJsonContext`（`TaskStoreDocument`，camelCase + 枚举字符串 + 缩进）、`HostAuditJsonContext`
    （`AuditReportPurgedPayload`，默认 PascalCase 命名 —— 原来匿名对象 + 默认 options 的字节格式不变）。
  - Storage：`StorageJsonContext`（checkpoint / 快照记录 / 压缩头，默认命名不缩进）、
    `StorageIndentedJsonContext`（`StateManifest` / `QuarantineRecord`，缩进）、
    `LeaseJsonContext`（`TaskLease`，camelCase + 枚举字符串 + 缩进 + `Converters = [LeaseIdJsonConverter]`）。
  - Engine：`EngineJsonContext`（journal 各类载荷，默认命名不缩进）、`EngineIndentedJsonContext`（永久失败台账，缩进）、
    `DirtyFlagJsonContext`（camelCase + 读取大小写不敏感）。
- **中文不转义（Relaxed 变体）**：`JsonSourceGenerationOptions` 没有 Encoder 这一项 → 从 `Default.Options` 拷一份
  只改 `Encoder = UnsafeRelaxedJsonEscaping`。**必须懒加载**（`Relaxed => s ??= new(...)`）：写成同类静态字段初始化器
  会先于生成的静态构造器运行，实测 NRE（`Default.Options` 还是 null）。
- **运行时类型多态**（`IpcResponse` / `IpcRequest` 是抽象基类，按声明类型序列化会丢派生字段）：
  `IpcProtocol.Serialize(response/request)` 和 `HostBridge.Call(request)` 改成
  「按运行时类型查上下文的 `GetTypeInfo(type)` → `JsonSerializer.Serialize(obj, jsonTypeInfo)`」（非泛型重载，AOT 安全、不加判别字段）；
  `HostBridge.Send<TResponse>` 保持签名不变，内部取 `GetTypeInfo(typeof(TResponse))` 强转 `JsonTypeInfo<TResponse>`（UI 与测试不用改）。
  `JsonEnvelope.ToObject(object)` → 泛型 `ToObject<T>(T, JsonTypeInfo<T>)`（两处调用传 `HostEnvelopeJsonContext.Default.RecoveryReport`）。
- **匿名类型改具名 record**：`AuditReportWriter` 的清理载荷 → `AuditReportPurgedPayload`；
  `AuditDaemonReport.ToJson` / `MonitorSupervisorReport.ToJson` 改返回 `JsonObject`（手搭节点，不再过序列化器）。
- **`JsonArray.Add(value)` 清除**：泛型 `Add<T>` 无论 T 都被标 RequiresDynamicCode/RequiresUnreferencedCode（内部要经序列化器造 JsonValue）。
  10 处（CommandLine / TaskCommands / CredentialCommand / AuditDaemonCommand / AutostartPlan / AutostartCommand /
  MonitorCommand / MonitorSupervisor / JsonEnvelope.ToArray）改成 `JsonArrayAdditions.AddValue/AddNode`：
  显式 `JsonValue.Create` + 非泛型 `Add(JsonNode?)`。注意 `JsonObject["x"] = 字符串/数字` 的隐式转换是安全的，不用改。
- **裸默认 options 的 3 处**（`JournalCompactor` 头载荷、`RecoveryJournalIndex`/`TemporaryFileCleaner` 解 `RecoveryOperationPayload`）
  补上上下文 `JsonTypeInfo`。
- **门禁**：8 个 `src` 项目 csproj 加 `<IsAotCompatible>true</IsAotCompatible>`（EnableAotAnalyzer/EnableTrimAnalyzer/
  EnableSingleFileAnalyzer 在普通 `dotnet build` 生效，配合 `TreatWarningsAsErrors=true`，反射式 JSON 回归直接编译失败）。
  `tests` / `tools/FileSync.Experiments` / `CrashWorker` 不开（测试跑在 CoreCLR，反射用例保持原样）。
- `IpcProtocol.Options` / `HostBridge.Json` 保留给测试与 `JsonNode.ToJsonString`：解析器只含源生成上下文（无反射），
  其中 `IpcProtocol.Options = new(IpcJsonContext.Relaxed.Options!) { TypeInfoResolver = Combine(HostIpcJsonContext.Relaxed, IpcJsonContext.Relaxed) }`。

### 100.2 验证

- **门禁**（2026-12-19）：Build 12 项目 **0 错误 0 警告**（`--no-incremental` 也 0/0）；
  Test **1663 项 = 1631 通过 / 32 跳过 / 0 失败**；Format 干净；随机模型 40 种子 **40/40 通过**。
  （`MonitorSupervisorTests` 里 `ToJson(...).GetRawText()` 改为 `.ToJsonString()`，断言未改。）
- **AOT publish**（`-p:PublishAot=true -r win-x64`，`TreatWarningsAsErrors` 开着）：Host / Ui / Launcher 全部 exit 0、**0 条 IL 告警**；
  单 exe 大小 **Host 9.45 MB / Ui 5.07 MB / Launcher 2.38 MB**（对照自包含目录 87 MB / zip 38 MB；比迁移前
  带反射的 AOT 估算略大是源生成元数据进来了）。
- **AOT 产物冒烟**（临时目录 `work-aot-probe/`，报告自带数字后已删除）：Host 上
  `version --json`、`doctor --json --probe`、`task add/list`、`autostart show`、`status`、`sync --preview`、
  `sync --run`、`journal --compact`、`recover`、`monitor --max-rounds 1`（含改文件触发 `dirty.json` 读写）、
  `audit daemon --dry-run`、`credential list` 全部退出码 0 且 JSON 结构正常；
  `ipc serve` + 自写管道客户端 **12 条应答**全通（`ListTasks`/`GetTaskConfig`/`GetTaskStatus`/`StartPreview`→
  `GetRunProgress`→`GetPreviewPage` 走 `PreviewIndex` JSONL 写读、`ErrorResponse` 错误路径、`Shutdown`）；
  另起 AOT 控制台引用 `FileSync.Ui` 冒烟 `HostBridge.Send<...>` / 缺任务错误 / `HostPreview.Start` / `LoadPage` 全通。
- **没做（如实记录）**：
  - `tools/release/publish-local.ps1` 还没加 `-NativeAot` 开关；默认发布仍是框架依赖 / 自包含；
  - `docs/v3-低内存存储与扫描架构.md` §7 要求的「同功能同数据下 AOT vs 普通自包含对照实验」未落
    `docs/experiments/`（目前只有 AOT 侧体积与一次快速冒烟，没有正式内存 / 启动 / 长稳对比）；
    按该条决策门槛，**采用 AOT 作为分发默认之前必须先补这份对照实验**；
  - 没有为 AOT 产物加持续 CI 门禁（本轮是手工 publish + 冒烟）。

### 100.3 坑

1. 源生成上下文里写静态字段初始化器会在生成的静态构造器之前跑 → `Default.Options` 为 null（NRE）；变异步懒加载属性。
2. `JsonArray.Add<T>` 只要走到泛型重载就会被标 RUC/IL3050（哪怕 T 是 string / JsonObject）；要显式 `JsonValue.Create` + `(JsonNode?)` 走非泛型 `Add(JsonNode?)`。
3. `JsonSerializer.SerializeToNode(value, options)` / `SerializeToElement(node)` 在 AOT 下会因「反射被禁用」抛 `InvalidOperationException`；
   `JsonNode.ToJsonString(options)` 写已建好的树不需要 typeinfo（`version --json` 迁移前就能跑）。
4. 给 context 传 `new JsonSerializerOptions { Encoder = ... }` 会丢掉设计期命名策略（PascalCase 输出）——
   必须从 `Default.Options` 拷一份再只改 Encoder。
5. `JsonSerializerContext.GetTypeInfo(Type)` 查到的元数据绑定在该上下文实例的 options 上（Relaxed 实例 → 中文不转义），
   用 `Default` 实例做 resolver、`Relaxed` 实例做生产序列化时别混。

## 101. 待办清单清理与校准（2026-12-19）

- 已完成旧待办（#1/#2/#3/#4/#6/#9/#10/#12/#15/#17）压缩进文末「归档」表，**编号只增不复用**（跨文档 `待办清单 #n` 引用不指空）。
- 修正过时事实：SMB 默认跳过数 12 → **32**；#12 `reports/` 保留策略实际已落（§44 / 已知限制 §4.1，仅「阈值不可配」仍是缺口）。
- 新增待办编号：#23 AOT 后续（`publish-local.ps1 -NativeAot` 开关 / docs §7 对照实验 / CI 冒烟门禁）、
  #24 CLI 缺口（删除熔断放行、永久失败台账清账、回收区恢复指定文件、回收区与审计报告阈值不可配）、
  #25 冲突策略 `PreferA/PreferB/NewOnly` 语义（D8，需产品拍板）、
  #26 阶段 5（T5.1 内存 / T5.2 长稳压力 / T5.3 兼容矩阵 + T4.6 UI 内存与隔离复测）、
  #27 真机/管理员阻塞项（T2.5 多机、T2.7 权限撤销、T2.6/T3.4 分级限速、T3.5 USN 重建、X3 掉电、X4 跨机）、
  #28 工程与文档债（D1/D2/D4/D5/D7 + README「reports/ 只进不出」等文档口径不一致清单）。
- #19/#20/#21 从待办移入「有意保留的边界（不做）」；文档结构改为按「暂缓 / 可编码缺口 / 测量类 / 真机阻塞 / 发布缺口 / 文档债」分组。
- 本轮只改文档（`docs/待办清单.md` + 本章），代码与门禁结论同 §100。

## 102. UI 交互优化：新建任务简化 + 文件夹选择框 + 操作按钮搬到顶部（2026-12-19）

**背景**：用户提三条 UI 交互问题：
1. 创建任务太复杂，希望简化，任务名称按新增的同步路径自动生成；
2. 同步路径目前手动输入，希望打开 dialog 选择（同步路径只选文件夹、不选文件）；
3. 操作按钮都在界面底部，位置反人性，希望放到交互性好的地方。

### 102.1 做法

- **新建任务简化（`UiNewTaskView` + `UiNewTaskLayout` + `Win32Window` 模态层）**：
  - 任务列表 `N` / 顶部「新建」不再直接打开 17 字段的配置页，而是弹「新建任务」模态框；
    只收 A 端目录、B 端目录两项，任务名称只读显示自动生成值；其余字段全用产品默认值
    （TwoWay / KeepBoth / Recycle / Recycle / 并发 1 / 不启用审计 / 租约关）。
  - 提交仍走 `SaveTaskConfig`（Host 校验路径存在、不重叠、F15 等），失败把 Host 原话显示在框内、
    对话框不关可继续改；成功后关闭弹窗、回任务列表并异步刷新第一页，状态行显示「已新建任务配置…」。
  - 键盘：↑↓ 在三行（A / B / 创建）循环，Enter 在 A/B 行打开目录选择框、在「创建」上提交，Tab 向后，
    Esc 取消；鼠标点 A/B 行（或行内「浏览…」按钮）直接开选择框，点创建/取消同效。弹窗是模态层，
    开着时滚轮/键盘/底栏都不响应背后的列表。
  - **任务名自动生成（`UiTaskNaming.FromRoots`）**：两侧目录名不同 → `A ↔ B`；同名 → 带上一级区分
    （`work/docs ↔ backup/docs`）；再相同 → `docs（A） ↔ docs（B）`；盘符根用 `C:`；UNC 取共享/子目录名；
    总长截到 80 字符。配置详情页新建时选目录也会自动跟随改名，**手动改过任务名后不再覆盖**；
    编辑已有任务的目录不会自动改已有名字（避免把用户命名悄悄改掉）。
- **文件夹选择框（`Win32FolderPicker`，纯 P/Invoke）**：
  - 用 `SHBrowseForFolderW` + `BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX`（只允许选目录，
    与 Host `TaskValidation`「root 必须存在且是目录」一致；文件路径 Host 会拒：「不存在或不是目录」）。
  - `CoInitializeEx(COINIT_APARTMENTTHREADED)` 由 helper 管（`RPC_E_CHANGED_MODE` 不重复初始化）；
    初始目录通过 `BFFM_INITIALIZED → BFFM_SETSELECTIONW` 回调选中；路径用 `SHGetPathFromIDListW`
    写到 `Marshal.AllocHGlobal` 缓冲区再 `PtrToStringUni`（避免 `StringBuilder` 封送在 NativeAOT 下的风险）。
  - 配置页的 `rootA` / `rootB` 行：单击整行或按 Enter 打开选择框，行尾显示「浏览…」；选完走
    `UiConfigView.ApplyPickedDirectory`（与手动输入同一套字段更新 + 自动命名逻辑）。状态目录 / 凭据等仍手输。
- **操作按钮搬到顶部工具条（`UiLayout` / `UiCommandBar` / `Win32Window`）**：
  - `UiLayout` 新增 `ToolbarTop=0` / `ToolbarHeight`（56px@96DPI：标题行 + 按钮行）与 `CommandBarArea`；
    正文（Summary/Detail）从 `ToolbarHeight` 开始；底部 `ActionBarHeight` 72 → 30，**只留状态 / 错误行**
    （无消息时显示「就绪」）。
  - `UiCommandBar.Place` 改为在给定工具条矩形内垂直居中摆放（返回/帮助仍钉右侧）；`DrawToolbar` 统一画标题与
    按钮，`DrawActionBar` 只画状态；`SummaryArea` / `DetailArea` 去掉原来手工加的 `+26` 标题条偏移。
  - 文件双列：`UIFilePairLayout.Compute` 增加 `topOffset`，窗口传入 `ToolbarHeight` 让双列从全局工具条下方开始；
    命令条删掉与工具条控件重复的「类别 / 筛选 / 详细配置」，只保留 隐藏已排除 / 重新分析 / 返回 / 帮助。
  - 帮助面板与帮助浮层文案从「点击下方按钮」改为「点击上方工具条 / 上方按钮」。
  - 保留 4 屏全部键盘映射不变。

### 102.2 验证

- 门禁（2026-12-19）：Build 12 项目 **0 错误 0 警告**；Test **1687 项 = 1655 通过 / 32 跳过 / 0 失败**；
  Format `--verify-no-changes` 干净。
  新增 `tests/FileSync.Tests/UiNewTaskTests.cs`（24 项：任务名生成 / 新建框状态 / 对话框几何与命中 /
  配置页目录选择与自动命名）。
  更新了因行为变更需要同步的旧断言：布局三区几何（改顶部工具条 + 底部状态行）、命令条落位矩形、
  文件双列命令条去重、日志面板去 +26；`Win32UnicodeInteropTests` 扩展支持 `shell32.dll` / `ole32.dll`
  并把 `SHBrowseForFolder` / `SHGetPathFromIDList` 纳入 W 变体门禁。
- **AOT**：`dotnet publish src/FileSync.Ui -c Release -r win-x64 -p:PublishAot=true` exit 0、**0 条告警**。
- **真机截图复核**（Host `ipc serve` + 真任务 + UI 进程，临时 `work-ui-smoke/` 已删除）：
  主界面顶部工具条 / 左侧概要 / 任务列表 / 详情 / 右侧说明正常，按钮全显无重叠；
  按 `N` 弹出的新建任务框标题、A/B 行、浏览按钮、任务名行、提示、创建/取消全部完整可见无截断。
  截图复核时顺手修掉两处文案/观感问题：帮助面板仍写「点击下方按钮」→「点击上方工具条」；
  底部状态栏空白 → 无消息时显示「就绪」。
- **偶发**：期间 `HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去` 失败过一次
  （`dirty.json` 原子替换重试 6 次耗尽 / Win32 5），重跑 2 次全绿；属该测试的既有时间竞争，与本轮 UI 改动无关。

### 102.3 坑

1. `UiLayout` 加顶部工具条后，所有原来手工 `DetailTop + 26` / `SummaryTop + 26` 的绘制、命中、测试
   必须一起改成直接用 `DetailTop` / `SummaryTop` —— 否则会回到「点第 N 行选到第 N+1 行」的老错位。
2. 弹窗几何上限要按 DPI 放大：初版 `MaxHeightPx=330` 固定，192 DPI 下行高翻倍把第三行压到按钮上；
   改为 `Area(w,h,dpi)` 按 scale 放大上限并加多 DPI 断言。
3. 文件夹对话框只允许选目录不是缺陷：Host 校验同步 root 必须是已存在的目录，文件路径会被拒
   （「不存在或不是目录」）。要同步单个文件是引擎层新需求，不在本轮范围。
4. `SHGetPathFromIDListW` 在 NativeAOT 下别传 `StringBuilder`：用 HGlobal 缓冲区 + `PtrToStringUni`。
5. 文件双列自己有一套布局（`UIFilePairLayout`），加全局顶栏后必须给它 `topOffset`，不然会被顶栏盖住
   且命中坐标错位。

### 102.4 没做

- 新建任务框里任务名只读自动生成（创建后可在配置详情页改名）；未做「手动命名」开关。
- 未做单文件同步（引擎只支持目录 root）。
- 未给模态框加背景遮罩/阴影（沿用现有确认/输入浮层的风格）。

## 103. AOT 发布落地：`publish-local.ps1 -NativeAot`（2026-12-19）

### 103.1 背景与做法

- **背景**：§100 把代码改成了可 AOT 发布（JSON 源生成 + 8 个 src 项目 `IsAotCompatible=true`），
  但 `tools/release/publish-local.ps1` 没有 AOT 形态 —— 正式发布流程只能出框架依赖 / 自包含两种包
  （= 待办清单 #23 第 1 条）。本轮补上这条开关，并产出第一个 AOT 分发包。
- **`tools/release/publish-local.ps1` 新增 `-NativeAot`**：
  - publish 参数 `-p:PublishAot=true -r <Runtime>`（Runtime 默认 `win-x64`）；
    与 `-SelfContained` **互斥**（同时给直接抛错）—— AOT 产物本身就是自带运行时的原生 exe。
  - AOT 模式默认输出目录 `Publish\<Configuration>-aot\`（**不与框架依赖/自包含旧产物混在一张目录**）。
  - `VERSION.txt`：`kind: native-aot`、`runtime: win-x64 (NativeAOT 原生代码，自带运行时)`；
    zip 名 `FileSync-0.1.0-win-x64-native-aot.zip`。
  - **打包时排除 `*.pdb`**：AOT 的 .pdb 是 ILC 生成的完整符号文件（Host 一个就 42 MB，比 exe 还大 4 倍）；
    做法 = 先把「除 pdb 外」的文件搬进暂存目录 `.stage-aot`，再 `Compress-Archive` 压（用完删）。
    符号文件仍留在 `Publish\Release-aot\` 供本地分析。
  - 新函数 `ConvertTo-ZipForwardSlash`：字节级**等长**替换条目名里的 `0x5C` → `0x2F`（只改本地头与中央目录的
    「名字段」，不碰压缩数据；等长所以偏移量与 CRC 都不受影响）。原因见 103.3 坑 2。
- **本机没有 pwsh（PowerShell 7）**，只有 Windows PowerShell 5.1；本轮所有发布/打包都在 5.1 下跑，
  上面两个兼容处理就是为 5.1 做的（pwsh 下 `ConvertTo-ZipForwardSlash` 是空操作）。

### 103.2 数字与验证（本轮自测）

- **三个 exe**：Launcher `FileSync.exe` 2,378,752 B / UI `FileSync.Ui.exe` 5,097,472 B / Host `FileSync.Host.exe` 9,452,032 B
  （合计 16,928,256 B ≈ 16.1 MB）；publish 全部 exit 0、**0 条告警**（`TreatWarningsAsErrors` 开着）。
- **包**：`Publish\FileSync-0.1.0-win-x64-native-aot.zip` = **6,908,525 B（6.6 MB）**，8 个条目
  （3 exe + VERSION.txt + docs\ 四份文档）。对照：自包含 zip 39,785,713 B（38 MB）⇒ **AOT 只有 1/5.8**；
  框架依赖 zip 1.2 MB 但**要求用户机器预装 .NET 11 运行时**。
  发布目录（含符号）合计 ≈ 94 MB。
- **产物冒烟**（从 zip 解出来的副本跑，`--data-root` 指向临时目录，未碰用户真实数据）：
  - 启动器 `version --json` exit 0；Host `version / doctor / task list / credential list` exit 0
    （`doctor` 报 `runtime 11.0.1` / `net11.0`）；
  - `task add` exit 0 → taskId `aot-smoke-c4e19b3d` → `sync --preview` exit 0（copyCount 2）
    → `sync --run` exit 0（succeeded 2 / failed 0）→ **两个目录各拿到 2 个文件**（双向复制确认）；
  - `status` exit 0（baseEntryCount 2）；`journal --compact` exit 0（18 条 → 1 条，9,408 B → 200 B）；
    `recover` exit 0；`autostart show` exit 0（命令行与计划任务 XML 都正确指向 AOT exe）；
  - `audit daemon --dry-run` 按契约拒绝（任务没配 audit-interval）→ exit 3 + 明确原因，不是崩溃；
  - **UI 进程本轮没拉起**（会在桌面弹窗）；AOT UI 的 HostBridge 路径已在 §100.2 验过。
- **门禁**（2026-12-19）：Build 12 项目 **0 错误 0 警告**；Test **1655 项 = 1655 通过 / 0 失败**（32 项 SMB 跳过）；
  Format 干净。

### 103.3 坑

1. **Windows PowerShell 5.1 的 `System.IO.Compression.ZipArchive`（程序集版本 4.0.0.0）没有 `EntryNameEncoding` 属性**
   （`Get-Member` 只有 `Entries` / `Mode`）⇒ 手工 `ZipFile.CreateEntryFromFile` 写出来的 zip，条目名走系统 ANSI 码页，
   **中文文档名变乱码**。`Compress-Archive` 反而是对的（实测通用标志位 0x0800 = UTF-8 标志已置）。
2. **5.1 的 `Compress-Archive` 条目名用反斜杠**（`docs\README.md`）——不符合 ZIP 规范；
   Info-ZIP unzip 会警告「appears to use backslashes as path separators」，.NET 的 `ExtractToDirectory` 恰好能容忍。
   → 用 `ConvertTo-ZipForwardSlash` 做等长字节替换修掉（pwsh/.NET Core 本来就写正斜杠，属幂等空操作）。
3. **PowerShell 5.1 读 .ps1 按系统 ANSI 码页解码**：无 BOM 的 UTF-8 脚本里的中文会被当 GBK 解，
   **中文注释可能把换行吃掉、连带把下一行也注释掉**（本轮 `$a = '...'` 就是这样被静默吞掉的）。
   临时探针脚本要么纯 ASCII，要么带 UTF-8 BOM。
4. `$host` 是 PowerShell 自动变量（只读）——脚本里别拿它当变量名。
5. **AOT 的 .pdb 去不掉**：`-p:DebugType=none` 也没用（ILC 一定要生成），只能在打包阶段排除。
6. **AOT 下 `doctor` 仍报 `runtime 11.0.1`**（来自 FrameworkDescription）：用户机器其实不需要装 .NET 11，
   这个措辞有误导性 —— 但诊断文案写在规范文档里（只读），本轮没改。

### 103.4 没做

- **#23 第 2 条没做**：`docs/v3-低内存存储与扫描架构.md` §7 要求的「同功能同数据下 AOT vs 普通自包含」对照实验
  （内存 / 启动 / 包体积 / 兼容性 / 诊断能力）还没落 `docs/experiments/`。
  按该条门槛，**AOT 还不能当默认分发**；本轮的 AOT 包是「可选产物」，不是默认发布形态。
- **#23 第 3 条没做**：AOT publish + 产物冒烟尚未进 CI（`.github/workflows/ci.yml` 只有 build/test/format）。
- 没做 arm64 / 其他 RID 的 AOT 产物（只出了 win-x64）。
- 没改诊断文案里的 runtime 表述（见 103.3 坑 6）。

## 104. 回收区保留策略逐侧可配（UI + CLI）（2026-12-19）

### 104.1 背景与做法

- **背景**：回收区的三个阀（字节上限 / 保留天数 / 单轮条数）一直是**代码常量**
  （`RecycleCleanupPolicy`：10 GB / 30 天 / 1000 条），用户改不了；待办清单 #24 第 4 条。
  本轮产品拍板：**做成 UI 可配**，**默认上限 2 GB**、保留 **120 天**、单轮 **1000 条**，
  **逐侧各一份**（A 侧 / B 侧），**老任务也按新默认生效**（= 行为变更，如实记账）。
- **类型搬家**：`RecycleCleanupPolicy` 从 `FileSync.Storage.Recycle` 移到 **`FileSync.Abstractions.Endpoints`**
  （与 `RecycleEntry` 同居）。理由：它同时是**用户配置**（UI / CLI / 落盘的任务定义）与
  **运行时策略**（引擎执行清理），两层共用一个类型，才不会出现「UI 显示一套、引擎执行另一套」。
  `RecycleCleanupReport` 是运行时结果，留在 Storage。
- **数据链路**：`RecycleCleanupPolicy` → `TaskDefinition.RecycleCleanupA/B`（可空 = 未配置）
  → `TaskLoader` → `SyncTask.RecycleCleanupA/B` → `TaskWorkspace` → `ExecutionOptions.RecycleCleanupA/B`
  → `Executor.CleanupRecycleAreaAsync` **逐侧取策略**。
  UI 侧：`IpcConfigContracts.TaskConfig.RecycleCleanupA/B` → `TaskConfigService`（读写 + `SameConfig` 比较）
  → `UiConfigView` 六个输入框（`recycleMaxMbA/DaysA/EntriesA` + B 侧同款）。
- **CLI**：`task add` 新增六个选项
  `--recycle-max-mb-a|-b`（**单位 MB 整数**）、`--recycle-days-a|-b`、`--recycle-max-entries-a|-b`。
  非法值 = **用法错误**（退出码 2），不静默忽略；三项都不给 = 未配置（落盘 null，用默认值）。
- **校验**：`TaskValidation.ValidateRecyclePolicy` —— 字节上限 ≥ 0（0 = 不限）、
  保留天数 ≥ 0（0 = 不按时间清）、单轮条数 ≥ 1（0 会让回收区**永远不清理**，不许）。
- **可观测**：`task list --json` 新增 `recycleCleanup.a|b`，其中 `configured` 区分
  「未配置（用默认）」与「显式配成默认值」—— 用户要能看出哪个是默认值。

### 104.2 数字与验证

- **门禁**（2026-12-19）：Build 12 项目 **0 错误 0 警告**；
  Test **1703 项 = 1671 通过 / 32 跳过 / 0 失败**（新增 16 项）；Format 干净；
  随机模型 40 种子 **40/40 通过**。
- **新增测试** `tests/FileSync.Tests/RecyclePolicyTests.cs`（16 项）：默认值、CLI 逐侧配置、
  只给一项其余补默认、非法值退出码 2、策略落盘、手改 tasks.json 造非法形状被校验挡住、
  **引擎逐侧生效**（A 侧清、B 侧不清）、UI 三项空 = 未配置 / 只填上限 / 非法输入被挡 / 已有策略回显。
- **行为变更**：回收区默认上限 **10 GB → 2 GB**、保留 **30 天 → 120 天**。
  老任务没配过 → 直接吃新默认（产品 2026-12-19 拍板「是」）。

### 104.3 坑

1. **UI 主字段数是硬编码的**：`UiConfigView.MainFieldCountValue`（原 17）与 `UiConfigViewTests` 的
   `17 + 2` 断言都要跟着改 —— 少改一处，配置页就多一行错位的字段（或直接一条用例红）。
2. **上限以 MB 编辑、以字节落盘**：显示时**向上取整**（`(MaxBytes + 1MB - 1) / 1MB`），
   否则手改 tasks.json 造出的非整 MB 值会在 UI 里被抹掉一点上限。
3. **`Ref` 参数不能省**：`LoadRecycleTexts(ref a, ref b, ref c, policy)` ——
   字段传 `ref` 是允许的，但漏写 `ref` 编译期就报 CS1620。

### 104.4 没做

- **回收区落点改成 root 内 `.filesync-trash`**（产品已拍板，待办 #29）：本轮只做策略化，
  落点改造要动 F15 表述（规范只读）与扫描器排除。
- **路径选择控件换 `IFileDialog`**（待办 #30）。
- **任务状态目录膨胀修复**（待办 #31：`scan-*.idx` 无人清理）。
- 审计报告保留阈值（30 份 / 90 天）仍不可配（待办 #24 剩余一条）。


## 105. 回收区落点搬进同步 root 内的 `.filesync-trash`（2026-12-19）

### 105.1 背景与做法

- **背景**：产品 2026-12-19 拍板：**端点级状态（回收区 / 隔离区）搬进各自同步 root 内的保留目录**
  （本地侧 `D:\...\螺栓加热\.filesync-trash\`、NAS 侧 `Z:\...\螺栓加热\.filesync-trash\`），
  思路与 git 的 `.git` 一样；**任务级状态**（基线 / journal / 扫描索引 / 计划 / 日志）**留在
  `%LOCALAPPDATA%` 本地盘不动**。
  这一改直接消掉了用户最初那条报错：「A 侧数据目录（C:）与同步 root（D:）不在同一卷」。
- **落点**：`TaskLoader.ResolveEndpointStateRoot` 改为 —— **没配置 = `<root>\.filesync-trash`**（root 内），
  配置了才用配置值。默认落点**不预建目录**（回收区目录等到真要回收时才建）。
- **F15 拆成两条**（`StateRootGuard.EnsureEndpointStateRootAllowed`）：
  - **F15-a（不变）**：任务级状态目录仍**禁止**与任一 root 重叠；
  - **F15-b（新增）**：端点级状态目录**允许**落在 root 内的保留目录
    （就是 `<root>\.filesync-trash` 或其下），落在 root 内的其它位置（用户数据区）仍然拒绝。
  端点创建处（`WindowsFileSystemEndpoint.CreateProbed`）从 `EnsureNotOverlapping` 换成新规则。
- **同卷校验只对「显式配置」生效**：没配置时默认落点在 root 内 → 天然同卷 → 不再报跨卷；
  显式配到别处时仍要比卷身份（跨卷回收 = 复制 + 删除），报错文案里补了「或干脆删掉这个配置」。
- **扫描器排除扩到任意层级**：`Scanner` 对 `.filesync-trash` 从「只在 root 层」改成「任意层级」；
  `ScanOptions.ScannerVersion` **1.0 → 1.1**（语义变了 → 旧 checkpoint 一律作废，整轮重扫）。
- **隐藏属性**：回收区目录创建后尽力加 `FileAttributes.Hidden`（点开头只是命名约定，
  隐藏属性才让资源管理器默认不显示；SMB 不支持就算了）。

### 105.2 数字与验证

- **门禁**（2026-12-19）：Build 12 项目 **0 错误 0 警告**；
  Test **1711 项 = 1679 通过 / 32 跳过 / 0 失败**（新增 8 项）；Format 干净；随机模型 40 种子全绿。
- **新增测试** `tests/FileSync.Tests/EndpointStateRootTests.cs`（8 项）：端点状态目录可落在保留目录、
  root 内其它位置仍被拒、**远端 root 不配数据目录也能建任务**（旧行为是被拒）、显式跨卷仍被拒、
  任务级数据目录落 root 内仍被拒（F15-a 不变）、任意层级回收区目录不进索引、
  **删除的旧版本落在目标侧 root 内的回收区**、**root 里的回收区目录不会被同步到对端**。
- **旧任务兼容**：老任务的回收区在 `<data-root>\tasks\<id>\recycle` → 落点改造后**不再使用、不再清理**，
  但回收区页面的 Note 会如实告诉用户旧位置在哪、还有多少条（旧版本不会被自动搬：跨卷搬 = 复制 + 删除）。

### 105.3 坑

1. **扫描器不能把保留目录记成「跳过的路径」**：`OnSkippedPath` 会把本轮扫描标成**不完整**
   → 同步直接拒绝运行（`destructiveAllowed=false`）。而回收区目录**恰恰在 root 里** ——
   用旧写法（root 层也记成跳过）会让「凡是 root 里放过回收区目录的任务都跑不起来」。
   改成与临时文件同一种处理：**静默跳过**（它是保留名、从不进索引也不进基线，
   所以「本轮没观察它」不会产生任何删除结论）。
2. **扫描器版本必须跟着语义走**：排除规则从 root 层扩到任意层级 → `ScannerVersion` 必须 bump，
   否则旧 checkpoint 会被拿来续扫（新规则下不该剪的子树被剪了 → 「没观察到」会被读成「不存在」→ 删除结论）。
3. **回收的是「被删那一侧」**：删除从 A 传播到 B 时，**B 侧**的旧版本进 B 的回收区
   （端点各自的 root 内），不是 A 侧 —— 写用例时别搞反。
4. **「显式跨卷」的用例要有真跨卷**：本机临时目录与 root 都在 C: → 同卷 → 不会被拒；
   跨卷用例必须拿 UNC root（`\\nas\share\data`）对本地目录。

### 105.4 没做

- **旧回收区的自动迁移**：不搬（跨卷搬 = 复制 + 删除）；只在 UI 提示旧位置。
- **规范文档**：`docs/v3-低内存存储与扫描架构.md` §2.1 的 F15 表述要跟着改（**规范只读 → 待监督者拍板**），
  `docs/已知限制.md` / `docs/使用手册.md` 里关于 `--state-root-a` 与跨卷报错的描述同样待更新。
- `status --json` 的 `stateRoots` 仍显示**配置值**（null = 默认落点），未加「生效落点」字段。
- `IFileDialog` 现代文件夹对话框（待办 #30）、任务状态目录膨胀修复（待办 #31）未做。


## 106. 文件夹选择框换成现代 IFileDialog（待办 #30，2026-12-19）

### 106.1 背景与做法

- **背景**：产品 2026-12-19 拍板把 `SHBrowseForFolderW` 换成资源管理器风格现代对话框 `IFileDialog`（待办 #30）。
  约束：自绘 Win32 + 纯 P/Invoke，NativeAOT 下**内置 COM 互操作不可用、也不能引 WinRT** → 手写 COM vtable。
- **怎么调**（`src/FileSync.Ui/Win32FolderPicker.cs`）：
  - `CoCreateInstance(CLSID_FileOpenDialog, IID_IFileOpenDialog)` 拿到接口指针；
  - 读 vtable → 按槽位 `Marshal.GetDelegateForFunctionPointer<T>` 转委托调用（`[UnmanagedFunctionPointer(StdCall)]`）；
  - GUID / 槽位逐个对过 Windows SDK（`ShObjIdl_core.idl` / `.h` 的 `IFileOpenDialogVtbl` / `IShellItemVtbl`）：
    `Release=2`、`Show=3`、`SetOptions=9`、`GetOptions=10`、`SetDefaultFolder=11`、`SetFolder=12`、`SetTitle=17`、
    `GetResult=20`、`IShellItem::GetDisplayName=5`；
  - 选项 `FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST`；
  - 初始目录：`SHCreateItemFromParsingName` → `IShellItem` → `SetFolder` + `SetDefaultFolder`；
  - 取结果：`GetResult` → `IShellItem::GetDisplayName(SIGDN_FILESYSPATH)` → `CoTaskMemFree`；
  - 用户取消（`HRESULT_FROM_WIN32(ERROR_CANCELLED) = 0x800704C7`）是正常结局，**不回退**；
    建不出来 / 配置或显示失败 → **回退旧 `SHBrowseForFolderW`**（原实现整段保留为 `PickLegacy`）。
- **线程**：文件对话框 COM 类是 Apartment 线程模型；UI 主线程本来就是 STA，`Pick` 开场仍
  `CoInitializeEx(APARTMENTTHREADED)`（已初始化返回 `S_FALSE` 也照样计数）。

### 106.2 数字与验证

- **门禁**（2026-12-19）：Build 12 项目 **0 错误 0 警告**；
  Test **1714 项 = 1682 通过 / 32 跳过 / 0 失败**（新增 3 项）；Format 干净；随机模型 40 种子全绿。
- **AOT 复核**：`publish-local.ps1 -NativeAot -Runtime win-x64` 三个项目 **0 告警**
  （`FileSync.Ui.exe` 5,155,328 B，上一轮 5.07 MB）。
- **新增测试** `tests/FileSync.Tests/Win32FolderPickerTests.cs`（3 项）：
  1. COM 槽位号常量 == SDK `IFileOpenDialogVtbl` 基准表（反射读 const）；
  2. 三个 GUID == SDK 值；
  3. **真 COM 不弹窗的集成用例**：在后台 STA 线程用生产代码建 `IFileOpenDialog` + 配置步骤，
     再用**测试侧独立一份 vtable 走法**读回：`GetOptions` 含三个选项、`GetFolder` → `GetDisplayName`
     == 临时目录路径。槽位错一格就会读错或崩 → 立刻红。
- **没测到的一环**：`Show` 之后用户点选的路径取回（要弹模态框）—— 留给真机点一次。

### 106.3 坑

1. **`SHBrowseForFolderW` 不能删**：它是回退路径；`Win32UnicodeInteropTests` 的 A/W 门禁仍管着它
   （必须 W 版本 + `ExactSpelling = true`）。
2. **`CoCreateInstance` / `SHCreateItemFromParsingName` 没有 A/W 变体**（无后缀导出），仍要写
   `EntryPoint + ExactSpelling = true`（沿用既有互操作门禁口径）。
3. **测试里别开弹窗**：只测创建 + 配置 + 读回，不调 `Show`；文件对话框 COM 类要求 STA 线程
   （`CoInitializeEx(APARTMENTTHREADED)`，用 `Thread.SetApartmentState` 会被 CA1416 拦）。
4. 上一轮会话里手抄的 CLSID `{DC1C8A9B-…}` 是**错的**（没查 SDK 凭空写的）；正确的是 SDK 的
   `DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7`（本机 `HKCR\CLSID\{DC1C5A9C-…}` 注册表也印证，
   `InprocServer32` = `comdlg32.dll`，`ThreadingModel = Apartment`）。

### 106.4 没做

- 待办 #31（任务状态目录膨胀）、#29 剩余四条（旧回收区迁移 / 规范文档 / `stateRoots` 生效值 / 清理器边界）未做。
- 现代对话框的真机点击验收（选目录 / 取消 / 新建文件夹）留给真机点一次。



## 107. 任务状态目录瘦身：旧扫描索引清理 + 总量上限 + 审计（待办 #31，2026-12-20）

### 107.1 背景与做法

- **背景**：`scans/<侧>/scan-<epoch>.idx` **每轮生成一份，旧索引从不删**
  （扫描器只清 `scan-*.idx.tmp` 与 checkpoint），`plans/plan-<id>.plan` 每轮也生成一份也不删，
  任务状态目录**没有任何上限**（待办 #31）。结果是状态目录一轮轮变大，且没人说得清哪一份还能用。
- **新组件**：`src/FileSync.Storage/Cleanup/StateArtifactPruner.cs`（放在 Storage 层：
  它只依赖 Abstractions 的 `IStateStore` 与 Storage 自己的布局 / checkpoint 知识，不碰引擎）。
- **三条纪律**（缺一条就会变成「删用户文件」）：
  1. **只删自己生成的**：只认本工具的命名 ——
     `scans/<侧>/scan-<32 位十六进制>.idx`、`plans/plan-<32 位十六进制>.plan`（含 `.tmp` / `.dir-delete` 临时段）、
     `scans/spill/**/run-*.tmp`。名字对不上的一律不碰（用户 / 第三方工具的文件）。
  2. **只删不在用中的**：
     - **被 checkpoint 指着的部分索引受保护**（中断的扫描要靠它续扫）；
     - **最后修改时间在 `MinimumAge`（默认 10 分钟）内的文件一律视为在用**。
  3. **删了要留证据**：**先落审计记录再删**（与永久删除审计同一纪律）——
     新记录类型 `StateRecordType.StateArtifactPruned`（路径 / 种类 / 字节 / 理由 / 时刻），
     并加进 `JournalCompactor.NeverDrop`：**压缩不许吃掉「删了什么」的证据**。
- **两步清理**：
  1. **常规**：删掉不再被使用的旧扫描索引（上一轮 / 上上轮的产物）；
  2. **超上限**：状态目录总量 > `MaxTotalBytes`（默认 **4 GB**）时，按最旧优先继续清理自己生成的产物
     （计划文件 / 溢写段 / 剩余索引）。计划文件**不在常规清理范围**里 —— 它是那一轮的取证材料，
     只在总量超限时才按最旧清。
- **接线**：`SyncEngineOptions.StatePrune`（**null = 不做**，默认关）→
  `TaskWorkspace.BuildEngineOptions` 装配（数据根 + 默认 4 GB 上限）→
  引擎在**每轮开头**调用（`RunRoundAsync` 开头）→ 结果挂在 `SyncRunResult.StatePrune`（可观测）。
- **为什么放在轮次开头而不是轮次末尾**：轮次末尾那一轮的扫描索引**可能正被预览流程读着**
  （Host 的 `BuildPreviewAsync` 在同步轮次返回后才去读 `result.ScanA.IndexPath`，
  而**预览轮次不拿租约** —— 它只读不写）→ 末尾删 = 把别人正在读的文件删掉。
  开头删时，上一轮的索引已经没人要了（预览索引早就落成 `preview/*.jsonl` 了）。
- **失败不许影响同步**：清理是 housekeeping，IO / 权限失败一律被吃掉（`PruneStateAsync`），
  最坏结果只是状态目录继续变大，绝不能把已经成功的同步变成失败。

### 107.2 数字与验证

- **门禁**（2026-12-20）：Build 12 项目 **0 错误 0 警告**；
  Test **1727 项 = 1695 通过 / 32 跳过 / 0 失败**（新增 13 项）；Format 干净；随机模型 40 种子全绿。
- **新增测试** `tests/FileSync.Tests/StatePruneTests.cs`（13 项）：
  1. 旧扫描索引下一轮开头被删（两侧都删）；
  2. **续扫要用的部分索引受保护**（写了真 checkpoint 指着它 → 不删，且进 `Skipped` 明细）；
  3. checkpoint 本身永远不被删；
  4. 刚写完的索引视为在用（默认 10 分钟门槛）；
  5. **超上限按最旧先清**（总量 4000 / 上限 2500 → 删最旧两个计划，最新的留下；
     非候选的 `journal/state.log` 占着空间也不许删）；
  6. 没超上限时计划文件不动；
  7. **清无可清时如实报告仍然超限**（不许假装达标）；
  8. **不认识的文件一律不动**（`notes.txt` / `plans/keep-me.txt` / `scans/a/scan-notanepoch.idx`）；
  9. 溢写段（`run-*.tmp`）属于自己生成的产物，会被清；
  10. **每个被删的文件都有审计记录**（真 journal 落盘 → 读回校验路径 / 种类 / 字节 / 理由 / 任务号）；
  11. **审计记录压缩后必须保留**（进 `NeverDrop` 的实测）；
  12. **引擎跑两轮 → 上一轮的索引被删掉**（真文件系统端到端：每侧只剩本轮那一份；
      计划文件按上限清 → 两轮各留一份）。
- **AOT 复核**：`publish-local.ps1 -NativeAot -Runtime win-x64` 三项目 **0 告警**
  （Host 9,579,520 B / Ui 5,155,328 B / Launcher 2,378,752 B），产物 `version` 冒烟通过。
  新增的 JSON 载荷走源生成上下文（`StorageJsonContext.StateArtifactPrunedPayload`），反射式 JSON 仍是编译错。

### 107.3 坑

1. **「删旧索引」不能放在轮次末尾**：预览流程在轮次返回**之后**才读那一轮的索引，
   而预览轮次不拿租约 → 末尾删会把预览读崩。开头删才是安全的那一侧。
2. **续扫索引必须自己去找**：清理器不知道「哪份索引还在续扫」——
   得去读每个侧目录里的 `scan.ckpt`，看它指向哪个 `PartialIndexFileName`，那个文件受保护。
   忘了这一步 = 续扫的前提被清掉（不会错，但会退化成整轮重扫）。
3. **`MinimumAge`（10 分钟）不是保守，是必需**：预览轮次只读不写、不拿租约，
   与正式轮次可能重叠；没有年龄门槛就会出现「清理器把预览正在读的索引删了」。
   代价只是多留几分钟的旧产物。
   （还有第二道保险：**正在被写 / 被读的索引删不掉** —— 扫描器写索引用 `FileShare.None`、
   读索引用 `FileShare.Read`，都不给删除共享，Windows 上 `File.Delete` 会直接失败，
   清理器捕获后跳过。年龄门槛补的是「写完了、还没被读」那一小段窗口。）
4. **审计必须「先落再删」**：journal 追加与 `File.Delete` 之间有一个窗口，
   顺序反了就可能「删了但没有证据」。这条与永久删除审计同源，别图省事调换。
5. **回收区条目的「创建时间」取的是文件最后写入时间**，不是日期桶 ——
   写「过期条目」的测试时按日期桶想当然会造出「没过期」的条目（用例第一次就是这么红的）。
6. **枚举状态目录要能跳过打不开的目录**：共享掉线 / 权限拒绝时 `Directory.GetFiles` 会抛，
   清理器必须跳过而不是让整轮同步失败（它只是 housekeeping）。

### 107.4 没做

- **上限与门槛暂不可配**：`MaxTotalBytes`（4 GB）、`MinimumAge`（10 分钟）、`MaxFilesPerPass`（200）
  都是代码常量，CLI / UI 没有入口（另开待办）。
- **journal 段没有可清的东西**：当前实现是**单文件** `journal/state.log`
  （`StateLayout.JournalSegmentPath` 定义了但没有任何写入方），因此不存在「过期 journal 段」；
  journal 的体积由既有 `JournalCompactor` 压缩负责（`journal --compact`）。
- **预览索引（`preview/*.jsonl`）不由本清理器管**：Host 侧自己只留最新一份
  （`DeleteOtherPreviewIndexes`）；它们计入总量，但不进候选集（正在被 UI 读）。
- **状态目录总量没有暴露到 `status --json`**：现在只能看到 `planFileCount` 等分项，看不到总量与上限。


## 108. 回收区生效落点可见 + 清理器边界 + FOS_NOCHANGEDIR（待办 #29 剩余，2026-12-20）

### 108.1 背景与做法

- **背景**：待办 #29 还剩三条能编码的 + 一条已决定不做的。
- **`status --json` 加「生效落点」字段**（`effectiveStateRoots`）：
  - `stateRoots` 显示的是**配置值**（null = 用默认落点），用户看到 null 会以为「没落点」；
  - 新字段显示**实际生效**的路径（默认 = `<root>\.filesync-trash`，§105 的产品决定）；
  - **只加不改**：既有字段一个没动（`--json` 兼容是契约）。
  - 文本输出多两行，明确说这是「默认（跟着 root 走）」还是「显式配置」。
  - **刻意不建目录**：`status` 是只读命令，读一下状态不该在用户的盘上留痕迹，
    所以另写了一份**无副作用**的落点解析，没有复用 `TaskLoader.ResolveEndpointStateRoot`
    （那份会 `Directory.CreateDirectory`）。
- **回收区清理器边界**（补用例，行为本来就对）：
  - 回收区目录在**用户的同步 root 里**（`<root>\.filesync-trash`），用户 / 第三方工具完全可能往里放东西；
  - 清理器只删**台账登记的条目**（三段式 `<yyyyMMdd>/<OperationId>/<原名>`）；
  - **认不出来时的默认动作是「不动」，不是猜** —— 猜错一次就是「用户的文件被工具删了」，
    而工具没有权利替用户做这个决定。
- **`IFileOpenDialog` 补 `FOS_NOCHANGEDIR`（0x8）**：
  不加这一条时，选一个文件夹会让进程的工作目录跳过去 ——
  对一个后台还跑着同步的 Host 来说，后续所有相对路径解析的基准都变了。
- **旧回收区自动迁移**：**不搬**（跨卷搬 = 复制 + 删除），只保留 UI 提示 → 无需编码，本轮只记档。

### 108.2 数字与验证

- **门禁**（2026-12-20）：Build 12 项目 **0 错误 0 警告**；
  Test **1731 项 = 1699 通过 / 32 跳过 / 0 失败**（新增 4 项）；Format 干净；随机模型 40 种子全绿。
- **新增测试**：
  - `tests/FileSync.Tests/RecycleCleanupBoundaryTests.cs`（2 项，真文件系统 + 真 `WindowsFileSystemEndpoint`）：
    ① 过期的台账条目被删，而**用户直接放在回收区根下的文件**与
    **日期桶不合规的目录下的文件**都不动；② 没过期的条目不被删。
  - `tests/FileSync.Tests/HostCliTests.cs`（2 项）：`status --json` 的 `effectiveStateRoots` ——
    默认落点 = `<root>\.filesync-trash`（且既有 `stateRoots.a` 仍是 null = 配置未改）；
    显式配置时生效落点 = 配置值。
  - `tests/FileSync.Tests/Win32FolderPickerTests.cs`：补一条断言 —— 真 COM 读回 `GetOptions`
    必须含 `FOS_NOCHANGEDIR`（0x8）。
- **AOT 复核**：`publish-local.ps1 -NativeAot -Runtime win-x64` 三项目 **0 告警**，产物 `version` 冒烟通过。

### 108.3 坑

1. **回收区条目的「创建时间」取的是文件最后写入时间**，不是日期桶 ——
   造「过期条目」必须显式设 mtime，否则条目看起来是新的（用例第一次就是这么红的）。
2. **显式 `--state-root-a` 不能配到同步 root 里的非保留目录**：F15-b 会拒（退出码 3）。
   写「显式配置生效落点」的用例时，别把配置值配到 root 里。
3. **`status` 不能直接调 `TaskLoader.ResolveEndpointStateRoot`**：那会建目录（只读命令不许留痕迹），
   而且共享掉线时它会抛端点异常 —— `status` 的契约是「端点挂了也能用」。
4. **`FOS_NOCHANGEDIR` = 0x8**：它是标志位里最小的一位，容易写成 0x80（那是 `FOS_PATHMUSTEXIST`）。

### 108.4 没做（**规范文档同步：`docs/` 只读，待监督者拍板**）

- **要改的文档点**（逐条列出，供监督者决定）：
  1. `docs/v3-低内存存储与扫描架构.md` §2.1：**F15 已拆两条** ——
     任务级状态目录仍禁止与任一同步 root 重叠；端点级状态目录**允许**落在 `<root>\.filesync-trash`（或其下），
     落在 root 内其它位置仍拒绝。
  2. `docs/使用手册.md` §2.2 / §2.3 / §2.4 / 附录第 3 行：
     ① 默认落点已改成 root 内 `.filesync-trash` → 「远端 root 必须配 `--state-root-b` 才同卷」的老表述要改成
     **「默认就同卷」**；② 只有**显式配置**时才校验同卷（跨卷报错文案要补「或干脆删掉这个配置」）；
     ③ F15 的表述要拆两条；④ 回收区默认阈值 **10 GB / 30 天 → 2 GB / 120 天**（§104 已落）。
  3. `docs/已知限制.md`（回收区默认阈值那段）：10 GB / 30 天 → 2 GB / 120 天。
- **真机验收未做**：`IFileOpenDialog` 的真机点选（选目录 / 取消 / 新建文件夹 / 初始目录定位）
  **本轮没有桌面会话，未做** —— 如实记「未验过」，不假称验过（§106.4 已记过一次，仍未做）。
- **状态目录上限 / 门槛仍不可配**（拆到待办 #32）；状态目录总量仍未暴露到 `status --json`。


## 109. NAS 验收：WSL Samba 等价环境，32 项跳过用例全跑（2026-12-20）

### 109.1 背景与做法

- **背景**：门禁里 **32 项 SMB / NAS 用例长期整体跳过**（没有 `FILESYNC_PROBE_SMB_ROOT` 就跳过），
  「跳过不代表 NAS 验收」写进了 `docs/已知限制.md` 与 `tests/FileSync.Tests/README.md`。
  真 fnOS NAS（`192.168.1.101`）**不在本机网段**（§62.5 已登记），
  仓库自带 `tools/smb-lab/`（WSL2 Samba）就是为此准备的等价环境。
- **做法**：
  1. **起 WSL Samba**（`tools/smb-lab/setup-wsl-samba.sh`）：共享 `filesync`，账号 `probeuser`，
     Windows 侧 `net use` + `cmdkey` 下发凭据；
  2. **把 32 项全部跑起来**：设 `FILESYNC_PROBE_SMB_ROOT`（UNC 根）与
     `FILESYNC_PROBE_SMB_DENIED_ROOT`（权限被撤销的远端目录）；
  3. **能力探测**：`tools/FileSync.Experiments endpoint --root <UNC>`；
  4. **权限撤销 / 断联诊断**：手工复现，拿真实错误码与措辞；
  5. **偶发红定位**：A/B 对照旧提交（`git worktree`），确认归属。
- **权限撤销怎么在 Samba 上等价模拟**：fnOS 上必须由**管理员在设备上撤销 ACL**
  （客户端改 ACL 不生效、撤销凭据不可逆）；Samba 上用 **POSIX 权限位**等价：
  目录 `0755` + 文件 `0444`（**可读可列、不可写**）→ 写入被服务端拒（Win32 5）。

### 109.2 数字与验证

- **门禁**：
  - 常规（无 SMB 环境）：**1731 项 = 1699 通过 / 32 跳过 / 0 失败**；
  - **NAS 环境（WSL Samba）**：**1731 项 = 1731 通过 / 0 跳过 / 0 失败**（收口那轮 44 s）；
  - SMB 定向 75 项：**全绿**（同一轮里唯一红过的「子目录递归通知」在**全量并发**下偶发，单跑 10/10 全绿）。
- **32 项逐类结果**（全绿）：
  SMB 端点能力画像 8 · SMB 变化通知 10 · SMB 远端诊断 2 · **NAS 验收矩阵 6** ·
  映射盘等价 3 · 远端侧 SMB 事件源接线 1 · 真机凭据 2。
- **能力探测结论与 fnOS 实测一致**：原子创建可用 / **`FileRenameInfoEx` 不可用**（Win32 87）
  → 提交路径必须走降级协议 / 降级协议可执行 / USN 不支持 / ADS 不支持 / 大小写不敏感 /
  长路径需 `\?\UNC\` / 时间戳 100 ns / 文件 ID 重开与改名后稳定。
- **诊断复核（与 fnOS §16 对齐）**：

  | 场景 | 退出码 | 真实错误码 | 措辞 |
  |---|---|---|---|
  | 共享名不存在 | 6 | **Win32 67** | 「共享或主机不可达（共享名/主机名不对、NAS 掉线或凭据失效）」 |
  | 目录不存在 | 6 | **Win32 3** | 「路径不存在（共享可达，但该目录没有建…）」 |
  | 写权限被撤销 | 6 | **Win32 5** | 「目录不可写或权限不足（凭据/ACL 问题，不是配置写错）」 |

  三档都**本地文件一个不少**、**远端文件一个不少**。
- **报告**：`docs/experiments/24-nas-smb-lab-WSL-Samba等价验收.md`（含环境、复现步骤、差异表）。

### 109.3 坑

1. **Git Bash 里 UNC 必须四个反斜杠**（`\\IP\share`）：折成单反斜杠会被 MSYS 当成本机路径
   （`E:\IP\share`）→ 伪装成「SMB 用例失败」，排查方向会被带偏。
2. **`\localhost\C$` 这条路在本机不通**：WSL 的 `smbd` 监听的是 WSL 网段 IP，
   要用 `net use` + 显式凭据（`guest ok` 在 `map to guest = Never` 下不生效）。
3. **Windows PowerShell 5.1 读无 BOM 的 UTF-8 脚本会因中文乱码而解析失败**：
   实验脚本一律写成纯 ASCII（`[char]92` 拼反斜杠），输出用 `Out-File -Encoding utf8`。
4. **`SmbEndpointCapabilityTests` 在共享根上探测会留下 `filesync-probe-*` 目录**：
   探测的临时目录建在**探测根**里 —— 根目录不可写时（权限撤销夹具）探测直接失败并报「端点不可用」，
   诊断里的路径是**探测临时目录**而不是业务文件（别被这个路径误导成「写 keep.txt 被拒」）。
5. **A/B 要用 `git worktree` 跑旧提交**：旧提交的测试数是 1714（少 17 项），比较时看**红在哪**而不是总数。

### 109.4 没做

- **真 fnOS NAS 复测**：设备不在本机网段（§24 的差异表列了必须复测的点：SMB 3.0.2 特性、
  ACL 撤销语义、内核通知 vs inotify、掉电持久化、多客户端并发）。
- **`HostCliMonitorTests.变化提示会触发一轮同步` 的既有 flake**：本轮**只定位、未修**
  （§24 §7.2 给了三条修法建议；改测试属于「放宽断言」，AGENTS.md 明令禁止）。
- **Samba 侧掉电持久化 / 断电标定**：无法验证，沿用历史真机结论。


## 110. 真 NAS（fnOS）验收：32 项跳过用例全跑 + 长驻监控的端点发现延迟（2026-12-20）

### 110.1 背景

§109 用 WSL Samba 做等价环境把 32 项跳过用例跑通，但那**不是 NAS**。
当天真 fnOS NAS（`192.168.1.101`）恢复可达，于是把同一套验收在**真 NAS** 上重跑，
并借机复测 §16 的断联标定、回收区与第三方修改语义。

### 110.2 数字

- **门禁（真 NAS）**：**1731 项 = 1730 通过 / 1 跳过 / 0 失败**（42 s）。
  唯一跳过项是「权限被撤销」（还需要 NAS 侧只读共享，§110.4）。
  32 项跳过用例**全部跑起来**；其中 `MappedDriveEquivalenceTests` 3 项的夹具
  **自己 `net use` 到真 NAS** → 这 3 项是在真 NAS 上真跑的。
- **能力探测**：与 §04 历史真机实测**一致**（原子替换 `FileRenameInfoEx` 不支持 → 降级提交协议；
  USN 不支持；大小写不敏感；时间戳 100 ns；文件 ID 改名后稳定；仅空目录可回收）。
  **唯一差异：这台 NAS 支持 ADS**（Samba 不支持）→ 推导能力集合与 Samba 逐项相同。
- **诊断三档**（与 §16 同机标定一致）：共享名不存在 = **Win32 67**、目录不存在 = **Win32 3**、
  写权限被撤销 = **Win32 5**；三档都**退出码 6**、**两端文件一个不少**。
- **断联标定**：远端目录被移走 → exit 6 + Win32 3、本地文件在、远端零删除；
  远端回来但**是空的** → exit 0，**远端被自动补齐**，**本地一个没删**（不误判成「用户删了」）。
- **第三方修改零丢失**：绕过 FileSync 直接改 NAS 上的文件 → 远端内容**没被覆盖**，
  变化按「谁变谁说了算」传播，**两边旧版本都进各自回收区**。
- **回收区语义**：删除进回收区（不是真删）；**非空目录删除被拒绝、不递归**。
- **`status --json` 的 `effectiveStateRoots`**（§108 新字段）在真 NAS 上正确：
  `\192.168.1.101\filesync\<root>\.filesync-trash`。

### 110.3 本轮最重要的产出：长驻监控的端点发现延迟（§25 §8）

**现象**：长驻 `monitor` 跑着时把远端目录改名移走 →

- 扫描 B 侧的 SMB 调用**一直阻塞**（插桩定位到 `scanBoth start / scan A done` 之后没有 B），
  直到 SMB 客户端自己超时（≈60 秒）才抛 `ERROR_PATH_NOT_FOUND`；
- **从远端消失到客户端知道端点不可达 = 64.4 秒**，这 64 秒里 monitor **一条诊断都不打**；
- **同一目录用新进程跑 `sync --run` 立刻报错**（exit 6 + Win32 3）——
  因为新进程**建端点时做能力探测**，几十毫秒就知道远端没了；
- **不是 fnOS 特有**：WSL Samba 上**同样复现**；
- **对照：NAS 整体掉线**（Samba 上 `systemctl stop smbd`）**不挂**，扫描读到**客户端缓存里的陈旧视图**
  （`entries=1, complete=True`），monitor 于是报「0 项计划（周期触发）。」**成功** → 掉线可能长时间静默。

**根因**：扫描/枚举**没有端点级 IO 超时**，挂多久由 SMB 客户端决定；
长驻进程又只在**建端点时**探测一次，之后只能靠扫描发现。

**数据安全未被破坏**：陈旧视图只会让引擎「以为远端还在」，不会产生删除动作；
远端真被清空时 `EmptySideGuard` 会拦（实测报「B 侧扫描完整但观察到 0 个条目……已拒绝执行」，
退出码 5，要人确认）。**受影响的是可观测性**：不可达最长 64 秒才被发现，NAS 整体掉线时可能一直静默。

**建议（本轮未实施，等拍板）**：① 给端点 IO 加超时（挂住 → 立刻按 `EndpointUnavailable` 处理）；
② 长驻进程周期性重新探测端点（几十毫秒 vs 64 秒）；③ 引擎内对「端点不可达」不做 20 次/60 秒重试。

### 110.4 坑与未做

1. **权限撤销那 1 项在真 NAS 上做不了**：fnOS 的 ACL 撤销必须由**管理员在设备上**做
   （客户端改 ACL 不生效、撤销凭据不可逆）；当前会话是**非管理员 `QFZ`**，
   共享根下所有目录对它都可写，**找不到现成的只读目录**。
   → 需要 NAS 侧建一个**只读共享**，再用 `\192.168.1.101\<只读共享>` 当 denied root 复跑。
2. **Windows PowerShell 5.1 读无 BOM 的 UTF-8 脚本会因中文乱码而解析失败**：
   实验脚本一律 ASCII-only（反斜杠用 `[char]92` 拼），输出用 `Out-File -Encoding utf8`。
3. **`Rename-Item` 改远端目录名后，客户端会先读到一段陈旧视图**（`entries=1`），
   之后才变成阻塞 —— 观察到的「先成功、后卡住」不是错觉。
4. **未做**：掉电持久化 / 断电标定（真 NAS 上无法制造）；跨机租约与多客户端并发（只有一台客户端机器）；
   **ADS 建模决策**（这台 NAS 支持 ADS、Samba 不支持 → 排除还是单独建模，待办 #34）。
5. 探针目录用完即删（`filesync-*-probe*`）；历史实验留下的 `cn-sub-*`、`filesync-cal-*-hidden`、`keep.txt` **不动**。

### 110.5 报告

`docs/experiments/25-nas-live-fnOS真机验收.md`（含环境、门禁数字、能力表、诊断表、
断联标定、第三方修改、回收区，以及 §8 的完整时间线）。


## 111. 用户报「UI 配好任务后没把 A 同步到 B」：是**没触发**，不是跑失败（2026-12-20）

### 111.1 结论

**按现在的程序逻辑，这属于预期行为**：UI 只负责**配置与查看**，**不触发同步**；
没有别的进程去跑 `sync --run` / `monitor`，就永远不会有复制动作。

### 111.2 实测（当前发布版 `Publish\Release-aot\FileSync.Host.exe`）

| 场景 | 实测结果 |
|---|---|
| 本地 A（3 个文件 + 1 个子目录）→ 本地 B（空），`sync --run` | **正常**：exit 0，「计划：4 项（复制 3、删除 0、无需处理 0）」，B 侧拿到 `f1.txt` / `f2.txt` / `sub\f3.txt` |
| 同上，走 `monitor --interval 5s` | **正常**：第 1 轮「4 项计划（启动对齐）」，第 2 轮起 0 项；B 侧 4 项齐全 |

→ **「A 有内容 + B 为空 → 把 A 复制到 B」这条路径本身是对的**（含子目录）。

### 111.3 为什么用户看不到同步（代码事实）

1. `UiAction` 枚举里**没有「同步」动作**（`src/FileSync.Ui/UiLayout.cs`）—— UI 只有配置、日志、文件双列；
2. UI **不调 IPC 的 `StartSync`**（全仓 grep：`StartSync` 只在 Host 的 IPC 协议与 Abstractions 契约里出现）；
3. UI 的文件双列是 **`StartPreview`（预览）**，不是执行 —— 看到文件列表 ≠ 已同步；
4. Host 后台服务启动后**不会自动开监控**：`SessionHost` 被动等 IPC 请求，
   `SyncRunManager` 只在收到 `StartSync` 时跑一轮；
5. 唯一常驻自跑的是 **`monitor` / `monitor serve`**，而 `autostart` **只生成注册物、不代装**。

### 111.4 怎么触发 / 怎么判断

- 单次：`filesync sync --task-id <id> --run`（`--preview` / `--run` **必须且只能给一个**）；
- 常驻：`filesync monitor --task-id <id>`（前台）或 `monitor serve --task-id <id>`（崩溃重启 + 日志轮转）；
- 开机自启：`filesync autostart …` 只生成任务计划注册物，**还要用户自己去任务计划里启用**；
- 一眼分辨「没触发」与「跑失败」：UI 工具条上的**「上次同步」显示「从未」** = 一次都没跑过；
  CLI 看 `status --task-id <id>` 的 `lastRun`。

### 111.5 另一个可能：远端为空时的「保护」

若 B 是**远端 NAS** 且**基线里已经有这些文件**（之前同步过）而 B 现在被清空，
引擎按「远端被清空」处理：**拒绝执行删除**并以退出码 5 结束（提示「疑似共享未挂载…请加
`--confirm-empty-side`」）。这是有意保护（防把本地文件当「用户在 NAS 上删了」而删掉），
不是缺陷 —— 但同样表现为「没同步」，需要区分。
（另：2026-12-20 当天真 NAS `192.168.1.101` 已离线，ping 100% 丢包；若 B 在 NAS 上，自然同步不了。）

### 111.6 结论与后续

- **同步逻辑无需改动**；缺的是**触发入口** → 新增待办 **#36**（UI 加「立即同步」按钮走已有的
  `StartSync` IPC，或保存任务时提示「需要启动 monitor 才会自动同步」）。两者都不改引擎语义。
- 本轮**未改任何生产代码**（`git diff` 为空）。


## 112. UI：首次配置完成即同步 + 任务列表拆 A/B 目录列 + 去掉右侧说明板块（2026-12-20）

用户报（见 §111）：在 UI 里配好 A/B 后**什么都没发生**。那一轮只补了文档与待办 #36，
本轮真正把「配完就同步」做出来，同时按用户要求改了三处布局。

### 112.1 「立即同步」：为什么必须绕一圈「先预览再执行」

Host 的 `StartSync` **硬性要求** `PreviewRunId` + `Fingerprint`，执行前会重新扫描并比对指纹，
不一致就拒绝（预览已过期）——这是防「按旧清单执行破坏性操作」的约束，不是 UI 能绕开的。
所以 UI 的「立即同步」实际是三步：

1. `StartPreview` → 轮询 `GetRunProgress` 到完成 → 拿 `RunId` 与 `Fingerprint`；
2. `StartSync(TaskId, PreviewRunId, Fingerprint, KeepBoth)`；
3. 轮询同步运行到结束，报告「成功 / 失败 / 跳过」。

代价要说明白：**用户点一次「立即同步」实际跑两轮扫描**（预览一次、执行前验一次）。
这是契约决定的，不是实现偷懒。`KeepBoth` 是唯一在引擎里有语义的策略
（`PreferA/PreferB/NewOnly` 会被 Host 明确拒绝，见 `docs/待办清单.md` #25）。

### 112.2 三个入口

| 入口 | 位置 |
|---|---|
| 「立即同步」按钮（主操作色） | 任务列表工具条；文件双列工具条 |
| `Ctrl+Enter` | 两个画面都吃（**先于**普通 Enter 判定，否则会和「打开」撞键） |
| 新建任务成功后**自动跑一轮** | 首次配置完成的场景，正是用户报的那条路 |

`Ctrl+Enter` 在 `OnKeyDown` 里单独判修饰键，**不进** `UiKeyMap.Translate`：
后者签名只有 `(virtualKey, shift)`，硬塞 Ctrl 会污染所有画面的键位表。

### 112.3 线程模型与取消

与文件双列预览同一套：**后台线程做 IPC，UI 线程只收结果**（`PostToUi`）。
新增 `Win32Window.SyncNow.cs`（partial），`_syncNowVersion` 丢弃过期回调，`_syncNowCts` 在
`Dispose` 里取消 —— UI 线程绝不阻塞等命名管道（WORKLOG §92 的硬约束）。

同步结束后：任务列表重取当前页（状态 / 上次扫描时间变了），文件双列**自动重算差异**
（旧预览已经不代表现状）。

### 112.4 任务列表：目录拆成「文件夹 A / 文件夹 B」两列

`UiTaskColumn` 从 6 列变 8 列：
`名称 | 文件夹 A | 文件夹 B | 方向 | 状态 | 冲突 | 恢复 | 上次扫描`。

宽度策略（`UiTaskColumns`）：

- **固定列收窄**：方向 72→56、数字 48→42、上次扫描 104→96（用户说「概览列可以变窄」）；
- **目录列吃剩余宽度**：名称拿剩余宽度的 34%，剩下 66% 由 A/B 等分；
- 名称列最小 120px、目录列最小 140px，都不满足就按 `DropOrder` 丢列。

`DropOrder` 明确把目录列排在**最后两位**（`… Direction, RootB, RootA`）——
用户要求「路径尽量不截断」，所以宁可先丢状态 / 方向，也不先丢路径。

目录列用 `DT_PATH_ELLIPSIS`（`0x00004000`）而不是 `DT_END_ELLIPSIS`：真放不下时在**分隔符处**缩，
末尾文件名保住，比从句尾切半拉文件名好读。

### 112.5 顺手修掉的一个真 bug：`UiTaskColumns.Compute` 会算出空表

改列时 51 项列测试里 1 项红（`高DPI下列宽按比例放大(192)`）。
根因：循环条件是 `(nameOk && rootOk) || dropped.Count >= DropOrder.Length`，
而 192% DPI 下 `RootMinWidthPx` 的缩放值超过可用宽度 → 一直丢列到 `dropped.Count == 7`，
但 `Name` 列仍保留 → 固定列全没、`Build` 里再按 `dropped` 决策，**状态列等固定列全消失**。

修法：把「剩余宽度怎么分」抽成 `SplitRemainder`（`Compute` 与 `Build` 共用同一套算法，
避免「判够不够」与「真画多宽」差 1px 导致表头与数据列错位），并在 `dropped.Count` 用尽时
**保留名称列吃全部宽度**，绝不出现空表。

同时那条测试本身也过度约束了：它用固定 1100px 断言「192% 下状态列一定还在」——
高 DPI 下同样的客户区像素本来就装不下同样多的列，丢列是**正确行为**。
改成在 2400px 下比较「两种 DPI 都存在的固定列」的宽度比例，断言的才是 DPI 缩放关系。

### 112.6 任务列表去掉右侧「快捷键与操作说明」板块

用户要求：F1 帮助浮层已经有完整键位表，主界面右侧那块是白占地方。

- `UiLayout.Compute` 加 `showHelpPanel` 参数（默认 `true`）；任务列表传 `false`，
  `HelpWidth = 0` 且**明细区吃掉全部剩余宽度**（不能把宽度算少了再留黑边）；
- `DrawHelpPanel` 对 `UiScreen.TaskList` 直接返回；
- 新增 `RefreshLayoutForScreen()`：**切画面必须重算布局**，否则进配置页会出现
  「说明板块没地方画」，退回任务列表又会留一条 260px 黑边。
  五个切画面点（开双列 / 退双列 / 开配置 / 关配置 / 开日志）全部补上。

配置页 / 日志页 / 文件双列**仍然保留**说明板块 —— 那里没有别的入口。

### 112.7 门禁

- `dotnet build FileSync.sln`：12 项目，0 error，0 warning；
- `dotnet test FileSync.sln`：**1719 通过 / 32 跳过 / 0 失败**（总 1751），40 秒；
- `dotnet format --verify-no-changes`：干净；
- 真机截图验收（`artifacts/bin` 产物 + 真 `FileSync.Ui.exe` + `FileSync.Host.exe ipc serve`）：
  - 表头确认 `名称 | 文件夹 A | 文件夹 B | 方向 | 状态 | 冲突 | 恢复 | 上次扫描`；
  - 两条任务的 A/B 路径**完整显示、没有省略号**；
  - 右侧**没有**「快捷键与操作说明」板块；
  - 工具条从左到右：打开 / **立即同步** / 新建 / 编辑配置 / 日志 / 删除 / 刷新，帮助钉最右。

### 112.8 发现但未修的既有问题（与本次改动无关）

`tools/ui-check/run-ui-check.ps1` 第 244 行 `Check ($tasks.Count -eq 1) 'task persisted after save'`
**在未改动的代码上也红**（`git stash` 后复跑同样红）。原因：脚本写于「N 直接开 17 字段配置页」
的年代，而现在 `N` 打开的是 `UiNewTaskView` 快速选框（选 A/B 两个目录就创建，§105），
脚本按键序列与画面已对不上。属**脚本过时**，不是产品回归；已记入
`docs/待办清单.md` #37。


## 113. 文件清单按层级缩进 + 修好 ui-check 真机脚本（2026-12-20）

### 113.1 文件清单：只画名字，层级用缩进表达

**用户报**：点「打开」看文件清单时，**分不清哪些是 root 下的文件、哪些是子目录里的文件**。

**根因**：那一行画的是**完整相对路径**（`docs\sub\deeper\deepest.txt`）。层级越深，
就是一长串斜杠分隔的字符串，眼睛没法从字形上读出结构。

**改法**（`UiFilePair`）：

- `Row` 增 `Name`（只画这一格的名字）、`Depth`（层级，root 直接子项 = 0）、`IsDirectory`；
  完整 `Path` 仍保留（筛选、提示要用），只是不画在行里；
- 新增 `SplitPath`：把相对路径拆成层级 + 名字。**两种分隔符都认**，
  末尾 `\` 不算一层（目录条目不能因此多算一级）；
- 新增 `IndentFor(depth)`：每层 `IndentPerLevelPx = 14`px（96 DPI 基准，绘制时按 DPI 放大），
  封顶 `MaxIndentLevel = 8` —— 再深也不把文字挤到看不见；
- 新增 `TreePrefix(depth, isLast)`：`├ ` / `└ ` 树形前缀，root 直下不加。
- 绘制侧：名字左边界 = 列内边距 + 选中条 + `IndentFor(depth)`；
  **目录名末尾补 `\` 并用粗体**，目录与文件在字形上也分得开，不只靠缩进。

真机截图（4 层嵌套树）确认缩进逐级递增：

| 行 | 名字 | 相对缩进 | 逻辑层级 |
|---|---|---:|---|
| 1 | `docs\` | ~5px | root 下的目录 |
| 2 | `readme.md` | ~15px | 1 层 |
| 3 | `sub\` | ~16px | 1 层 |
| 4 | `deep.txt` | ~26px | 2 层 |
| 5 | `deeper\` | ~26px | 2 层 |
| 6 | `deepest.txt` | ~37px | 3 层 |
| 7 | `top.txt` | 0px | root |

### 113.2 ui-check 真机脚本：从「一直红」修到全绿

**现状**：`tools/ui-check/run-ui-check.ps1` 自 §105 起一直红在
`task persisted after save`。`git stash` 退回未改动代码复跑同样红 → 是**脚本过时**，不是产品回归。

**根因四条**（逐个踩出来的）：

1. **按键序列对不上画面**：脚本写于「`N` 直接开 17 字段配置页」的年代；§105 起 `N` 打开的是
   **快速选框**（选 A/B 两个目录就创建），直接打字会掉进不存在的名称框。
   → 改用 `FileSync.Host task add` 建任务（与 UI 走**同一个 Host 校验路径**），
   UI 侧只验脚本真能驱动的部分（配置编辑、增删规则、双列、同步、删除、退出）。
2. **相对选中位置数错**：脚本用「从当前选中项下移 N 次」定位字段；
   加排除规则会让列表自动滚动、选中位置也变，于是永远数错。
   → 改成先 `Home` 回首行再下移（并写清 `UiConfigView.BuildFields` 的字段索引表）。
3. **断言字段名写错**：`tasks.json` 里是 `maxTransferConcurrency`，脚本断言 `maxConcurrency`
   → 改成真字段名。
4. **多按一次 Esc**：双列已经 Esc 回过任务列表，删除步骤又按一次 Esc ——
   而任务列表上的 Esc 是「**退出程序**」，后面的断言全打飞。
   → 删掉多余那次 Esc，并在注释里写明原因。

**顺带补的验收点**（覆盖这一轮的新功能）：

- `Ctrl+Enter` 触发立即同步：`PostMessage` 造不出真实 Ctrl 状态（UI 用 `GetKeyState` 读），
  所以 `UiProbe` 新增 `keybd_event` 先按 Ctrl 再发消息；
- 造一棵 4 层嵌套树，截图看缩进；
- 断言 **同步真的把 4/4 个嵌套文件复制到 B**（正是用户报的「A 有内容、B 为空」场景）。

**结果**：`exit 0`，14 项 PASS，最后一行 `ALL UI CONFIG CHECKS PASSED`。

### 113.3 门禁

- `dotnet build FileSync.sln`：12 项目，0 error，0 warning；
- `dotnet test FileSync.sln`：**1732 通过 / 32 跳过 / 0 失败**（总 1764），58 秒
  （新增 13 项层级测试：拆分、两种分隔符、目录末尾分隔符、缩进线性/封顶、树形前缀）；
- `dotnet format --verify-no-changes`：干净；
- 真机 `run-ui-check.ps1`：**14/14 PASS，exit 0**。

### 113.4 踩坑记录：PowerShell 5.1 + Python 编辑脚本

写这个脚本时踩到一个反复出现的坑，值得记下来：

- **PS 5.1 的 `Add-Type @' ... '@` 会解析坏 C# 特性方括号**，必须用 `@" ... "@`
  （但双引号 here-string 又会插值 `$`，所以带 `$` 的 C# 代码要另存为 `.cs` 文件再 `Add-Type -Path`）；
- **用 Python 写 PS1/C# 时，Python 的转义会吃掉反斜杠**：`'artifacts\bin'` 在 Python 里
  变成 `'artifacts\bin'`，`\b` 甚至变成退格字符 `chr(8)` —— 脚本会以极其莫名其妙的方式报错。
  正确做法是用 `chr(92)` 拼，或者干脆用 `edit` 工具改文本。
- 重复写 BOM 会让 `powershell -File` 直接 `ParserError`（本次真的发生了一次，两个 BOM）。

## 114. 右侧说明板块全画面下线 + 去掉名称列 + 路径改中间截断（2026-12-20）

用户三条要求（原话）：
1. 「我看在配置页面的右侧栏都还有『快捷键和操作说明』……这个 UI 都不需要这个右边侧栏，
   有了主页面帮助页面就足够了。」
2. 「主页面的列表中，名称列我觉的不需要。」
3. 「有效控制状态、冲突、恢复、上次扫描列等的宽度，让文件夹 A 和文件夹 B 宽度进一步拓宽；
   如果文件夹的路径还是没法完全显示，现在的方案是末端截断，我希望改成中间截断，
   让路径的最后部分显示出来。」

### 114.1 说明板块：上一轮只去掉了任务列表，这轮全画面去掉

§112 只让**任务列表**不占右侧板块（`showHelpPanel: _screen != UiScreen.TaskList`），
配置页 / 日志 / 双列仍然留着 —— 用户看到的就是配置页那块，所以又提了一次。

改法：
- `UiLayout.Compute(...)` 的 `showHelpPanel` **默认值改成 `false`**；
- `Win32Window` 四处 `Compute` 调用全部**不再传**该参数（配画面切换的 `RefreshLayoutForScreen` 也在内）；
- `UiPairLayout.Compute` 里 `helpWidth` 直接固定 `0`（双列是独立算法，得单独处理）；
- `DrawHelpPanel` 改成**无条件早退**，旧的绘制主体改名 `DrawHelpPanelBody` 保留
  （排版逻辑验证过，将来要召回侧栏不必重写），并用 `#pragma warning disable CS0162`
  显式标注「有意不可达」，不然 `TreatWarningsAsErrors` 会把它红掉。

参数与 `HelpLeft/HelpWidth` 字段都保留：删字段会波及一批测试与调用方，
而**值恒为 0** 就已经达到「不画」的目的。

### 114.2 名称列：直接删掉

`UiTaskColumn.Name` 整个枚举成员删掉，列数 8 → 7：
`文件夹 A | 文件夹 B | 方向 | 状态 | 冲突 | 恢复 | 上次扫描`。

删掉之后 `SplitRemainder` 不再需要「名称 / 目录」份额分配，简化为
**目录列二等分剩余宽度**（只剩下 A 时 A 独吞）：

```csharp
private static int SplitRemainder(int remainder, bool hasRootA, bool hasRootB)
{
    var positive = Math.Max(0, remainder);
    if (hasRootB) return positive / 2;
    return hasRootA ? positive : int.MaxValue;
}
```

`Compute` 的循环也简化：只有「目录列够不够宽」一个判据了。

### 114.3 固定列收窄

| 列 | 旧宽 (96 DPI) | 新宽 | 理由 |
|---|---:|---:|---|
| 方向 | 56 | 48 | 只需要放下「双向」/「A→B」 |
| 状态 | 78 | 68 | 「● 恢复中」实测 64px 够 |
| 冲突 / 恢复 | 42 | 36 | 长期是 0~3 位数，旧宽一大半是留给表头 |
| 上次扫描 | 96 | 92 | 数据「12-18 13:20」11 字符的实测下限 |
| 目录列最小宽 | 140 | 160 | 反过来**调高**：省下来的宽度必须真的落到路径上 |

### 114.4 路径：末端截断 → 中间截断

**为什么不能靠 Win32：** 三种省略都是「砍一头」——
`DT_END_ELLIPSIS` 砍尾（丢掉真正的目标目录）、`DT_PATH_ELLIPSIS` 砍头（丢掉盘符/服务器）、
`DT_WORD_ELLIPSIS` 按词砍尾。**没有一种能做中间截断。**

所以在 `UiTaskColumns.RootText` 里自己做：

```
C:\Users\someone\Documents\Projects\filesync\photos\2026\trip
  → C:\…\photos\2026\trip
\192.168.1.101\filesync\a\b\c\d\e\photos
  → \192.168.1.101\filesync\…\e\photos
```

规则：
- 段数 ≤ `MaxRootSegments = 5` 时**一字不改**（「尽量不截断」优先）；
- 超出时：留住开头（`C:` 占 1 段；UNC `\server\share` 占 **2** 段，否则不知道是哪台机器）
  + `…` + 末尾若干段；
- **整段保留或整段丢弃**，绝不切出半拉名字；
- 分隔符跟着原路径走（`/` 与 `\` 都认）。

绘制层改成统一用 `DT_END_ELLIPSIS` 兜底——真触发时砍的是我们自己拼的尾巴，视觉上仍是中间截断。

真机截图确认（表格列宽 1600px 窗口）：
`文件夹 A` 显示 `E:\…work-ui-v2\tmp\A`，盘符与末尾 `tmp\A` 都在。

### 114.5 门禁

- `dotnet build FileSync.sln`：12 项目，0 error，0 warning；
- `dotnet test FileSync.sln`：**1745 通过 / 32 跳过 / 0 失败**（总 1777），41 秒；
- `dotnet format --verify-no-changes`：干净；
- 真机 `run-ui-check.ps1`：**14/14 PASS，exit 0**；
- 真机截图复核：配置页无右侧栏（正文顶到右边缘）、表头 7 列无「名称」、
  目录列显示中间截断路径。

### 114.6 测试改动

- `UiTaskColumnsTests`：
  - `Assert.Equal(8, …)` → `7`，列清单去掉 `Name`；
  - 「名称列永不丢」→ **「名称列已下线」**（防它被加回来，那会立刻把 A/B 挤窄）；
  - 「名称列在任何宽度下都不丢」→ **「目录列在常规宽度下不会被丢掉」**；
  - `窗口变宽只加宽名称列` → `窗口变宽只加宽目录列`；
  - 新增中间截断 7 项：头尾都保住、UNC 留住 server+share、不切碎路径段、
    预算内一字不改、截断后段数不超预算、拆分器认两种分隔符、预算太小被拒；
- `UiCommandBarTests`：「说明板块贴在客户区右侧」→ **「所有画面都不再有右侧说明板块」**
  （4 组尺寸断言 `HelpWidth == 0` 且右边界顶到客户区），另加「显式打开时布局仍自洽」
  与「文件双列也不留说明板块」；
- `UiSkeletonTests`：`HelpWidth > 0` → `HelpWidth == 0` 且 `Summary + Detail == width`。

> 教训：改「份额分配」这种互相牵扯的宽度算法时，`Compute`（判够不够）与 `Build`（真画多宽）
> 必须继续共用一个函数。§112 已经为此踩过一次（差 1px 导致表头与数据列错位）。

## 115. 排除规则：单段通配自动跨层 + 漏写 `/` 三处回显警告（2026-12-20）

### 115.1 背景：一条真实的静默失效

用户问「排除规则能不能排除下层文件夹」，调研中发现两个问题：

1. **`*.log` 只匹配根层**。用户写 `*.log` 想的是「所有日志」，实际只排掉了根目录下那两三个，
   深层的照常同步 —— 这就是项目最不能接受的「静默漏同步」。
2. **漏写末尾 `/` 会静默不递归**。`node_modules` 语法合法、能存进去，但只匹配根层同名项；
   写对了才知道要 `node_modules/`。`DescribeScope()` 早就带 ⚠，但**只在 `status` 和
   `task add` 的命令行输出里** —— UI 用户根本看不到。

### 115.2 改法一：`*.log` 这类单段通配自动跨任意层

新增 `ExcludeRule.IsRecursiveWildcard`：**写法只有一段 + 含通配符 + 不带末尾 `/`**
→ 等价于 `**/*.log`。

匹配实现（`ExcludeRuleSet.Matches`）走一条单独分支：

```csharp
else if (rule.IsRecursiveWildcard)
{
    // 只比最后一段 —— 前面的 ** 允许吞掉任意层（含 0 层）
    matched = MatchSegment(rule.Segments[0], segments[^1], Comparison);
}
```

**为什么不给「不带通配符的单段名」也自动递归**：`node_modules` 更像一个具体的文件/目录名，
自动递归会让「只想排掉根层那一个同名文件」变得无法表达。所以这条保留原语义 + ⚠ 警告，
用户想排整个目录就写 `node_modules/`（只有这一种写法能触发扫描层剪枝，见 §115.4）。

真机验证（`work-excl/`，3 个日志分布在 root / `sub/` / `sub/deep/`）：
规则 `*.log` + `node_modules` + `build/` → 同步后 B 侧只有 `root.txt` 和
`node_modules/x.js`，**3 个日志一个都没过来**，`node_modules/x.js` 过来了（正是警告说的那件事）。

### 115.3 改法二：漏写 `/` 的警告铺到三处

| 位置 | 改法 |
|---|---|
| `task add` 命令行 | 逐条 `DescribeScope()` + **汇总一句**「有 N 条规则没写末尾 '/'…`node_modules` → `node_modules/`」 |
| `status` | 同上 |
| **UI 配置页** | `UiConfigView.FieldHint` 在 `ExcludeRule` 字段上追加「当前这条 → {DescribeScope()}」 |

汇总那一条是刻意加的：逐条 ⚠ 淹没在长列表里容易被扫过去，而这类误写的后果是整目录没排掉。

UI 侧的判断用 `field.Value.Contains('（')` 跳过 `（空）` 占位，避免把占位符当规则解析。

真机 `task add` 输出：

```
排除规则（3 条）：
  node_modules
    ⚠ 只匹配根目录下同名文件/目录（不递归）。想排掉整个目录请写成 "node_modules/"
  *.log
    任意层级匹配：等价于 "**/*.log"（任何目录深度都命中）
  build/
    目录前缀：匹配 build/ 这个目录及其下所有内容
  ⚠ 有 1 条规则没写末尾 '/'，只匹配根目录下同名项，不会递归：node_modules → node_modules/。
```

### 115.4 没变的部分（明确记录，避免误以为也改了）

- **扫描层剪枝仍只认目录前缀**：`CoversSubtree` 只看 `IsDirectoryPrefix`。
  `*.log` 自动跨层**不触发剪枝** —— 它匹配的是文件，剪枝对象是目录，两者不冲突。
- **`Signature()` 仍按原始 `Pattern` 算**：`*.log` 与 `**/*.log` 语义等价但签名不同。
  后果只是一次多余的全量重扫（签名不匹配 → 旧 checkpoint 作废），**不影响正确性**。
  没有归一化：归一化会让「用户看到的规则文本」和「参与签名的文本」分家，将来改语义更容易出错。
- **排除项仍默认出现在文件双列清单里**（淡色 + 状态「已排除」），Space 切换隐藏。

### 115.5 门禁

- `dotnet build FileSync.sln`：12 项目，0 error，0 warning；
- `dotnet test FileSync.sln`：**1754 通过 / 32 跳过 / 0 失败**（总 1786）；
- `dotnet format --verify-no-changes`：干净。

### 115.6 测试改动

- `ExcludeRuleTests`：`*.tmp` 对 `dir/a.tmp` 由 `false` → **`true`**（语义变更点），
  另加 `a/b/c/a.tmp` 与反向用例 `dir/a.tmp.bak`；
- `ExcludeRuleScopeTests`：
  - 「不带斜杠的通配规则_必须警告不跨目录」→ **「单段通配规则_自动跨层不带警告」**；
  - `匹配行为与说明一致` 里 `*.log` + `sub/x.log` 由 `false` → **`true`**；
  - 新增 `单段通配与双星前缀完全等价`（4 组深度，两种写法必须同生共死）；
  - `LooksLikeDirectoryName` 的 ⚠ 断言收窄到只剩 `node_modules` 这一种；
- `UiConfigViewTests`：新增 `排除规则提示回显实际生效范围`（漏 `/` 有 ⚠ 且给正确写法、
  写对了不带 ⚠、`*.log` 说「任意层级」）；
- `HostCliTests`：新增 `排除规则_漏写末尾斜杠_写入时给出警告与正确写法`。

## 116. 被排除目录在清单里只报目录本身，不再逐层刷「已排除」（2026-12-20）

### 116.1 背景：用户明确要求「要改成只显示目录本身」

§115 留下的待定问题：**已同步过**的目录加排除规则后，文件双列清单里
`build`、`build/out.txt`、`build/deep`、`build/deep/in.txt` **各刷一行「已排除」**，
而新基线只报 `build` 一行。

根因不是扫描层（扫描层已经剪枝，那些文件本轮根本没被观察），而是**判定层的迭代口径**：

```
Reconciler.DecideAsync 是拿「A/B/Base 路径并集」按字典序走的
```

基线里仍有 `build/out.txt`、`build/deep/in.txt` 的记录，于是这些 Base-only 路径
逐条走 `Excludes.Matches` → 逐条报 `Excluded = true`。目录被剪枝了，**基线里子项的账还在**。

写测试确认现状：断言 `ExcludedCount == 1`，实测 **4**。

### 116.2 改法：判定流维护「已剪枝排除目录」栈

`Reconciler.DecideAsync` 里新增：

```csharp
var prunedExcludedRoots = new List<RelativePath>();
```

排除分支先看祖先：

```csharp
if (_options.Excludes.Matches(path))
{
    // 祖先已被剪枝：这一行不再单独报。子树整体是一行，不是每层一行。
    if (IsUnderAnyRoot(path, prunedExcludedRoots, comparison))
    {
        continue;
    }

    // 当前路径本身就是「整棵子树都被排除」的目录 → 记下它，后代一律跳过。
    if (_options.Excludes.CoversSubtree(path))
    {
        prunedExcludedRoots.Add(path);
    }

    yield return new PathDecision { ... Excluded = true };
    continue;
}
```

**为什么用一个栈而不是每行往上找祖先**：迭代是**路径字典序升序**的，
祖先一定先于所有后代出现。所以只需记住「已经报过的剪枝根」，每个后代做一次前缀比较；
整个判定流仍然是与文件数无关的流式处理（无数级祖先查找、无额外索引）。

### 116.3 ★ 关键：只压 `CoversSubtree` 为真的目录

非目录前缀规则（`node_modules` 没有末尾 `/`）命中的目录**不能**压子项 ——
它只匹配根层那一个名字，子项**本来就不在排除范围内**。压掉会让子项从预览里凭空消失，
用户以为「没差异了」，比刷屏更危险。

所以记入栈的条件是 `Excludes.CoversSubtree(path)`，与扫描层剪枝**同一个判据**，
两处口径必须一致：扫描层剪了谁，判定层就压谁。

### 116.4 未变的部分（明确记录）

- **基线和动作完全不受影响**：跳过的是「上报一条 Excluded 决策」，不是判定本身；
  排除仍然 ≡ 判定表里不存在，绝不产生删除。新增测试 `只报目录本身之后_摘掉规则文件仍能回来`
  钉住这一点。
- `ExcludedCount` 口径跟着变小（4 → 1），`PreviewIndex` 的 `excluded` 计数直接来自判定流，
  自动一致。
- 内存：`prunedExcludedRoots` 只在「有多个互不嵌套的排除目录」时才有多个元素，
  典型情况 1~3 个。

### 116.5 门禁

- `dotnet build FileSync.sln`：12 项目，0 error，0 warning；
- `dotnet test FileSync.sln`：**1757 通过 / 32 跳过 / 0 失败**（总 1789）；
- `dotnet format --verify-no-changes`：干净。

> 全量第一次跑时 `MemoryAcceptanceToolTests.采样器_单点样本的六口径齐全_句柄与线程为正`
> 红了一次；单跑该组 8 项全绿，复跑全量也全绿 —— 它与本次改动无关，
> 是并发下句柄/线程采样的既有 flake（采样在机器忙时拿不到正数）。

### 116.6 新增测试

`tests/FileSync.Tests/ExcludeScanLayerTests.cs`：

- `已同步的目录被排除后_清单里只报目录本身不报子项` ——
  两轮（先同步建基线 → 再排除），断言 `ExcludedCount == 1`、`DeleteCount == 0`、两侧文件都还在；
- `只报目录本身之后_摘掉规则文件仍能回来` —— 三轮，钉住「基线没被改」；
- `非目录前缀规则命中的目录_子项照常进清单` —— 反例，钉住 116.3。

## 117. 双进程并存实测 + 内存占用 + 撞出一个 KeepBoth 报账缺陷（2026-12-20）

### 117.1 起因：一个用户问句暴露的认知错位

用户问「`FileSync.Host.exe` 一直在后台运行，是它在管理自动同步吗？」

答案是**不是**。双击图标拉起的是 `ipc serve --tray`，它**零定时器**
（`src/FileSync.Host/Ipc/` 全搜 `Timer`/`PeriodicTimer`/`Task.Delay` 无结果），
只等 UI 下命令。真正的自动同步是另一个命令 `monitor serve`，**没人自动拉起它**。

### 117.2 内存实测（NativeAOT，250 个小文件轻载）

| 形态 | 进程数 | 工作集 WS | 私有字节 | 句柄 | 线程 |
|---|---|---|---|---|---|
| `ipc serve --tray` | 1 | **50.6 MB** | 26.7 MB | 321 | 7 |
| `monitor serve`（父） | 1 | 15.2 MB | 4.0 MB | 160 | 4 |
| `monitor`（worker，真干活） | 1 | 32.4 MB | 20.6 MB | 174 | 8 |
| **`monitor serve` 合计** | **2** | **47.6 MB** | 24.6 MB | 334 | 12 |
| **两个都开** | **3** | **98.2 MB** | 51.3 MB | — | — |

⚠ **坑**：`monitor serve` 会派生 worker 子进程，只看同名的那个父进程会**严重低估**
（15 MB vs 实际 47.6 MB）。以后测内存必须按 `CommandLine` 分类，不能按进程名数。

### 117.3 自动同步确认有效

`monitor serve` 运行中往 A 刷文件，**5 秒内**到达 B。日志 6 轮**全是「变化触发」**，
没有一轮靠 15 分钟周期兜底 → 本地 FSW 监听正常工作。

### 117.4 并发同步：未观察到互相踩

`monitor serve` 持续跑 + 命令行连续 5 轮 `sync --run` + 中途刷 50 个文件：
两侧 251/251 完全一致，**0 冲突副本**；后一轮 `sync` 报 `itemCount:0, skippedCount:251`
（monitor 先干完了）。

**注意措辞**：`lease` 默认 `false`，确实**没有互斥机制**；但轻载下（每轮 0.16 秒）
撞车窗口太小，**没复现问题**。不能说成「一定会出问题」，也不能说成「并发安全」。

### 117.5 ★ 撞出一个真缺陷：KeepBoth 副本建成却报失败

A、B 两侧**同时**把 20 个同名文件改成不同内容：

```
plan: {"itemCount": 20, "copyCount": 20}
exec: {"totalCount": 20, "succeededCount": 0, "failedCount": 20}
failedPaths: ["file1.txt.filesync-conflict-b", ...]
退出码 sync_failed
```

**但磁盘上 20 个冲突副本全在**，内容也对（B 侧版本）—— **冲突处理成功了，报账说失败了**。

两个具体问题：
1. 失败路径报的是**冲突副本自己的名字**而不是原路径 `file1.txt`，用户会找错文件；
2. `succeededCount: 0` 与磁盘事实矛盾。

已登记待办 **#39**，**未修**（本轮只做实验与记录，不动产品代码）。
可疑点在 `Planner` 的 KeepBoth 动作拆解与 `Executor` 的失败归因，未定位到具体行。

### 117.6 自我修正（对话里说错的两处）

1. **「两个 monitor」** —— 措辞不准。是「两个长驻进程（`ipc serve` / `monitor serve`）
   都能驱动同一任务的同步轮次」；且 `monitor serve` 还有 worker，磁盘上其实是三个进程。
2. **「两个进程完全不互斥」** —— 前半句对（确实没锁），但**实测没踩**。
   准确表述见 §117.4。

### 117.7 产物

- 实验报告：`docs/experiments/26-双进程并存与内存实测.md`（自带全部数字与复现命令）；
- 待办：新增 **#39**；
- 临时目录 `work-dual/` 已清理（2.9 MB）。

### 117.8 未覆盖

大目录（10 万文件）并发、慢 NAS 并发、开 `--lease` 后的行为、#39 的根因定位。

## 118. #39 根因定位（不是记账错，是缺互斥）+ #40 第 1–2 步落地（2026-12-20）

### 118.1 背景

待办 #39 原先的表述是「冲突副本建好了却报执行失败」「可疑点在 Planner 的 KeepBoth
动作拆解与 Executor 的失败归因」。用户拍板「按你认为的最优方案执行」后，先复现 + 定位。

### 118.2 复现与真相

**串行场景完全正确**：3 个文件、两侧同改 → `plan {itemCount:3, copyCount:3}`、
`exec {succeededCount:3, failedCount:0}`，磁盘上 3 个副本（B 侧旧版本）+ 正式路径（A 侧内容）。

**并发场景才失败**：100 个文件，同时起两个 `sync --run`：

| 进程 | totalCount | succeeded | failed | exitCode |
|---|---|---|---|---|
| r1 | 100 | 100 | 0 | 0 |
| r2 | 100 | **0** | **100** | **4** |

磁盘结果**完全正确**（100 个冲突副本齐备、内容正确）。

**结论：不是记账错误，是缺互斥。** r2 拿着自己那份「当时的」计划执行，
而 r1 已经把目标端改掉了 —— r2 每项都被 `ValidateTargetPreconditionAsync`
的乐观并发校验拒绝（文件 ID / 完整指纹已变），于是 100 项全记为失败。

同时**纠正实验报告 26 的一处记载**：`failedPaths` 报的是**原路径**
（`file1.txt`），不是报告里写的副本名。报告据此推测的「失败归因错了」不成立。

**推论**：这条不需要单独「修记账」—— #40 第 2 步的任务级串行化就是它的解法。

### 118.3 #40 第 1 步：`AutoSync` 三态

`TaskDefinition` 新增两个字段（`src/FileSync.Host/TaskDefinition.cs`）：

```csharp
public bool? AutoSync { get; init; }                 // null = 老任务
[JsonIgnore] public bool AutoSyncEffective => AutoSync ?? true;
public long? AutoSyncIntervalTicks { get; init; }    // null = 15 分钟
```

- **必须是 `bool?`**：字段缺失（升级前的老任务）要与「用户显式关掉」区分开。
  写成 `bool` 会把缺失反序列化成 `false` → 老任务升级后仍然不自动同步，
  直接违背产品决策，而且失效得毫无声音。
- **不升 `schemaVersion`、不写迁移器**：`TaskStore.cs:94-99` 是「版本不匹配直接拒加载」，
  `docs/已知限制.md` 写的是「程序不会自动迁移」。用缺省值表达迁移，
  不推翻这句话，也不新增「写一半失败 = 任务清单全丢」的故障面。
- **`[JsonIgnore]`**：`AutoSyncEffective` 是派生值不是配置，不标会在 `tasks.json`
  里多出 `autoSyncEffective` 字段，下次加载又当配置读进来 —— 两个字段各说一套。

CLI（`TaskCommands.cs`）：`--auto-sync` / `--no-auto-sync` 互斥（同时给 → 退出码 2）、
`--auto-sync-interval` 复用 `AuditOptions.TryParseDuration`（`1h`/`15m`/`7d`），
小于 1 秒拒绝；`task add` / `task list` / `status --json` 都回显 `autoSync`
（**生效值**，不是 null）与 `autoSyncInterval`。文本输出加一行
「自动同步：开（无变化时每 15 分钟对账一次）；关掉用 --no-auto-sync」——
**把默认开说出来**，否则「升级后磁盘自己动」是莫名其妙的惊吓。

### 118.4 #40 第 2 步：任务级串行门闩

新增 `src/FileSync.Host/Ipc/TaskSerialGate.cs`：

| 调用方 | 语义 | 理由 |
|---|---|---|
| `AcquireAsync`（手动「立即同步」） | **排队等**（尊重取消） | 用户点下去的动作，跳过等于「点了没反应」 |
| `TryAcquire`（自动轮次） | **抢不到就跳过**（不排队） | 排队会堆出一堆过时轮次；下一轮周期轮兜底，不丢正确性 |

- 门闩按 taskId 大小写不敏感；`Holder` 用 `Interlocked.Exchange` 保证重复 `Dispose`
  不会多还一次（否则会有两个并发轮次）。
- **不用 `lease.json`**：租约是跨进程/跨机器的且要求端点能力 `ReliableLease`；
  这里是同一进程里的两条代码路径。**两层都要**：进程内用这个，跨进程仍靠租约。
- 接入点在 `SyncRunManager.RunExecuteAsync`（拿到门闩后才重读定义 + 建 workspace）。
- **预览不拿门闩**：它只读（写的是自己那个 runId 的预览索引）；执行期间预览拿到旧值，
  后续指纹校验会兜住 —— 那是已有的 `PreviewExpiredException` 机制。
- `SyncRunManager` 里原来的 `object _gate` 改名 `_lock`，避免与新字段 `_gate` 撞名。

### 118.5 测试

新增 `tests/FileSync.Tests/AutoSyncConfigTests.cs`（20 项）：
三态语义（缺失/显式假/显式真）、派生属性不落盘、落盘往返三态保住、
CLI 默认开且**落盘仍是 null**、`--no-auto-sync` / `--auto-sync`、两开关互斥、
间隔非法与 0.5s 拒绝、`status --json` 回显、`task list` 回显，
以及门闩的 6 项（抢不到就跳过、手动排队、重复 Dispose 安全、taskId 大小写不敏感、
取消等待不卡死、**手动与自动互斥**）。

### 118.6 门禁

- `dotnet build FileSync.sln`：12 项目 0 错误 0 警告；
- `dotnet test FileSync.sln`：**1777 通过 / 32 跳过 / 0 失败**（1809 总，新增 20 项）；
- `dotnet format --verify-no-changes`：干净。

### 118.7 下一步

#40 第 3–11 步（抽 `TaskSyncLoop`、`TaskSyncLoopManager`、`ipc serve` 默认拉循环、
实时生效、UI 勾选、状态可见性、升级提示、文档）。实验目录 `work-39/` 已清理。

## 119. #40 第 3–6 步：TaskSyncLoop + 多任务管理器 + ipc serve 默认拉循环 + 实时生效（2026-12-20）

### 119.1 第 3 步：抽出 `TaskSyncLoop`

`src/FileSync.Host/Monitoring/TaskSyncLoop.cs` —— 把 `MonitorCommand` 里
「单任务监控循环」的组装搬出来（`StartupSequence` / `AddSource` / `AddRemoteSource` /
`ChangeMonitor` / `MonitorLoop` / `RunRoundAsync` 的错误分类 / `TriggerText`）。

- 前台 `monitor --task-id X` 与常驻形态**走同一份循环代码**（排障形态若与常驻形态行为不一致，最坑）；
- **不拥有** `TaskWorkspace`（调用方负责）；自己拥有 `ChangeMonitor`；
- `DisposeAsync` 幂等（`Interlocked` 标志）且**不把 `Monitor` 置空**——调用方要读
  `Monitor.Report`（提示条数），那是停掉之后才拿得全的；
- **任务级串行接入点**：`RoundRunner` 里先 `_gate.TryAcquire(taskId)`，抢不到就整轮跳过
  （`MonitorRoundOutcome.HeldElsewhere`），不排队 —— 这就是 #39 的解法。

`MonitorCommand` 删掉 5 个不再使用的 using。

### 119.2 第 4 步：`TaskSyncLoopManager`

`src/FileSync.Host/Monitoring/TaskSyncLoopManager.cs`：

| 常量 | 值 | 作用 |
|---|---|---|
| `MaxAutoSyncLoops` | **32** | 超出不启循环，但 `Snapshot` 里显式报「因上限未启用」 |
| `MaxConsecutiveFailures` | **5** | 连续非端点类失败到这个数就停该任务 |

- **异常隔离**：每条循环在自己的 `Task` 里，`try/catch` 只记状态与日志；
- **端点不可达不算失败**：`EndpointException{IsAvailabilityLoss}` → 触建端点退避重试
  （5s 起、×2、上限 1 分钟），**不计入连续失败**；
- `StartAll` **不等**循环跑起来（端点能力探测可能很慢，掉线的 NAS 不能拖住启动）；
- `ApplyAsync` 先停旧再按新配置决定起不起（不判断哪些字段影响循环 —— 漏判一个就是「改了不生效」）；
- `RequestApply` / `RequestStop` 是异步入口（给同步的 IPC 处理器用，不阻塞应答）；
  同一个任务的 Apply 用 per-task `SemaphoreSlim` 串行（连点两次保存不得起成两条）；
- `DisposeAsync` 取消全部并等收尾。

**关于优雅停**：停循环用取消令牌。中途被中断的轮次由下一轮启动恢复序列处理
（`StartupSequence` 就是为这个存在的），与 `SyncRunManager.Dispose()` 的既有做法一致。
原详案写的「等当前轮跑完再退」没有实现 —— `MonitorLoop` 没有「本轮跑完再停」的入口，
为它改引擎 API 不值得。**这是对详案的一处偏离，记录在此。**

### 119.3 第 5 步：`ipc serve` 默认拉循环

`IpcCommand.cs`：

- `Spec` 增 `--no-auto-sync`（**总开关**，默认开）—— 与任务级 `autoSync` 是「且」关系；
- 建一个 `TaskSerialGate`，**同时**传给 `SyncRunManager` 与 `TaskSyncLoopManager`
  （共享同一个实例才能保证手动与自动不并排跑）；
- 就绪信封**之后**才 `StartAll`（任务一多、端点探测会把启动拖慢，外面读不到「已就绪」还以为没起来）；
- 文本输出把「启用了几条循环 / 有几条因上限没启」说清楚；
- `await using` 保证退出时停掉全部循环。

`SessionHost` 增可选参数 `TaskSyncLoopManager? autoSync`：
`SaveTaskConfig` 后 `RequestApply`（**实时生效**），`DeleteTask` 后 `RequestStop`。

### 119.4 真机冒烟（单进程 / 2 个任务）

| 项 | 结果 |
|---|---|
| 进程数 | **1**（以前 2 个任务 = 1 ipc + 4 monitor = 5 个） |
| 内存 | **58.7 MB WS / 26.2 MB Private**、300 句柄、20 线程（以前 1 个任务就 98 MB / 3 进程） |
| 启动对齐 | 两条循环各跑 `第 1 轮：3 项计划（启动对齐）`，B 侧文件到位 |
| 变化触发 | 改 A 侧两个文件，6 秒内两侧 B 都更新 |
| 日志前缀 | `[auto1-8fbe8e33] …`（多任务混在一个 stderr 里，必须带任务 id） |

### 119.5 测试

新增 `tests/FileSync.Tests/TaskSyncLoopManagerTests.cs`（7 项）：
无任务返回 0、只为 `AutoSyncEffective` 的任务起循环（含 `null` 老任务）、
**超上限显式报**（造 33 个任务 → 32 started + 1 over-limit，且 `Reason` 含上限数）、
实时生效关→停 / 开→起、任务删除后不留孤儿、Dispose 停全部。

### 119.6 门禁

- build 12 项目 0 错误 0 警告；
- test **1784 通过 / 32 跳过 / 0 失败**（1816 总，新增 7 项）；
- `dotnet format --verify-no-changes` 干净。

### 119.7 剩余

第 7 步（UI 勾选 + 新建向导默认勾）、第 9 步（状态可见性）、第 10 步（升级提示）、第 11 步（文档）。

## 120. #40 第 7/9/10 步：UI 勾选 + 状态可见 + 首次升级提示（2026-12-20）

### 120.1 第 7 步：UI 勾选 + 新建向导默认勾

- `TaskConfig`（IPC DTO）加 `bool? AutoSync` + `[JsonIgnore] AutoSyncEffective`；
  `TaskConfigService` 的 `ToConfig` / `Save` / `SameConfig` 三处同步映射；
- `UiConfigView`：字段表加一项「自动同步」（`UiConfigFieldKind.Bool`），
  `MainFieldCountValue` 23 → 24；按 Enter 切换时读写 **生效值**
  （`!_draft.AutoSyncEffective`）——直接取反 `_draft.AutoSync` 会在 null 上翻车；
- `UiNewTaskView.TryBuildConfig`：**不写** `AutoSync`（保持 null = 生效值 true），
  留住「用户从未选择」这个信息，与升级前老任务语义一致；
  对话框提示语加一句「创建后会自动同步（可在配置页关闭）」。

### 120.2 第 9 步：状态可见

`TaskSummary` 加三个字段：`AutoSyncEnabled`（配置说开没开）、
`AutoSyncState`（`running` / `stopped` / `over-limit`）、
`AutoSyncReason`（为什么没跑）、`AutoSyncWaitingSinceUtc`（端点不可达的开始时间）。

**为什么要「等待端点恢复（已等多久）」这个数据**：退避后的模式很安静，
安静到用户可能忘了这个任务已经几小时没同步。只说「在跑」在端点掉了的时候是误导。

- `SessionHost.OverlayAutoSync` 把循环管理器的状态叠到列表页与单任务查询上；
- UI 任务详情加一行「自动同步：开（正在运行）/ 开但**已停** —— 原因 / 开但**未启用** —— 原因 /
  开（等待端点恢复，已等 2 小时）」；
- **长期不可达提醒**：管理器加一个 1 分钟粒度的监视器，
  端点不可达超过 **30 分钟**就提醒一次（每次掉线只提醒一次，否则每分钟一条 = 新刷屏）。
  ★ 靠轮次回调发现不了「等了很久」——不可达时 `MonitorLoop` 会退避，那期间不再跑轮次。

### 120.3 第 10 步：首次升级提示

`AutoSyncUpgradeNotice`（`src/FileSync.Host/Monitoring/`）：

- **只提示一次**（标记文件 `<dataRoot>/autosync-upgrade-notice.json`，原子写）；
- **只托盘气泡，不弹系统窗**（系统窗抢焦点、阻断操作）；
- **只在「真的有老任务」时提示**（`AutoSync == null` 的任务才算老任务）；
- 没有托盘（非交互式会话）就静默跳过；
- 判定为要提示时**先写标记再提示**：宁可漏提示一次，也不要反复弹；
- 标记文件用**纯文本**而不是 JSON —— 本项目要过 NativeAOT，
  JSON 必须走源生成上下文（IL2026/IL3050 直接编译错）。

托盘侧新增 `TrayIcon.ShowBalloon`（`NIF_INFO` + `NimModify`）与
`BackgroundShell.ShowBalloon` 转发。

### 120.4 真机端到端验证

| 场景 | 期望 | 实测 |
|---|---|---|
| `task add --no-auto-sync` | 不起循环，B 侧为空 | ✅「没有需要自动同步的任务」，B 侧空 |
| `autoSync: true` | 起循环并同步 | ✅「已启用 1 个任务的常驻循环」，B 侧有 `seed.txt`，**进程数 1** |
| **删掉 `autoSync` 字段**（老任务） | **仍起循环** | ✅「已启用 1 个任务的常驻循环」 |

第三条是决策 #2 的核心验证：**若 `AutoSync` 写成 `bool`，老任务这里会是 0 个循环**。

### 120.5 测试

新增 `AutoSyncUpgradeNoticeTests`（6 项）、`AutoSyncIpcTests`（4 项）；
`UiConfigViewTests` 补 2 项（老任务显示「是」、切换后变显式否；新建默认开），
`UiConfigViewTests` 的字段数断言 23 → 24。

### 120.6 踩坑：测试让 32 个任务共用一对目录 → 互相踩

第一版 `TaskSyncLoopManagerTests` 让 33 个任务指向**同一对**目录，
于是 32 个循环并发做端点能力探测（探测会在 root 里建了再删文件）→
互相踩，报 `UnauthorizedAccessException`，还拖垮了另一个 FSW 监控用例（超时 62 秒）。

**修法**：让任务的 root 指向**不存在的目录** —— 端点立刻不可达 = 循环快速失败收工，
既不碰磁盘也不抢别的用例的资源（用例耗时从数秒降到 209 ms）。

> `AutoSyncIpcTests` 例外：那里的 root 必须是**真实目录** ——
> 任务配置校验要求同步目录存在，否则直接拒绝保存。每个用例一套自己的目录，
> 每例只有 1 个任务，不会互相踩。

### 120.7 门禁

- build 12 项目 0 错误 0 警告；
- test **1796 通过 / 32 跳过 / 0 失败**（1828 总）；
- `dotnet format --verify-no-changes` 干净。

### 120.8 剩余

第 11 步（文档：`docs/使用手册.md` 补 `auto-sync`、`docs/已知限制.md` 更新「常驻形态」）。
`docs/` 是只读规范文档，需要走流程授权。

## 121. #40 收口：文档草案 + ui-check 适配 + 一个测试竞态的修法（2026-12-20）

### 121.1 第 11 步：文档**草案**（规范文档仍需授权）

`docs/` 是**只读规范文档**（AGENTS.md §4：违反即事故），直接改需要走流程授权。
因此把要写进 `docs/使用手册.md`（新增 §3.5「自动同步（默认开）」、§2.1 表格两行、
§5 两处追加）与 `docs/已知限制.md`（§3.1 改写、新增 §3.3「不保证秒级」、
§3.4「同时只跑一个同步轮次」）的**最终措辞**备在
`docs/experiments/28-自动同步用户文档草案.md`，授权后直接粘贴。

### 121.2 ui-check 适配

`tools/ui-check/run-ui-check.ps1` 建任务时**显式加 `--no-auto-sync`**：

- 自动同步现在**默认开**，而 UI 保存配置会触发**实时生效**（循环启起来）——
  那会让脚本的「Ctrl+Enter 立即同步」断言变得不确定（文件可能已被后台循环同步过去）；
- 该脚本要验的是**手动同步**这条路，显式关掉更贴合它的本意。

字段索引不受影响：新加的「自动同步」在索引 20，而脚本只用到索引 4（direction）
与 11（maxConcurrency），都在它前面。

**ui-check 真机复跑：14/14 全绿**。

### 121.3 踩坑：我的新测试断言了**不稳定的状态**

`AutoSyncIpcTests.保存配置后_循环实时启停` 偶发红（142 ms 快速失败）。

**根因**：保存配置是**异步生效**的（`RequestApply` 是 fire-and-forget），
一次保存可能对应多次「起循环 → 停循环」的过渡。
测试用 `WaitUntil(Count == 1)`，会在第一个 Apply 起的循环**还在**时返回，
而紧跟着的第二个 Apply 随即把它停掉 —— 于是 `Assert.Single` 看到 0。

**产品行为本身是对的**：每个 Apply 读**当时**的任务配置，最后一次 Apply 生效
（所以最终状态永远与最新配置一致）。

**修法**：测试改等「**稳定**」而不是「条件成立」——
`WaitForStable(count, expected)` 要求计数连续 400 ms 不变才算稳定。

### 121.4 既有 flake 再取证（#33）

`HostCliMonitorTests.变化提示会触发一轮同步` 在全量并行下偶发红（1 分钟超时）。

用 worktree 检出**改动前**的提交 `caba0ab` 跑全量 7 轮 → **红 1 轮**（同一个用例）；
改动后的代码跑 6 轮 → 红 1 轮。**两边同频** → 再次确认是既有 flake，不是 #40 引入的。
单独跑该用例 **12/12 全绿**。数据已补进 `docs/待办清单.md` #33。

> 按项目规矩「既有测试 flake 单独登记」，**不改那个测试、也不放宽它的断言**。

### 121.5 门禁

- build 12 项目 0 错误 0 警告；
- test **1796 通过 / 32 跳过 / 0 失败**（1828 总）；
- `dotnet format --verify-no-changes` 干净；
- ui-check 14/14 PASS。

### 121.6 发布产物重建 + NativeAOT 冒烟

`tools/release/publish-local.ps1`（注意：必须用 `powershell.exe`，本机没有 `pwsh`）：

| 产物 | 大小 | VERSION.txt commit |
|---|---|---|
| `Publish/Release`（框架依赖） | 3 个 exe 各 129,536 B | `550ab82` |
| `Publish/Release-aot`（NativeAOT） | Host 9.7 MB / Ui 5.2 MB / Launcher 2.4 MB | `550ab82` |

**AOT 真机冒烟**（`Publish/Release-aot/FileSync.Host.exe ipc serve`）：

- `task add` 回显 `"autoSync": true`；
- 「自动同步：已启用 1 个任务的常驻循环」+「第 1 轮：1 项计划（启动对齐）」；
- B 侧拿到 `s.txt`；**进程数 1**；
- 内存：**20.0 MB WS / 10.8 MB Private**（1 个任务 + 自动同步）。

> 对比：调试版 2 个任务 58.7 MB WS；旧形态 1 个任务 = 3 个进程 98 MB。
> NativeAOT 版的常驻代价已经低到可以忽略。


## 122. 规范文档同步（用户授权后）+ `status` 回显自动同步（2026-12-20）

### 122.1 授权与范围

用户授权后，把 `docs/experiments/28-自动同步用户文档草案.md` 的内容**套用**进
`docs/使用手册.md` 与 `docs/已知限制.md`（此前 `docs/` 是只读规范文档，
按 AGENTS.md §4 需走流程授权，WORKLOG §121.1）。

### 122.2 `docs/使用手册.md`

- **新增 §3.3「自动同步（默认开）」**（原草案写 §3.5，实际编号改成 §3.3 ——
  手册里已有 §3.1 / §3.2，写 §3.5 会跳号）；
- §2.1 选项表追加两行（`--auto-sync` / `--no-auto-sync`、`--auto-sync-interval`）；
- §5「看状态」：实测输出补一行「自动同步：…」，`--json` 字段清单追加
  `autoSync` / `autoSyncInterval`，并加一句「`status` 不知道后台服务现在跑没跑循环，
  那个在界面里看」；
- §11「常见失败与对策」追加一行「自动同步没动静」，列出四种原因
  （后台服务没跑 / 任务显式关了 / 端点不可达 / 连续失败 5 次后已停）。

### 122.3 `docs/已知限制.md`

- **§3.1 改写**：「定时触发有了，但**不是系统服务**」→「自动同步已经有了，但它**不是系统服务**」，
  写清托盘常驻形态自带自动同步、`monitor serve` 是**排障用的单任务形态**、
  周期对账与自动同步**不是一回事**；追加「同时最多 32 条循环，超出不启但显式报」；
- **新增 §3.3「自动同步不保证秒级」**（事件会丢、NAS 约 64 秒才发现断开、不承诺秒级）；
- **新增 §3.4「同一个任务同时只跑一个同步轮次」**（手动与自动互斥、跳过不排队、
  跨机靠 `--lease`）。

### 122.4 顺带补的代码：`status` 文本输出加一行

原来 `status --json` 有 `autoSync`，但**文本输出没有** ——
手册要写「实测输出」，写不出就不准。补 `DescribeAutoSyncLines`：
开时写「自动同步：开（无变化时每 15m 对账一次；关掉用 --no-auto-sync）」，
关时写「自动同步：关（可用 --auto-sync 开启；开启后文件变化会自动同步）」。

★ 用**生效值**（`AutoSyncEffective`）而不是落盘字段：
字段缺失（老任务）按开算，若把 null 说成「关」就是骗人
（那会让用户以为「升级后不会自动同步」）。

新增测试 2 项（`HostCliTests`）：`status` 回显「自动同步：开」、
回显「自动同步：关」并给出开启方法。

### 122.5 文档里的说法逐条对着代码核过

| 文档说法 | 代码依据 |
|---|---|
| 默认开 | `TaskDefinition.AutoSyncEffective => AutoSync ?? true` |
| 15 分钟周期 | `MonitorLoopOptions.Interval` 默认 15m |
| 最多 32 条循环 | `TaskSyncLoopManager.MaxAutoSyncLoops = 32` |
| 连续 5 次失败后停 | `TaskSyncLoopManager.MaxConsecutiveFailures = 5` |
| 手动与自动互斥 | `TaskSerialGate`（手动排队、自动抢不到就跳过） |
| NAS 约 64 秒才发现断开 | WORKLOG §110 实测（#34 未修） |
| `status` 不知道后台循环状态 | `status` 是独立进程，读不到 `TaskSyncLoopManager` |

### 122.6 门禁

- build 12 项目 0 错误 0 警告；
- test **1798 通过 / 32 跳过 / 0 失败**（1830 总，+2）；
- `dotnet format --verify-no-changes` 干净。

## 123. 详解 #33 那个 flake，并撞出三个产品缺陷（登记 #41）（2026-12-20）

### 123.1 这个 flaky 用例在测什么

`HostCliMonitorTests.变化提示会触发一轮同步_把新文件同步过去`：
起一个 `monitor`（`--interval 0 --poll-interval 200ms --max-rounds 2`），
同时不停往 A 侧写 `new.txt`，期望监控**自己发现变化**并把文件同步到 B。

它测的是**整条变化检测链路**的端到端证据：
`FSW → ChangeMonitor → 脏标记文件 → MonitorLoop 轮询读它 → 触发一轮 → 复制`。

### 123.2 为什么会卡死（结构原因）

同步有**三条**触发路径：

| 路径 | 快慢 | 可靠性 |
|---|---|---|
| 手动「立即同步」 | 立即 | 可靠 |
| **文件变化提示**（FSW / SMB CN） | 快 | **会丢**（项目规范明写「事件不可信」） |
| **周期对账**（默认 15 分钟） | 慢 | 可靠（完整扫描兜底） |

这个用例用 `--interval 0` **关掉了周期对账**（可靠性兜底），
于是只剩「变化提示」这一条路。而变化提示**按设计就允许丢**。

> 一句话：**这个测试把产品的保险丝拆了，然后要求最不可靠的那根线绝不掉。**

提示一条都没到 → 脏标记永远不置位 → `HasChangeAsync` 恒为 false
→ 没有任何触发源 → 监控永远等 → 60 秒断言超时 → 红。

### 123.3 实测数据（说明它不是最近改动引入的）

| 场景 | 结果 |
|---|---|
| 单独跑该用例 | **12/12 全绿** |
| 全量并发跑（改动后） | 6 轮红 1 轮 |
| 全量并发跑（**改动前**的提交 `caba0ab`，worktree 检出） | 7 轮红 1 轮 |
| 同一批红的不止它一个 | 内存采样、文件占用预算也各偶发红过一次 |

**两边同频** → 是「机器忙时几个时间敏感的用例一起抖」，不是单点缺陷。

### 123.4 排查中撞出的三个**产品**缺陷（已登记 #41）

读代码时发现的，**与 #33 的测试竞态是两回事**，独立成立：

1. **事件源装不上 → 整个监控进程带堆栈崩溃**：
   `ChangeMonitor.StartAsync` 对 `source.StartAsync` **没有 try/catch**；
   而同文件的 `StopAsync` 是**有**的（「停监视失败不影响主流程结论」）——
   处置不对称。`new FileSystemWatcher` + `EnableRaisingEvents` 可能抛
   （目录临时不可用 / 共享冲突）。
2. **「该侧靠周期对账覆盖」是无条件说的**：但 `--interval 0` 时根本没有周期对账，
   这句话把用户引向一个不存在的兜底。
3. **「一个提示源都没有 + 周期对账也关了」→ 监控永远空转，不报错、不退出、不提示**：
   `ChangeMonitor` 接受空源列表不报错，`MonitorLoop` 只在「脏标记置位」或
   「周期到期」时跑轮次 —— 于是监控等一个永远不会来的信号。

### 123.5 复现尝试（诚实记录）

- 用独立的 shell 脚本精确复刻该用例（子进程起 monitor + 每 300 ms 写文件），
  **8 路并发全过**；再压 8 路并发也全过 —— 复现不出来。
- 结论：这个 flake 的触发条件是「**高并发全量跑**」特有的，
  单独复刻缺少那种负载形态（大量用例同时创建/删除临时目录、
  磁盘与调度器同时紧张）。

### 123.6 门禁

本轮只改了文档（待办清单 + WORKLOG），代码未动。

## 124. 重命名不再产生回收区副本 + 按钮高亮跟随真实焦点（2026-12-21）

### 124.1 现场反馈的两件事

1. **「从 root 里复制一个文件再改名」→ 对端回收区里多出一份**。
   用户视角：我只是改了个名字，为什么要进回收区？
2. **「按钮点过之后一直是橙黄色，焦点移走也不掉」**。

### 124.2 根因 1：引擎根本没有重命名识别

三方判定是**纯路径**的 merge-walk（`ThreeWayMerge.Decide`）：旧路径「A 没了」→ `DeleteOnB`，
新路径「A 多了」→ `CreateOnB`。两条路径各自独立，从不比对「它们是不是同一个文件」。

`docs/v3-同步引擎与三方状态机.md` §110–117 其实**要求**按文件身份识别改名
（稳定 FileId > 完整指纹 > 人工选择；多个同内容候选时不得自动配对）——只是从没实现。

### 124.3 做法

**依据：文件身份，不是内容哈希**

NTFS 上「卷序列号 + 文件索引」在 rename 后不变、copy 后不同。
哈希做不到这一点：它分不清「改名」和「删掉一个再建一个同内容的」。
能力探测（`EndpointCapabilityProbe` 的「文件 ID 稳定性」）早已在测这两种行为，
只是没人用它。

**两道门才信身份**（`WindowsFileSystemEndpoint` 构造函数）

1. 调用方要求取（`resolveFileIds`）—— 取身份要额外开句柄，不能默认开；
2. 端点**自己探测过** `StableFileId`。

刻意**不看** `PersistentFileId`：跨重启的稳定性没有任何端点能证明，
而重命名识别只在同一进程的多轮之间比 —— 需要的是「端点生命周期内稳定」。

**新增 `src/FileSync.Engine/Scan/RenameDetector.cs`**

- 每侧两套哈希表：`Vanished`（旧索引有、本轮没有）与 `Appeared`（本轮有、身份在 Vanished 里）；
- 每条上限 10 万，超了如实记 `Truncated`（宁可少认，不让它变成新的内存黑洞）；
- **只配文件、不配目录**（目录改名没有回收区副作用，且目录身份在多数端点不可靠）；
- **只在一侧内部配**（跨侧配对没有任何依据）。

**「这一轮确实没有」是幂等性的关键**

第一版只判「旧索引有、新索引没读到这条身份」，结果改名会在**之后每一轮反复被认出来**：
旧名字一直留在上一轮索引里（索引只记「扫到什么」，不记「谁被认成改名」），
于是每轮都重复执行一次删除 —— 回收区一轮多一条。修法是先收一份本轮路径集合，
只有「旧索引里有、且本轮确实不存在」才算 `Vanished`。

**判定侧怎么用**（`SyncEngine.RenameAdjusted`）

配对成功时把该路径的判定换成 `DeleteBoth`，**不是 `NoAction`**：
`NoAction` 什么都不做，基线里会一直留着旧名字，下一轮又判一次 `DeleteOnB`（实测第 3 轮就冒一条）。
`DeleteBoth` 的语义正好是「确认这条路径没有归属了，清掉 Base 记录」——
不动任何一端的文件，只让下一轮不再复述它。

**「上一轮索引」怎么留**

扫描索引每轮一个随机文件名，这一轮无从得知上一轮叫什么。做法：扫描**跑完之后**
把本轮索引复制一份固定名字到 `scans/<侧>/previous/previous.idx`。

三个坑（都实测踩到了）：

| 坑 | 现象 | 修法 |
|---|---|---|
| 开扫**之前**改名旧索引 | 别的调用方（`ScannerMemoryTests`、判定层）拿着 `IndexPath` 读不到文件 → `FileNotFoundException` | 改成跑完之后**复制** |
| 扫描**之后**才去查「上一轮」 | 拿到的就是「刚被覆盖成本轮」的那份，配不出任何改名 → 每轮都退化成删除 | 引擎在**扫描之前**复制一份快照，扫完用快照比 |
| `previous.idx` 放在 `scans/a/` 顶层 | 形状像扫描索引，会被 `StateArtifactPruner` 当「上一轮遗留」清掉，`StatePruneTests` 的「每侧只剩本轮一份」也不成立了 | 挪进 `scans/a/previous/` 子目录（`Classify` 只认 `scans/` 顶层与 `scans/spill/`） |

**不支持身份的端点**（多数 NAS）退化成老行为（删除 + 新建），零行为变化、零额外开销。
识别失败一律降级，**绝不因认不出改名让整轮同步失败**。

### 124.4 根因 2：按钮高亮把「最近点过」当成了「当前焦点」

`DrawCommandButton` 的高亮条件是 `UiCommandBar.IsCurrent(...)`，
而它的输入是 `_lastCommand` —— **最近一次操作**的快照，永远不会自己清掉。
于是点一下「立即同步」，那个按钮就一直是橙底 + 强调边框，切列表、切别的窗口都不掉。

修法：新增 `_commandFocused`，只有它和 `IsCurrent` **同时成立**才高亮。

- 置位：点底栏按钮（含禁用按钮 —— 说明板块要显示它）、Tab 进入动作栏（`_region == ActionBar`）；
- 清除：点到按钮以外任何地方、Tab 离开动作栏、`WM_KILLFOCUS`（窗口失去键盘焦点）。

右侧说明板块仍用 `_lastCommand`（「上次点了什么」在那里是正确语义）。

### 124.5 首次配置后的自动同步：**代码本来就是对的**（补了测试守住）

链路是这样走的，逐段查过：

1. `UiNewTaskView.TryBuildConfig` 不写 `AutoSync`（`null` = 用户从未选择 = 生效值 `true`）；
2. `SessionHost.SaveTaskConfig` 保存后 fire-and-forget 调 `_autoSync.RequestApply(taskId)`；
3. `TaskSyncLoopManager.ApplyCoreAsync` → 停旧循环 → 读定义 → `AutoSyncEffective` 为真 → `StartLocked`。

`AutoSyncIpcTests` 原本只覆盖「显式 `true`」。补了一条用户场景的用例：
**不写该字段时保存，循环也必须立刻起来**（`首次新建任务不写AutoSync字段_也立刻开始自动同步`）。

### 124.6 新增测试（`tests/FileSync.Tests/RenameSyncTests.cs`）

真实 NTFS 两端 + `TaskWorkspace` + `SyncEngine.RunAsync`，五条：

| 用例 | 守什么 |
|---|---|
| `本地改名_对端不留回收区副本` | 改名后回收区**一条都没有**，新名字出现、内容对 |
| `复制一份再改名_两份都在_回收区为空` | 用户的真实用法：复制不是移动，原文件不被吞 |
| `真正的删除仍然进回收区` | 别把删除顺手吞掉（方向安全） |
| `改名之后再跑一轮_回收区仍然为空_结果幂等` | 幂等：第二轮不能再删一次（上面那个坑） |
| `支持文件身份的端点_能给出稳定的文件身份` | 前提：rename 后身份不变、copy 后不同 |

**为什么测试里手工构造 `EndpointDescriptor` 而不用 `CreateProbed`**：
探测会真的在 root 里建文件、改名、复制，并行跑全量时这些临时文件会跟别的用例抢句柄，
探测偶发降级成 `Partial` → 重命名识别被关掉 → 用例假红（实测：全量并行 3 次红 3 次，单跑必绿）。
「探测能不能得出稳定身份」是 `EndpointCapabilityProbeTests` 的职责；
本类只验引擎拿到稳定身份之后的行为。

### 124.7 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`：**1836 项 = 1804 通过 / 32 SMB 跳过 / 0 失败**（本机并行跑；
  主干上「并行时几个时间敏感用例偶发抖」是既有现象，见 §123.3 —— 本轮改动前后同频）
- `dotnet format --verify-no-changes`：干净

**明确没做的**：

- **不做跨侧配对**（A 侧改名不影响 B 侧的观察规则）。
- **不用内容哈希兜底**：哈希分不清「改名」与「同内容的删+建」，硬配会在
  「先复制再删原文件」时让对端少一个文件。宁可多一份回收区副本。
- **不动 `schemaVersion`**：没有新增持久化格式（`previous.idx` 就是扫描索引本身，格式不变）。
- **不配对目录改名**：目录改名在判定表里是「删空目录 + 建目录」，没有回收区副作用。

## 125. 去掉托盘气泡，改成任务列表里的「自动同步」列（2026-12-21）

### 125.1 现场反馈

「立即同步时右下角弹窗提示，这样不好。在列表里增加一个属性显示自动同步是否已开，不用弹窗。」

### 125.2 那个气泡是什么

不是「立即同步」的提示，是 **`AutoSyncUpgradeNotice` 的首次升级提示**：
`ipc serve` 起来后，如果发现存在**没显式配过自动同步**的老任务（`AutoSync is null`），
就往托盘图标上挂一条 `NIF_INFO` 气泡，文案是「已为 N 个原有任务开启自动同步」。

它只在 Host 启动时弹一次（写标记文件后不再弹），但**用户看到的时机正好是「点完立即同步回来」**
—— 所以被理解成「立即同步的弹窗」。用户的判断是对的：这件事**不该用通知说，该在列表里常驻显示**。
气泡只出现几秒、说一次就没了，而「自动同步到底开没开」是个**持续想知道**的状态。

### 125.3 做法

**1）整条气泡链路拆掉**

| 文件 | 动作 |
|---|---|
| `src/FileSync.Host/Monitoring/AutoSyncUpgradeNotice.cs` | **删除**（它的唯一职责就是决定「要不要弹气泡」） |
| `tests/FileSync.Tests/AutoSyncUpgradeNoticeTests.cs` | **删除**（6 项，测的是「弹不弹」的规则） |
| `IpcCommand.cs` | 删掉调用点（含 `showBalloon` 那段 try/catch） |
| `BackgroundShell.ShowBalloon` | 删除 |
| `TrayIcon.ShowBalloon` | 删除（`NIM_MODIFY` + `NIF_INFO` 那套） |
| `ShellNative.NifInfo` / `NiifInfo` | 删除常量（`NOTIFYICONDATA` 的**结构体字段保留** —— 布局不能改） |

**为什么不留下 `ShowBalloon` 备用**：留着就一定有人再拿它弹右下角。
需要提醒用户的事，产品上要么进列表/详情，要么进日志；没有第三种。

**2）任务列表新增「自动同步」列**

`UiTaskColumn.AutoSync`，位置在「状态」右边 —— 先看「在干活吗」，再看「自动同步开没开」，语义相邻。

显示分四档（`UiTaskColumns.AutoSyncText`）：

| 文字 | 含义 |
|---|---|
| `关` | 用户关了自动同步（只跑手动） |
| `开` | 开着且正在跑（`running`；或本 Host 没装配循环管理器、无从判断） |
| `开·停` | 开着但循环停了，需要人看一眼（原因在详情区） |
| `开·限` | 开着但因超出 `MaxAutoSyncLoops` 没启用 |

**为什么不是简单的「开 / 关」**：配置说「开」和「真的在跑」是两件事
（`TaskSummary.AutoSyncEnabled` 与 `AutoSyncState` 分开的理由就在这）。
只显示「开」的话，「配置开着但循环停了」这种最需要人管的状况在列表里**完全隐形** ——
用户会以为它在同步，其实一个文件都没在动。

`开·停` / `开·限` 用字不用色：列表里颜色已经承载状态色点，不再叠一层语义。

**列宽 60px**：约束来自表头「自动同步」4 个汉字（按半角 7px / 全角 14px 估约 56px）。
实测 820px 窗口下 8 列全在，目录列仍有 202px。

**丢列顺序**：`Scanned → AutoSync → Recovery → Conflicts → State → Direction → RootB → RootA`。
自动同步排在「上次扫描」之后、冲突/恢复之前 —— 窗口窄到放不下时，
「有几个冲突待处理」比「自动同步开没开」更急。

### 125.4 新增测试

`tests/FileSync.Tests/UiTaskColumnsTests.cs` 三条：

- `自动同步列分得清开着在跑与开着没跑`：四档取值全覆盖，含「无从判断时为 `开`」（不假装在跑也不谎报停了）；
- `自动同步列四种取值互不重复`；
- `自动同步列宽放得下表头与最长数据`。

已有用例跟着改：「宽窗口下所有列都在」7 → 8 列、「窄窗口按固定顺序丢列」补 `AutoSync`。

### 125.5 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（串行全量）：**1833 项 = 1801 通过 / 32 SMB 跳过 / 0 失败**
  （总数 -3 = 删掉 6 条升级提示用例 + 新增 3 条列用例）
- `dotnet format --verify-no-changes`：干净

**明确没做的**：

- **没动 `NOTIFYICONDATA` 结构体**：删的只是两个常量，结构体字段必须留（布局变了托盘图标本身就会坏）。
- **没保留「通知用户」的替代通道**：这类状态进列表/详情，不弹任何东西。
- **没改 `docs/待办清单.md`**（`docs/` 只读）—— 那里的 #40 第 9/10 步描述已与实现不一致
  （第 10 步「升级提示」已整条移除），需要用户授权后才能同步。

## 126. 端点可达性可见：说清「哪一侧掉了、为什么、等了多久」（2026-12-21）

### 126.1 现场问题

「界面要能看出 rootA / rootB 是否可达。B 是 NAS，NAS 脱离网络时程序怎么走？界面有显示吗？」

### 126.2 查完的结论：**基本看不见**，有 5 个缺口

| # | 缺口 | 后果 |
|---|---|---|
| 1 | 全链路**不带侧别** | 界面只能说「等待端点恢复」，答不出「NAS 断了还是本地盘掉了」 |
| 2 | 列表里等待态被兜成 `开` | 「NAS 掉线 2 小时」与「一切正常」长得一模一样 |
| 3 | **端点建不起来时不记等待态** | NAS 刚断那一瞬间界面显示「正在运行」，实际一个文件都没动 |
| 4 | 错误原文全程没落地 | 看不到「找不到网络路径 (53)」 |
| 5 | UI 无定时器、无事件推送 | 数字不会自己走（**这次按用户要求保持不动**，见 126.6） |

第 3 条最严重：它正好违反 `docs/待办清单.md` §40.9.1 的
「**绝不得**把『等待恢复』伪装成『一切正常』」，而 NAS 刚断时走的就是这条路。

### 126.3 做法

**侧别怎么传下来**

`EndpointException` 新增 `Side`（+ `WithSide()`）。三道口子按顺序补：

1. **建端点失败**（`EndpointFactory.Create`）：加 `side` 参数，`TaskLoader.BuildOrThrow` 分别传 `"a"` / `"b"`。
   这一步就可能失败（NAS 掉线最先卡在这里），工厂本身并不知道自己在为哪一侧服务。
2. **引擎解包时**（`SyncEngine` 的 `catch (EndpointSideFailureException)`）：
   `throw failure.Failure.WithSide(failure.Side)` —— 以前直接 `throw failure.Failure`，
   侧别就丢在这里。
3. **监控层**（`TaskSyncLoop` → `MonitorRoundResult.Side` → `LoopHandle` → `AutoSyncLoopStatus` → `TaskSummary`）。

`WithSide` 三条纪律：返回自身（堆栈不变）、**先到先得**（内层判定过的不改口）、
**`"?"` 一律丢弃**（那是引擎内部的 `UnknownSide` 占位符，流出去界面会写出「? 侧不可达」；
宁可如实说「不知道」）。

**等待态的两个入口收成一个**

`LoopHandle.MarkWaiting(side, error)`：

- 一轮跑完但端点不可达（`OnRound`）；
- **端点连建立都失败**（`RunLoopAsync` 的 `catch`）—— 补上这个，第 3 号缺口才消失。

同时记住 `WaitingError`（错误原文），成功时三条一起清。

**界面**

- 任务列表新增 **「可达」列**：`A✓ B✓` / `A✓ B✗` / `A✗ B✓` / `A? B?`
  - 非等待的那一侧标 `✓`（它确实是好的，标坏会让人以为两边都出事）；
  - **不知道哪一侧时两侧都标 `?`**，绝不猜；
  - 「没在等」= 两侧 `✓`，含义是「最近一次真实 IO 成功了」，不是「此刻 ping 通了」。
- 「自动同步」列新增 **`开·等`** 档（以前被 `_ => "开"` 兜住）。
- 详情区：`自动同步：开（等待 B 端恢复，已等 12 分钟｜找不到网络路径（Win32 53））`。
- 顺手修掉一个真 bug：详情区写着 `**已停**`，而那里是纯 Win32 GDI 绘制、**不解析 Markdown** ——
  星号会原样画到界面上。已去掉。

**列宽/丢列**：`可达` 58px；丢列顺序里排在目录列**之前**（NAS 掉线时整列都在喊，
但 240px 极窄窗口下把它留着会把目录列挤没）。

### 126.4 一个差点改错的地方（记下来免得后人重犯）

第一版回归用例用「本地不存在的目录」模拟 B 侧断网 → 循环**直接停掉**，
报「B 端同步 root 不存在或不是目录」。

**这不是 bug，是正确行为**：`TaskValidation.ResolveRoot` 对本地路径判「不存在 = 配置写错」（退出码 3），
对**远端路径**（UNC / 网络映射盘）才交给探测层按「端点不可用」（退出码 6）处理 ——
因为共享掉线与共享名写错在文件系统层分不开。
我差点为了「让测试变绿」去放松这个判定，那是把真事故的防线拆掉。

### 126.5 测试

- `TaskSyncLoopManagerTests` 新增 3 条（+3，全部不碰网络）：
  端点异常带得动侧别、`"?"` 不流到界面、等待状态带侧别与原因走到 IPC 契约并渲染出 `A✓ B✗`；
- `UiTaskColumnsTests` 新增 3 条：指出哪一侧掉的、不知道时两侧都标 `?`、`开·等` 单独一档；
- 既有列用例跟着改（8 → 9 列）。

**为什么不拿真 UNC 做单测**：拨不通的地址要等 TCP 超时（几十秒），
写进单测就是一条随机红的用例 —— 第一版实测 30 秒都等不到日志，
不是代码错，是它压根还在探测阶段。

### 126.6 明确没做的

- ~~不加定时器/不让 UI 自己轮询~~ → **已在 §127 按用户口径补上**（窗口在眼前时每 10 秒刷新）。
- **不做主动探测**：`EndpointCapabilityProbe` 会在用户的 NAS 上建目录、跑 17 项、
  掉线时阻塞数秒，**不能当心跳**。现在的可达性结论全部来自「最近一轮真实 IO」，
  这是诚实的口径，不是实时的 ping。
- **`status` CLI 不显示可达性**：`HostCliMonitorUnavailableTests` 把「status 不碰端点」钉成了契约。

### 126.7 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（并行全量，本轮一次通过）：**1839 项 = 1807 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净

## 127. 「操作 / 不操作」的口径落地：窗口在眼前就刷新（2026-12-21）

### 127.1 用户把口径说清楚了

§126 我按「只在操作时刷新」实现，但没定义什么叫「操作」。用户的补充是：

> **「当打开 UI 界面时就认为是操作；退出 UI 界面、只有后台运行程序时则是不操作。」**

这个口径比我原来的实现合理：之前界面上那一列**只有你点一下才会变**，
而「NAS 断了没」恰恰是「你不点也得知道」的事 —— 那等于这一列基本没用。

### 127.2 为什么这不违反「规范禁止定时器」

`docs/UI方案-自绘低内存.md` §4 禁的是「**空闲**时也空转」（理由：怕耗电、怕空闲 CPU 不为 0）。
本项目的底线一直是 **空闲 CPU ≈ 0**，不是「代码里不许出现 SetTimer」。

按新口径，判据是**窗口在不在眼前**，与「鼠标多久没动」无关：

| 状态 | 刷新 | 依据 |
|---|---|---|
| 窗口可见 | 每 10 秒 | 用户看得见，状态必须跟着变 |
| 最小化 | **一个 tick 都不跑** | 用户看不见，刷新毫无意义 |
| 隐藏 / 未显示 / 已销毁 | 不跑 | 只剩 Host 后台跑 = 用户说的「不操作」 |

也就是说：**空闲时（窗口最小化或关掉）CPU 仍然是 0**，规范的本意没被改。

### 127.3 做法

- `WM_TIMER` + `SetTimer`（**不是**后台线程 / `Task.Delay` 循环）：
  定时器由消息循环驱动，不可见时根本没装，天然活在 UI 线程上、不需要跨线程同步。
- 三个时机同步可见性：`ShowWindow` 之后、`WM_SIZE`（最小化 / 还原都走它）、`WM_SHOWWINDOW`；
  `WM_DESTROY` 里强制拆（否则消息会打到已销毁的 hwnd 上）。
- `_statusRefreshTimerArmed` 防重复 `SetTimer` —— 装两次会新建一个，旧的永远拆不掉。
- 每次 tick 再确认一次可见性（定时器可能与「刚被隐藏」擦肩而过）。

**tick 里刻意做得很轻**：

1. 只发一条 `ListTasks`（一页），Host 侧**不碰端点、不扫盘**；
2. 保留当前页起点与选中项（绝对下标），不会把用户正在看的那一行刷掉；
3. **只在任务列表画面刷新** —— 配置页 / 日志 / 文件对一律不动（那里的编辑不能被后台刷新打断）；
4. 输入框激活 / 确认层 / 帮助浮层期间跳过。

10 秒的依据：这一列要说的是「NAS 断了没」，比这更细的精度对用户没意义，
更稀又会让人以为卡住了。

### 127.4 口径抽成独立纯函数

`UiStatusRefresh.ShouldRefresh(visible, iconic)` —— 这是「操作 / 不操作」的**唯一实现**。

抽出去的理由：它是「空闲 CPU≈0」与「界面要看得到实时状态」这两个要求的**接合点**。
藏在 Win32 调用里就只能靠开窗口手测，改一行没人拦得住。
现在 `UiTaskColumnsTests` 用 4 个组合钉住它（可见不最小化 = 刷；其余三种 = 不刷）。

### 127.5 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（并行全量）：**1843 项 = 1811 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净

### 127.6 一句话记住这个设计

**窗口看得见 → 每 10 秒问一次 Host；窗口看不见 → 一个 tick 都不跑。**

## 128. 改名就地搬移（Move）步 1：判定层带上「改名线索」（2026-12-22）

### 128.1 背景

待办 #42 的详案（`docs/experiments/29-改名就地搬移详案.md`）要做的是：
**用户改个文件名时，对端不要把整份内容重传一遍**，而是在对端**原地搬名**。

今天的行为（详案 §1.1）：改名识别只解决了「旧副本别进回收区」，
**新路径仍然是 `CreateOnB`** → 走 `ExecuteCopyAsync` 把内容整份重写一遍。

### 128.2 本步做了什么

三件事，都在**判定层**，不碰文件系统：

| 件 | 位置 | 改动 |
|---|---|---|
| 反向索引 | `src/FileSync.Engine/Scan/RenameDetector.cs` | 新增 `_renamedFromOnA/_renamedFromOnB`（终点 → 起点） |
| 线索字段 | `src/FileSync.Core/Merge/ThreeWayMerge.cs` | `MergeResult.RenamedFrom`（`RelativePath?`） |
| 标注 | `src/FileSync.Engine/Sync/SyncEngine.cs` | `RenameAdjusted` 对 `CreateOnB/CreateOnA` 补 `RenamedFrom` |

**为什么必须先做反向索引**（详案 §5.1 特别标了星）：

`TryGetRenamedFrom` 原来是 `foreach (pair in names.Values)` —— 在**全部配对**里线性扫一遍。
判定流里每条路径都会问一次「你是不是某次改名的终点」，
于是 10 万条配对 = 10 亿次比较。改成哈希查找后是一次 O(1)。

**反向索引的建法有一个坑**：配对表不保证「一个终点只被一条起点认领」。
目录展开（`ExpandChildren`，目录改名时把子项也登记成改名）就可能与指纹配对撞上。
所以建索引时**撞车就整条弃用**（不是「最后一个赢」）：
猜一个就是拿数据冒险，退回「删除 + 新建」安全。

**方向别搞反**：`CreateOnB` = 要把 A 的东西送到 B → 改名发生在 **A 侧** → 查 `_renamedFromOnA`；
`CreateOnA` → 查 `_renamedFromOnB`。

### 128.3 明确没做的

- **不改判定结论**：`RenamedFrom` 只是追加线索，`CreateOnB` 仍然是 `CreateOnB`。
- **不碰「改名 + 改内容」**：内容是否同源是**步 3**（计划改写层）的事，
  这一步只把「谁改成了谁」这条线索带上来。
- **不动 `RenameDetector` 的判据**：严格一对一、指纹撞车整组放弃，一个字没改。

### 128.4 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1849 项 = 1817 通过 / 32 SMB 跳过 / 0 失败**
  （本机并行跑时 3 个 IPC/监控用例偶发抖，每次红的不一样 —— 是 §123.3 那个既有现象，
  改动前后同频；用 `-- xUnit.ParallelizeTestCollections=false` 复核为全绿。）

## 129. 改名就地搬移（Move）步 2：计划项带两个字段 + 计划格式 v2→v3（2026-12-22）

### 129.1 背景

步 1 已经把「谁改成了谁」这条线索带到了判定结果里（`MergeResult.RenamedFrom`）。
但**计划层还不知道**：判定流里一条路径只对应一个计划项，
而「改名」是**一对**路径（旧路径的删除 + 新路径的复制）。

### 129.2 本步做了什么

| 件 | 位置 | 改动 |
|---|---|---|
| 计划项 | `src/FileSync.Engine/Model/SyncPlan.cs` | `SyncPlanItem.RenameCleanup` + `SyncPlanItem.MoveSourcePath` |
| 磁盘格式 | `src/FileSync.Engine/Plan/PlanStore.cs` | `PlanFormat.CurrentVersion` **2 → 3** |
| 计划器 | `src/FileSync.Engine/Plan/Planner.cs` | 删除项打 `RenameCleanup`；复制项打 `MoveSourcePath` |

**`RenameCleanup` 为什么必须单独一个标记**：

用户配置的「永久删除」与「改名清理」**都**落到 `DeletePermanent`，从动作上看不出来。
但只有后者才可能参与「就地搬移」（旧路径不是删，而是改名到新路径）。
两者混在一起时，**用户主动删的文件会被当成改名而搬走** —— 那是事故。

**`MoveSourcePath` 在计划里只是线索**：写在复制项上，**不改变动作**。
真正生效在步 3（`RenameMoveRewriter`）——那里要把计划读两遍，
才能把这一对（旧路径删除 + 新路径复制）合成一个 `Move` 而不破坏路径顺序。

### 129.3 计划格式 2→3 的影响面

- 新计划写 v3；**v2 计划被拒**（`PlanReader.ReadHeader` 对 `version < CurrentVersion` 抛
  `InvalidDataException`）→ 触发重扫（安全）。
- 计划文件是**每轮现生成现消费**的，状态目录里不会残留「未执行完的 v2 计划」；
  现有的 `StateArtifactPruner` 会清掉不再被使用的旧计划文件。
- 编码格式末尾追加两段（`MoveSourcePath` 字符串 + `RenameCleanup` 字节），
  `MaxEncodedSize` 已同步；`Decode` 对非法标记抛 `InvalidDataException`。

### 129.4 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1849 项 = 1817 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净

## 130. 改名就地搬移（Move）步 3：计划改写器（两遍改写）+ 计数调整（2026-12-22）

### 130.1 背景

步 2 已经在计划项上带了两个线索（`RenameCleanup` / `MoveSourcePath`），
但**计划还是老样子**：一条「复制新路径」+ 一条「永久删旧路径」。
本步把这一对**合成一个「原地搬名」**。

### 130.2 为什么在**计划层**改写，而不是在判定层合成一个 decision

判定流有强顺序约束：**必须按路径前序序到达**（父目录先于子项），
乱序项一律不进计划。而一对改名的「旧路径」与「新路径」哪个排在前面**不确定**
（`new.txt` < `old.txt`，但 `a.txt` < `z.txt` 反过来）。
在流里就地合成会破坏顺序 → 计划顺序校验会把它们踢掉。

计划文件**已经在磁盘上、已经按路径排好序**：读两遍就能改写而不乱序。

### 130.3 新增：`src/FileSync.Engine/Plan/RenameMoveRewriter.cs`

| 遍 | 做什么 |
|---|---|
| 第 1 遍 | 只读，建两张小索引：旧路径的删除项（`DeletePermanent` + `RenameCleanup`）、新路径的复制项（`Copy` + `MoveSourcePath` 非空） |
| 第 2 遍 | 重写：旧路径的删除项**丢弃**，新路径的复制项**原地改成 `Move`** |

**四道硬门全部落在改写时**（详案 §4）：

| 门 | 判据 | 不满足时 |
|---|---|---|
| 1 改名配对成立 | 复制项的 `MoveSourcePath` 非空，且旧路径确实有一条「改名清理」删除项 | 不配对 |
| 2 旧路径可删 | 删除项是 `DeletePermanent` **且** `RenameCleanup` 为真 | 不配对 |
| 3 新路径是新建 | 该项是 `Copy` | 不配对 |
| 4 ★ **内容同源** | 两个指纹都是 `Full` **且值相等** | 不配对 |

★ 第 4 道是硬门：配对证明的是「同一份文件换了位置」，**不是「内容相同」**。
「改名 + 同时改内容」在指纹级配对上是成立的 —— 搬过去会让对端旧内容留在新名字下。
不相等就退回「复制 + 永久删」，**不得静默降级**。

**方向也是一道隐含门**：旧路径的删除项与新路径的复制项必须指向同一侧
（搬移是「目标端内部」的改名）。

### 130.4 顺序天然保持

`Move` 占的是**原 Copy 的槽位**（新路径原位置），旧路径的删除项直接消失，
剩下的序列仍严格按路径递增 → `Planner` 的顺序校验、`Executor` 的执行顺序都照旧。

### 130.5 计数要跟着调（否则预览与审计报告在撒谎）

`PlanSummary` 新增 `MoveCount`；`CopyCount` / `DeleteCount` / `PermanentDeleteCount` /
`ItemCount` 都要扣掉被改写的数量（每对：少 1 个复制、少 1 个永久删、总数少 1 项）。
`SyncCommand` 的 JSON 加 `moveCount`，文本输出与审计报告各加一行。

### 130.6 一个坑：改写时的文件替换

改写是「读 planPath → 写 stagingPath → 替换 planPath」。
**读句柄必须在替换之前关掉**：Windows 上目标文件被打开（且不允许 `FILE_SHARE_DELETE`）时，
覆盖替换直接失败（Win32 32）。所以代码里读句柄的作用域严格包在替换之前。

### 130.7 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1855 项 = 1823 通过 / 32 SMB 跳过 / 0 失败**
  （本步新增 `RenameMoveRewriterTests` 6 项）
- `dotnet format --verify-no-changes`：干净

**本步还没接线**（引擎还不会调用改写器）：执行层（步 4）不认 `Move` 动作之前接线，
本轮同步会「复制没做、旧文件也没删」—— 那是对端数据错位。
所以接线随步 4 一起落。

## 131. 改名就地搬移（Move）步 4：执行层的「复核 → 搬 → 复核」（2026-12-22）

### 131.1 背景

步 3 已经能把计划里的「复制 + 删旧」改写成 `Move` 动作，但**执行器还不认这个动作**
（原来的 switch 落到 `_ => Skipped("不支持的动作")`）。
本步补上执行器，并把改写器**接到引擎上**。

### 131.2 执行顺序（每一步都可重放）

```
1. OperationPrepared（目的地 = 新路径）
2. 复核源端（新路径那一侧）：仍在、是文件、长度与完整指纹与预期一致
3. 复核目标端：新路径必须不存在；旧路径必须存在、是文件、完整指纹与预期一致
4. MoveAsync（旧路径 → 新路径，replaceExisting: false，绝不覆盖）
5. 复核：新路径存在且是文件、长度一致，旧路径已消失
6. OperationCompleted → 旧路径 TombstoneRecorded
7. 基线：新路径写新条目，旧路径写墓碑
```

**第 3 步为什么要再读一遍旧文件**：`FileMetadata` 里没有内容摘要（只有长度与时间），
「旧文件是不是计划里那份」只能靠 `OpenRead` + `ContentDigest.OfStream` 算一遍证明
（与 `ValidateTargetPreconditionAsync` 同一做法）。
这一步是**搬得对不对**的唯一硬保证：搬错了就是把两份不同内容当成一份 ——
那比多一份回收区副本严重得多（会静默数据错位）。

### 131.3 与详案的一处偏差（已记录，待拍板）

详案 §5.4 第 5 步写的是「复核：新路径存在**且内容 == ExpectedSourceFingerprint**」。
本步**只复核存在性、类型与长度，不再算一遍摘要**。

理由：搬移前后是**同一个文件**（同卷改名不改字节），第 3 步刚证明过它的摘要；
再读一遍证明不了新信息，却要多付一次**全文读**——大文件时这一读就是主要成本。
第 5 步只回答「搬移真的发生了吗」（新路径在、旧路径没了、长度对）。

**另一处成本事实（需要拍板）**：第 2 步的源端**完整指纹**复核意味着
「源端那个文件也要全文读一遍」。于是搬移路径的总代价是 **2 次全文读**，
而今天的复制路径是 **1 次全文读 + 1 次全文写 + 1 次临时文件回读**。
对 NAS 目标端来说，读比写便宜（服务端页缓存），所以仍是净赚，但**没有详情案 §1.2 说的那么夸张**。
若把第 2 步降级成「只查存在性 + 类型 + 长度」，总代价降到 1 次全文读，收益会大一倍 ——
代价是「源端在本轮扫描之后被改过」这件事要靠下一轮自愈（Base 对不上 → 下一轮重新复制）。
**这属于设计选择，本轮按详案原文实现（保留完整指纹复核），把选择权交回监督者。**

### 131.4 三处配套改动

| 件 | 改动 | 为什么 |
|---|---|---|
| `ExecutionItemResult.ExtraBaseEntries` | 新增 | 搬移一次产生**两条**基线变更（新条目 + 旧墓碑），原来只能带一条 |
| `OperationJournalPayload.MoveSourcePath` | 新增 | 恢复器靠它找「旧路径现在怎么样」 |
| `AppendAsync(..., pathOverride)` | 新增可选参数 | 旧路径墓碑记录讲的是**旧路径**，写成新路径就成了假记录 |

### 131.5 接线（改写器接到引擎上）

`SyncEngine.RunOnceAsync` 在 `planner.PlanAsync` 之后调用 `RenameMoveRewriter.RewriteAsync`，
并把计数调回来（`CopyCount` / `DeleteCount` / `PermanentDeleteCount` / `ItemCount` 各扣掉被改写的数量，
新增 `MoveCount`）。

**改写失败怎么办**：计划文件本身没被动过（改写是「先写临时文件、最后才替换」），
所以直接用原计划执行 = 退回「复制 + 永久删」，并把原因写进
`PlanSummary.MoveRewriteDiagnostic`（CLI 文本输出会打出来）——**不许静默降级**。

★ **接线随本步一起落**：步 3 单独落会「复制没做、旧文件也没删」（对端数据错位），
因为执行层那时还不认 `Move`。所以步 3 的提交只交付改写器本身。

### 131.6 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1860 项 = 1828 通过 / 32 SMB 跳过 / 0 失败**
  （本步新增 `ExecutorMoveTests` 5 项；`RenameSyncTests` 加了 3 条「这一轮确实走了搬名」的断言）
- `dotnet format --verify-no-changes`：干净

**端到端已验证**：真 NTFS 两端 + 真实引擎下，
- 带文件身份的改名 → `MoveCount = 1`；
- **生产配置**（`resolveFileIds: false`，只能靠内容指纹配对）改名 → `MoveCount = 1`；
- 整个目录挪动（3 个文件）→ `MoveCount = 3`（每个文件一次搬名，不重传内容）。

## 132. 改名就地搬移（Move）步 5：失败回退（复制 + 审计 + 永久删）（2026-12-22）

### 132.1 为什么必须做

不做回退的话，「搬移」就成了一个**新的失败模式**：
跨卷、端点不支持改名、权限不足 —— 这些在复制路径上根本不是问题，
有了搬移却变成整轮同步失败。详案 §3 的目标里写得很清楚：
「任何一步条件不满足 → 自动退回今天的行为，**不引入新的失败模式**」。

### 132.2 回退的语义 = 今天的行为

```
1. 复制：源端新路径 → 目标端新路径（复用 CopyAndCommitAsync）
2. 永久删旧路径：审计先行 → 删除 → 复核旧路径已消失（复用 ExecuteDeletePermanentAsync）
```

**审计不能丢**：旧文件是被直接删掉的（不进回收区），审计记录是它唯一的证据来源。
`ExecuteDeletePermanentAsync` 自带「审计先行」，所以复用它就等于把审计保住了。

**回退前还要再查一次新路径**：不得覆盖别人刚写进去的文件。

### 132.3 哪些情况走回退，哪些不走

| 情况 | 处理 | 理由 |
|---|---|---|
| 源端复核不过（不存在 / 变成目录 / 长度变了 / 内容变了） | **直接失败**，不回退 | 本轮计划的前提已不成立；回退的复制会因为摘要对不上而失败，白折腾。下一轮重扫时拿到新鲜观察 |
| 目标端复核不过（新路径已存在 / 旧路径没了 / 旧路径不是文件 / 旧文件内容变了 / 缺旧指纹） | **回退** | 回退 = 今天的行为，结论不会比今天差 |
| `MoveAsync` 失败（跨卷 / 不支持 / 权限） | **回退** | 这正是回退存在的理由 |

### 132.4 回退后「复制成功但删除失败」怎么办

算**失败**（不许把「旧文件还在」说成成功）。
后果：复制已经落地（新路径有内容），但旧路径没删掉。
下一轮自己收敛：新路径两边都在且内容相同 → 接纳为共同基线；旧路径 → 删除结论。
（这与今天一致：今天也是「复制项成功、删除项失败」，只是今天基线会立刻推进。）

### 132.5 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1861 项 = 1829 通过 / 32 SMB 跳过 / 0 失败**
  （本步新增回退用例 1 项，并把两条用例的期望改成回退后的真实行为）
- `dotnet format --verify-no-changes`：干净

**回退路径已被真用例走过**：`FakeEndpoint.MoveFailure` 精确注入「旧路径 → 新路径」这一次失败，
断言：整件事仍然成功、新路径内容对、旧路径没了、回收区 0 条、**有 `PermanentDeleteRecorded` 审计**、
基线有新条目 + 旧墓碑。

## 133. 改名就地搬移（Move）步 6：启动恢复的 Move 分支（2026-12-22）

### 133.1 背景

崩在搬移中间时，启动恢复器要能判断「搬成了没有」。
原来 `StartupRecovery.Decide` 只按动作类型分支，`SyncAction.Move` 会落进 `default => NothingToDo`。

### 133.2 判定表（详案 §5.6）

| 证据 | 结论 | 处置 |
|---|---|---|
| 新路径存在且内容 == 期望，旧路径已消失 | 已提交 | 补记 `TargetCommitted` / `Completed` / `BaselineUpdated`，写 Base（新条目 + 旧墓碑） |
| 旧路径存在，新路径不存在 | 没搬成 | `NothingToDo` → 重扫重来（下一轮会重新判定） |
| 旧路径与新路径**都在** | 证据不足 | `RecoveryRequired`（人工） |
| 两个**都不在** | 证据不足 | `RecoveryRequired`（人工） |

**「两个都在」为什么交人工**：那可能是两种完全不同的情况 ——
回退路径里的「复制已落地、旧文件还没删」（窗口极窄），或别人刚好建了同名文件。
两种情况的正确处置不同，证据不足以区分 → 按「证据不足时禁止猜测」交人工。

### 133.3 三处配套改动

| 件 | 改动 |
|---|---|
| `RecoveryOperationPayload.MoveSourcePath` / `PendingOperation.MoveSourcePath` | 从 journal 里读回「旧路径」 |
| `RecoveryEvidence.MoveSourceExists / MoveSourceIsDirectory / MoveSourceHash` | 采集旧路径的状态（只有 Move 操作才采） |
| `StartupRecovery.CompleteMoveAsync` | 「已提交」的处置：补记记录 + 写 Base |

### 133.4 一个必须小心的地方：旧墓碑只在旧路径真的不在时才写

基线的墓碑说的是「这个路径已确认删除」。**旧文件还在时写墓碑是有害的**：
下一轮会把它判成「B 侧多出来的文件」→ 反向拷回 A（把旧文件复活）。
所以旧路径还在时**不写**墓碑，让下一轮按正常删除结论处理。

### 133.5 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1865 项 = 1833 通过 / 32 SMB 跳过 / 0 失败**
  （本步新增 `RecoveryMoveTests` 4 项）
- `dotnet format --verify-no-changes`：干净

**一次 flake 的 A/B 证据**（§123.3 那一类，本轮撞上了）：
串行全量跑时 `AutoSyncIpcTests.任务列表能看到自动同步的开关与运行状态` 偶发红，
报错在**测试自己的 Dispose**（`UnauthorizedAccessException: Access to the path 'replace-target.txt' is denied`）——
被锁住的文件全部来自 `EndpointCapabilityProbe`（`replace-target.txt` / `rex-*.txt` / `timestamp.txt`），
即后台自动同步循环还在探测时，测试就把临时目录删了。
**与本轮改动无关**（探测发生在扫描阶段，早于任何计划改写）：
在**改动前的提交 `f4191db`**（worktree 检出）上单跑 20 次同样红 1 次，同频。

## 134. 改名就地搬移（Move）步 7：测试补齐 + 随机模型撞出一个真缺陷并修掉（2026-12-22）

### 134.1 补齐的测试（详案 §7 的用例表逐条对）

| 详案用例 | 落在哪 |
|---|---|
| 文件改名（A 侧）走 MoveAsync、B 新名内容对、回收区 0 条 | `RenameMoveTests.改名后对端是原地改名_文件身份不变_没有重传内容`（新增）+ `RenameSyncTests`（加了 `MoveCount` 断言） |
| 改名 + 改内容 → 退回 Copy + DeletePermanent | `RenameMoveTests.改名同时改了内容_不搬移_退回复制加永久删`（新增） |
| 目标端新路径已存在 → 不产生 Move | `ExecutorMoveTests.目标端新路径已存在_不搬_旧路径原样保留` |
| MoveAsync 返回失败 → 回退（含审计），结果仍成功 | `ExecutorMoveTests.搬移失败_回退成复制加永久删_审计先行_结果与今天的行为一致` |
| 跨卷（PermanentIo / UnsupportedCapability / AccessDenied） | `ExecutorMoveTests.搬移失败且错误分类是硬失败_照样回退成复制加永久删`（Theory 3 项） |
| 计划改写后顺序不变 | `RenameMoveRewriterTests.改写后仍然严格按路径递增` |
| 目录改名 → 每个文件一次 Move、不重传 | `RenameSyncTests.挪动整个文件夹_对端不留副本`（加了 `MoveCount = 3` 断言） |
| 崩在 Move 之后、Base 之前 → 恢复收敛 | `RecoveryMoveTests`（5 项） |
| `RenameCleanup` 与用户 `DeleteMode.Permanent` 区分 | `RenameMoveRewriterTests.用户配置的永久删除不参与配对_计划原样保留` |
| 计划格式 v3（v2 被拒） | `PlanStoreTests.Reader_RejectsUnsupportedOlderAndFuturePlanVersions`（用 `CurrentVersion - 1`） |
| 现有 11 条 `RenameSyncTests` 仍绿 | ✓ |

### 134.2 ★「不重传内容」最硬的证据：**文件身份不变**

`RenameMoveTests` 里断言：改名后对端新路径的**文件身份**（卷序列号 + 文件索引）
与改名前旧路径的**完全相同**。复制出来的新文件必然是新身份 ——
身份不变 = 对端确实是**原地改名**，没有把内容重新传一遍。

### 134.3 ★★ 随机模型撞出一个真缺陷：恢复判据会把同步**永久卡死**

40 种子复跑（`FILESYNC_MODEL_SEEDS=1..40`）在**种子 5** 上红了：

```
RecoveryBlockedException: 启动恢复未收敛（journal 损坏或存在需人工恢复的操作），本轮同步已停止。
```

**A/B 证明是本轮引入的**：在改动前的提交 `f4191db`（worktree 检出）上，种子 5 通过。

**根因**（详案 §5.6 的判定表有两条把「证据不足」判成了**人工**）：

r5 那一轮：用户改名 + 断电打断 → journal 里留下一个**未完成的 Move**。
之后几轮里：旧路径被正常删除、新路径因为用户又改了名而出现在别处 ——
此时那个未完成的 Move **已经被后续操作取代**，可它还挂在 journal 上。
恢复器一看「新路径不在、旧路径也不在」→ 详案要求判 `RecoveryRequired`（人工）→
启动恢复不收敛 → **整个任务从此不再同步**（退出码 6），用户永久被挡在门外。

**修法**：把 Move 那一行改成**与复制行同一口径**（`RecoveryDecider` 的既有规则：
「首次创建且什么都没发生 → 无事可做（重扫）」）：

| 证据 | 结论 |
|---|---|
| 新路径存在且内容 == 期望 | 已提交 → 补记提交记录 + 写 Base |
| 新路径存在但内容不是预期 | 目标被改 → 停手重扫（与复制行同口径） |
| 新路径不存在 | 没搬成（或已被后续操作取代）→ 重扫重来 |

**为什么这样是安全的**：搬移**从不销毁源端那份**（它只是把对端的旧路径改名），
新路径不在就意味着下一轮会重新判定并重新同步 —— 没有数据风险。
反过来，把「人工」当成默认答案，会让一次断电把用户的同步**永久**堵死 ——
那比「多跑一轮」严重得多。

★ **这是与详案 §5.6 表格的偏差**，已按监督者要求「记清楚 + 写进回复」处理。

### 134.4 随机模型门禁

- `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**（与改动前同口径）
- 额外跑了 `41..100`：**4 个种子红**（55 / 73 / 85 / 95）——
  **改动前后完全同频**（在 `f4191db` 上跑同样这 4 个红），
  是**既有**的模型缺陷（超出文档记的 1..40 范围），与本轮无关。
  （这 4 个种子的问题未查，属遗留项。）

### 134.5 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1872 项 = 1840 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净
- 随机模型 40 种子：全绿

### 134.6 本轮明确没做的

- **目录级 Move（阶段 2）**：只做文件级；目录挪动时每个文件各搬一次名（已验证 `MoveCount = 3`）。
- **不改 `docs/`**：`已知限制` / `使用手册` 里提到「改名会重传内容」的地方仍是旧描述，
  按约定 `docs/` 只读，等授权后再改。
- **没做 NAS 真机验收**：本轮只在真 NTFS 两端验证过；NAS 端的 `MoveAsync`
  （`File.Move` 跨卷会失败 → 回退路径）没在真 NAS 上跑过。

## 135. 改名就地搬移（Move）阶段 1 收口（2026-12-22）

### 135.1 这一轮做完了什么

待办 #42 **阶段 1（文件级）** 已落地：改名 / 挪文件 / 挪目录时，
对端从「复制一份 + 删旧的」改成「**原地改名**」。

| 步 | 内容 | 章节 |
|---|---|---|
| 1 | `RenameDetector` 反向索引 + `MergeResult.RenamedFrom` + `RenameAdjusted` 标注 | §128 |
| 2 | `SyncPlanItem` 两个字段 + `PlanFormat` 2→3 + `Planner` 标记 | §129 |
| 3 | `RenameMoveRewriter` 两遍改写 + `PlanSummary.MoveCount` + 计数调整 | §130 |
| 4 | `ExecuteMoveAsync`（复核 → 搬 → 复核）+ 引擎接线 | §131 |
| 5 | 失败回退（复制 + 审计 + 永久删） | §132 |
| 6 | `StartupRecovery` 的 Move 分支 | §133（判据在 §134 修正） |
| 7 | 测试补齐 + 随机模型撞出的真缺陷并修掉 | §134 |
| 8 | 文档 | **未做**（`docs/` 只读，待授权） |

### 135.2 四道硬门（一条都没省）

1. 改名配对成立（严格一对一）—— `RenameDetector`；
2. 旧路径判定 = 删除 + 改名清理 + 可删；
3. 新路径判定 = 新建；
4. ★ **内容同源**（两边完整指纹相等）—— 计划改写层逐对校验。

任何一条不满足 → **原样退回**今天的「复制 + 永久删」，**不得静默降级**
（计划改写失败还会把原因写进 `PlanSummary.MoveRewriteDiagnostic` 并在 CLI 里打出来）。

### 135.3 收益（真 NTFS 两端实测）

| 场景 | 之前 | 现在 |
|---|---|---|
| 改 1 个文件名 | 复制 + 永久删旧副本 | **对端原地改名**（文件身份不变 = 没重传） |
| 挪整个目录（3 个文件） | 3 次复制 + 3 次删 | **3 次改名**（`MoveCount = 3`） |
| 改名 + 改内容 | 复制 + 永久删 | 同上（内容不同源 → 不许搬） |

### 135.4 遗留项（留给下一轮）

1. **阶段 2：目录级 Move**（`Directory.Move` 整棵搬）—— 现在目录挪动是「每个文件一次改名」，
   收益已经拿到，只是没有「一次改名」的优雅。
2. **真 NAS 验收**：NAS 端 `MoveAsync` 走 `File.Move`，跨卷会失败 → 走回退路径（已实现，未在真机跑过）。
3. **`docs/` 同步**：`已知限制` / `使用手册` 里「改名会重传内容」的旧描述待授权后改。
4. **随机模型 41..100 种子**有 4 个既有失败（55/73/85/95，改动前后同频）—— 遗留项，未查。
5. **待拍板**：源端复核是否降级成「只查存在性 + 长度」（详见 §131.3 的成本分析）。

### 135.5 门禁（收口）

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1872 项 = 1840 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净
- 随机模型 `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**

## 136. 搬移的源端复核降级为元数据级（监督者拍板，2026-12-22）

### 136.1 背景：那遍全文读把本特性的收益吃掉了

按详案 §5.4 原样实现时，搬移要读**两遍**内容：源端一遍（复核）、目标端旧文件一遍（复核）。
把今天的「复制 + 永久删」拆开算一遍账（N = 一个改名文件的字节数）：

| 方案 | 读源端 | 写目标端 | 读目标端旧文件 | 合计 |
|---|---|---|---|---|
| 今天（复制 + 永久删） | N（复制要读） | **N** | N（删前校验，`ValidateTargetPreconditionAsync`） | **3N** |
| 详案原样（两边都算摘要） | **N** | 0 | N | **2N** |
| 本次（源端只查元数据） | 0 | 0 | N | **1N** |

关键那一行：**目标端旧文件那一遍 N，今天也要读**（永久删前的乐观并发校验）。
所以「保留目标端复核」相对今天**不增加任何成本**，而「砍掉源端复核」是**净省**。

- 本地 → NAS：省掉那次 **SMB 上传**；
- NAS → 本地：省掉那次 **SMB 下载**（NAS 在源端时，那一遍复核就是整个文件从 NAS 拉回来 ——
  正是本特性要消灭的动作）。

### 136.2 判据：改哪一侧，就对那一侧做内容级证明；只读的那一侧，元数据够了

| | 复核强度 | 为什么 |
|---|---|---|
| **目标端**（我们要改名的那份） | **内容级**（完整摘要） | 用户在扫描后改了旧路径上的文件时，没有这一遍就会把被改过的文件搬到新路径，下一轮的复制再盖掉 → **用户的编辑被悄悄回退**。今天的流程里这个编辑是被「删前校验」挡住的（拒绝删除 + 报错 + 用户看得见）。保留它零成本。 |
| **源端**（我们只读不动的那份） | **元数据级**（长度 + 修改时间 + 文件身份） | 源端变了的后果**可自愈**：基线记的仍是「目标端持有扫描时那份」（基线始终是对的）→ 下一轮扫描算出源端的新摘要 → 三方判定看到「源端变了、目标端没变」→ 把新内容同步过去 → 收敛。**不丢数据**。 |

### 136.3 落点

| 项 | 改动 |
|---|---|
| `SyncPlanItem` | 新增 `ExpectedSourceLastWriteTimeUtc`（扫描那一刻的源端修改时间） |
| `PlanFormat.CurrentVersion` | **3 → 4**（v3 是本特性未发布的中间版本，改它零成本；v3 计划按老规矩被拒） |
| `Planner` | 复制项带上源端修改时间（搬移项由计划改写器继承） |
| `Executor.ExecuteMoveAsync` | 第 2 步由「算完整摘要」改为「比长度 + 修改时间 + 文件身份」；不再读源端内容 |
| 目标端第 3 步 | **不变**（仍是完整摘要） |

### 136.4 残留风险（知情范围）

源端复核降级后，搬移前**不再逐字节证明**源端还是扫描时那份。
窗口 = 用户在扫描后**原地**改源文件、长度不变、修改时间也没刷新（句柄还开着 / 时间戳被还原）。
后果 = 这一轮搬了旧内容过去，**下一轮变成一次复制**（内容照样到位）。
可自愈、有界、**不丢数据**。

### 136.5 新增测试（+4）

| 测试 | 守什么 |
|---|---|
| `ExecutorMoveTests.源端长度变了_不搬` | 长度检查仍然拦得住 |
| `ExecutorMoveTests.源端修改时间变了_不搬` | 新增的修改时间检查 |
| `ExecutorMoveTests.源端文件身份变了_不搬` | 文件身份检查（与 `ValidateTargetPreconditionAsync` 同一做法：可用时额外比较） |
| `ExecutorMoveTests.源端内容变了但长度与修改时间都没变_仍然搬_基线写的是扫描时那份` | 降级后的**刻意语义**：内容变了也搬，但基线仍然正确 |
| `RenameMoveTests.源端在扫描后被改_这一轮搬的是旧内容_下一轮自动同步新内容` | ★ **端到端自愈证明**（真 NTFS）：出预览 → 改源端（长度/时间都还原）→ 执行计划 → 这一轮搬的是旧内容 → 下一轮新内容自动到位 |

### 136.6 门禁

- `dotnet build FileSync.sln`：**0 错误 0 警告**
- `dotnet test FileSync.sln`（**串行全量**）：**1876 项 = 1844 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format --verify-no-changes`：干净
- 随机模型 `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**

### 136.7 与详案的偏差汇总（改名就地搬移共 3 处）

1. **§5.4 第 5 步**：搬后不再重算摘要（只复核存在性/类型/长度）—— 内容在搬前已证明过。
2. **§5.6 恢复判定表**：「旧新都在」「都不在」两行从「人工」改成与复制行同口径（重扫）——
   否则一次断电会把同步**永久**堵死（随机模型种子 5 撞出）。
3. **§5.4 第 2 步**：源端复核从「完整摘要」降级为「元数据」—— 见 §136.1/§136.2。

---

## 137. AOT vs 普通自包含对照实验 + AOT 持续门禁进 CI（待办 #23，2026-12-23）

### 137.1 背景

`docs/v3-低内存存储与扫描架构.md` §7 写明：**Native AOT 不是默认方案**，只有在「相同功能、相同测试数据下」
对比普通自包含发布与 Native AOT 的**启动时间 / Working Set / Private Bytes / 包体积 / 兼容性 / 诊断能力**之后，
才决定是否采用。之前只做了「能不能 publish 出来」（§100 源生成 + §103 `-NativeAot` 开关），
**没有对照数据**，所以分发形态一直悬着 —— 待办 #23 的两条就是这个。

### 137.2 产出物

| 文件 | 内容 |
|---|---|
| `docs/experiments/30-AOT与自包含对照实验.md` | 对照实验报告（12 节，自带全部原始逐次数据） |
| `.github/workflows/aot-gate.yml` | AOT 持续门禁（独立 workflow，**没动 `ci.yml`**） |

### 137.3 实测数字（同机同日，`src/FileSync.Host`，Release / win-x64）

| 维度 | 普通自包含 | Native AOT | 结论 |
|---|---:|---:|---|
| 整包 zip（3 exe + docs + VERSION） | 40,373,897 B（38.51 MB） | 7,119,488 B（6.79 MB） | **AOT 小 5.67×**，省 31.72 MB |
| `version` 启动中位 | 278.26 ms | 107.75 ms | AOT 快 2.58× |
| `status` 启动中位 | 672.33 ms | 133.20 ms | AOT 快 5.05× |
| `version` 峰值 Working Set | 25.36 MB | 10.51 MB | −58.6 % |
| `status` 峰值 Working Set | 34.66 MB | 13.51 MB | −61.0 % |
| 峰值 Private Bytes | — | — | −44.7 % ~ −52.3 % |
| CLI 27 场景退出码 | — | — | **全部一致**（0/2/3/6），报错文本逐字相同 |

**一个反直觉的点（已写进报告 §6.3）**：进程刚启动时两者 Working Set 几乎相同（2.80 vs 2.78 MB），
但 AOT 的 Private Bytes 反而更高（1.13 vs 0.50 MB）—— 因为 AOT 把原生代码映像**提交成私有内存**，
而自包含还在共享 mmap 的运行时 dll 里。省内存体现在**峰值**，不是起始。

**`.pdb` 不能进包**：AOT 整包含 pdb 81.13 MB（是产物本身 17.59 MB 的 4.6 倍），自包含只有 0.86 MB。
所有 zip 数字都已排除 pdb。

### 137.4 结论：**不建议现在把 AOT 设为默认分发**

- 默认分发继续**普通自包含**：覆盖全部用户，诊断能力不受损，没有反射裁剪的长期风险；
- AOT 定位成**可选轻量通道**（6.79 MB）：不装 .NET 运行时的机器、NAS/工控侧、只要 CLI/后台服务；
- **用 CI 门禁持续防 AOT 通道腐化**（§137.5）—— 「推迟选型」不等于「AOT 腐烂」；
- 如果产品形态后来定为「只发 CLI / 后台服务、不发 GUI」，本报告数据支持**反过来把 AOT 设为默认**。

**五条复评条件**（满足几条才改判）：① GUI（Launcher / Ui）在 AOT 下真机验收通过；
② 真 NAS / SMB 在 AOT 下端到端过一次；③ 全仓反射依赖静态审计并固化成检查项；
④ `doctor` 的运行时文案按 AOT / 自包含分别输出正确（AOT 下仍报「.NET 11.0.1」，会误导用户，**本轮未修**）；
⑤ AOT 崩溃 dump 采集可用性验证通过。

### 137.5 AOT 持续门禁（`.github/workflows/aot-gate.yml`）

- 触发：`push` 到 `main` / `feat/**` / `fix/**`，`pull_request` 到 `main`，`workflow_dispatch`
  （带 `skip_aot` / `skip_selfcontained` 两个 boolean 输入，可手动跳过耗时步骤）；
- 环境：`windows-latest`，`timeout-minutes: 45`（AOT publish 要跑 ILC，慢）；
- .NET：`actions/setup-dotnet@v4` + `dotnet-version: 11.0.1xx`（对应 `global.json` 钉的 11.0.101；**不装 8.0.x**）；
- 步骤：checkout → setup-dotnet → restore → AOT publish（输出到 **runner 临时目录**，不用仓库 `artifacts/`
  —— 那是 MSBuild 的 `ArtifactsPath`）→ **冒烟** → 可选自包含 publish + 体积比较 → 上传 artifact（`if: always()`，7 天）；
- **冒烟判定**：退出码非 0 → `exit 1`；输出为空 → `exit 1`；`status --json` 的 `outcome` 不是 `ok` → `exit 1`。
  跑 `--help`、`version --json`、`doctor --json`、`task list --json`、`task add`（真建任务）、`status --task-id … --json`；
- **体积门禁**：AOT zip ≥ 自包含 zip → `exit 1`（防 AOT 通道悄悄退化）；
- **本机等价验证**：把 YAML 里的冒烟与体积比较脚本原样抽出，在 Windows PowerShell 5.1 下对着本机 AOT 产物跑通
  （冒烟 6 条全 exit 0，`outcome` = `ok`；体积脚本复算出 `aot_zip_bytes=3887431` / `selfcontained_zip_bytes=39505646`，
  与报告 §4.2 完全一致）。YAML 用 `yaml` 解析器校验过语法。

### 137.6 如实记「未做」的 11 项（报告 §11）

真 NAS/SMB、GUI（Launcher/Ui）启动与内存、后台 daemon 长跑、**AOT 崩溃 dump**、增量升级/回滚、
**全仓反射依赖静态审计**、Authenticode 签名、第三方依赖的 AOT 运行时行为、多机/多版本重复（n=10~20）、
「冷启动」彻底性（无 `SeDebugPrivilege`，用「占满 4 GB 再释放」近似，冷热差 < 3 %）、24 h 常驻内存曲线。

### 137.7 坑

1. **AOT 编译通过 ≠ 反射路径可用**。这是 AOT 最大的长期风险：将来任何新增的 `Type.GetType` / `Assembly.Load` /
   反射式 DI 解析都会**在运行时才炸**，自包含没有这个失败模式。CI 门禁只能守住「已覆盖的路径」，守不住「未来新增的反射」。
2. **CLI 输出重定向到文件是 GBK（代码页 936）不是 UTF-8**，对比两种产物输出时别把它误判成编码差异。
3. **`doctor` 在 AOT 下仍报「运行时: .NET 11.0.1」**（§103 坑 6 延续），本轮未修。

### 137.8 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**（99 s）
- `dotnet test FileSync.sln`（并行）：**1876 项 = 1843 通过 / 32 跳过 / 1 失败**
  —— 红的那个是 `IpcSessionHostTests.GetTaskStatus往返_返回单条任务`，**已知偶发 flake**（§123.3），
  单跑通过（3.7 s）
- `dotnet test FileSync.sln -- xUnit.ParallelizeTestCollections=false`（**串行全量**）：
  **1876 项 = 1844 通过 / 32 跳过 / 0 失败**（380 s）
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**

### 137.9 临时目录

本轮自建的 `work-aot-cmp/` 与 `work-aot-exp/`（共约 940 MB：AOT/自包含发布目录、探针、逐次测量数据、两个 zip）
**已在报告落库后删除**。仓库根其余 `work-*`（`work-flk` / `work-pe` / `work-t3` / `work-verify` /
`work-verify-move` / `work-wake-minimax`）**不是本轮建的，没动**。

## 138. 任务状态目录的三个阀改成可配（待办 #32，2026-12-23）

### 138.1 背景

§107 落了任务状态目录瘦身（只删自己生成的 `scan-<hex>.idx` / `plan-<hex>.plan` / `run-*.tmp`，
只删「不在用中」的，删了写审计），但三个阀全是**代码常量**：

| 阀 | 原值 | 位置 |
|---|---:|---|
| 状态目录总量上限 | 4 GB | `StateArtifactPruner.StatePruneOptions.DefaultMaxTotalBytes` |
| 「不在用中」年龄门槛 | 10 分钟 | `StateArtifactPruner.StatePruneOptions.MinimumAge` |
| 单次清理文件数上限 | 200 | `StateArtifactPruner.StatePruneOptions.MaxFilesPerPass` |

用户改不了，CLI / UI 没有入口，`status --json` 也看不到状态目录**现在占多少 / 上限是多少**。
待办 #32 要求按 §104 的做法做成可配（配置持久化 + CLI 选项 + UI 字段 + status 可见），
**且不得放宽安全纪律**。

### 138.2 做法：配置类型与运行时选项分层，映射只此一处

```
src/FileSync.Abstractions/State/StateDirectoryPolicy.cs   ← 用户可见、可落盘的配置（新增）
        │  MaxTotalBytes / MinimumAgeMinutes / MaxFilesPerPass
        │  默认：4 GB / 10 分钟 / 200 个（常量直接被旧常量引用，值没变）
        ▼
src/FileSync.Storage/Cleanup/StateArtifactPruner.cs
        StatePruneOptions.FromPolicy(dataRoot, policy)     ← 唯一的映射点（新增）
        ▼
src/FileSync.Engine/Sync/TaskWorkspace.cs
        BuildEngineOptions(): StatePrune = StatePruneOptions.FromPolicy(Layout.DataRoot, StateDirectory)
```

**为什么分两层**：配置类型住在 Abstractions（用户看得见、能落盘、能跨进程传），
运行时选项住在 Storage（引擎内部，还带 `Clock` 这类测试注入）。
如果不分层，两边各写一份阈值就会**分叉** —— 用户在 UI 上看的是 4 GB、引擎按 10 GB 跑，
这种 bug 要等到磁盘满了才暴露。测试 `默认策略是4GB_10分钟_200个文件` 与
`引擎侧的默认值跟配置侧一致_不出现两套口径` 专门盯这条。

**落盘链路**：`TaskDefinition.StateDirectory`（nullable = 未配置）
→ `tasks.json` → `TaskLoader` 装进 `SyncTask.StateDirectory` → `TaskWorkspace` → 引擎。

### 138.3 三个入口

**① CLI**（`task add`，值选项，单位见括号）：

```
--state-dir-max-mb <MB>            状态目录总量上限（0 = 不限）
--state-dir-min-age-minutes <分钟> 「不在用中」年龄门槛（0 = 不按年龄跳过）
--state-dir-max-files <个>         单次清理文件数上限（≥ 1）
```

- 三项都没给 → **未配置**（`configured: false`），引擎用默认值；
- 给任意一项 → 其余用默认值补齐；
- 非法值（负数 / 非数字 / 文件数 0）→ **用法错误，退出码 2**，不静默忽略（与 §104 的回收区选项同口径）。

**② UI**（配置页新增三个文本字段，**放在字段列表最后**）：状态目录上限（MB）／年龄门槛（分钟）／单轮文件数。
留空 = 未配置；非法输入在 `TryBuildConfig` 阶段就挡住并说清原因（与回收区三项同套路）。

**③ status**（新增 `stateDirectory` 段，**只加不改**既有字段）：

```json
"stateDirectory": {
  "configured": true,
  "totalBytes": 123456,        // 当前占用（null = 统计不出来，不是 0）
  "fileCount": 7,
  "maxTotalBytes": 536870912,
  "minimumAgeMinutes": 20,
  "maxFilesPerPass": 33
}
```

文本多一行：`状态目录：1.20 MB / 7 个文件（上限 512.00 MB；年龄门槛 20 分钟，单轮最多删 33 个文件）`。

### 138.4 安全纪律：**一点没放宽**

- 只删自己生成的命名（`StateArtifactPruner` 的识别逻辑一行没改）；
- 只删「不在用中」的（年龄门槛仍在判定里，默认值也没变）；
- 删了写审计（journal 记录照旧）；
- 上限调大只是「允许留更多」，**不会删得更多**；上限调小到当前占用以下时，清理器按最旧优先删自己的产物，
  删不动的东西（不是自己生成的）照样不动。

### 138.5 坑

1. **UI 字段列表的下标是契约**。新字段最初插在回收区三项之后，结果 `autoSync` 的下标从 20 挪到 23，
   `UiConfigViewTests` 直接红。已改成**新字段一律放最后**，前面的下标不动。
   （字段总数断言 `24 + 2` 改成 `27 + 2`，这是**新增字段**导致的正常更新，不是放宽断言。）
2. **`status` 现在会递归枚举状态目录**算总量。产物是每轮几份，代价可忽略；
   将来状态目录堆到十万级文件时 `status` 会变慢（届时可加缓存）。
3. **「统计不出来」≠「0」**。目录读不到（权限 / 并发删）时 `totalBytes` 给 `null` 而不是 `0` ——
   「没数出来」和「目录是空的」处置完全不同。
4. `TaskConfig`（IPC 契约）加了 `StateDirectory` 字段，属于**加字段**；
   `TaskConfigService.SameConfig` 里也补了比较，否则 UI 改完策略会被判成「没变」而不落盘。

### 138.6 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（并行）：**1895 项 = 1863 通过 / 32 跳过 / 0 失败**
  （首轮并行跑有 6 个红：2 个是上面那条下标问题（已修），另 4 个是 §123.3 那个既有偶发抖
  —— IPC / 监控 / 内存采样的时间敏感用例，单跑全过，重跑全量即绿。）
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 新增测试 `tests/FileSync.Tests/StateDirectoryPolicyTests.cs`（**19 项**）：默认值 / CLI 三项 / 只给一项补齐 /
  非法值退出码 2 / 落盘 / 配置校验 / 引擎接线 / status JSON 与文本 / UI 四条。

## 139. 审计报告保留阈值改成可配（待办 #24 ④，2026-12-23）

### 139.1 背景

审计报告（`<任务数据目录>/reports/audit-<yyyyMMddHHmmss>Z[-N].md`）的保留阈值
（**30 份 / 90 天**，两个阈值「或」关系）此前写死在 `AuditReportWriter.RetentionOptions` 的默认值里：
用户改不了、CLI 与 UI 没有入口、`status` 也看不见「现在有几份 / 上限是几份」。
一份被清理策略盯着的目录，用户既不知道自己阈值是几，也没法在磁盘吃紧时先放宽一点。

待办 #24 共四条 CLI 缺口（删除熔断放行、永久失败台账清账、回收区恢复指定文件、审计报告保留阈值可配），
本章落的是**第 ④ 条**；①–③ 随后在 §140–§142 落地，§143 做整条收口。

### 139.2 做法（与 §138 的 #32 同一套套路）

1. **配置与运行时分层**：
   - `FileSync.Abstractions/State/AuditReportRetentionPolicy.cs`（新）：可落盘的用户配置
     （`MaxReports` / `MaxAgeDays`，默认值取两个常量）；
   - `AuditReportWriter.RetentionOptions.FromPolicy(policy, nowUtc?)`：**唯一换算点**。
     清理器吃的是 `RetentionOptions`，CLI / UI 写的是 policy，两边只能有一个映射；
   - `AuditReportWriter.DefaultMaxReports/DefaultMaxAgeDays` 改成**转发**到 policy 的常量，
     两个默认值只有一个权威来源（测试 `清理器与配置类型共用同一套默认值_不出现两套口径` 守着）。
2. **落盘链路**：`TaskDefinition.AuditReportRetention`（可空 = 未配置）
   → `tasks.json` → `TaskConfig`（IPC 契约加字段）→ `SyncTask.AuditReportRetention`（非空 = 生效值）。
3. **三个入口**：
   - **CLI**：`--audit-retention-max-reports` / `--audit-retention-max-age-days`（非法值退出码 2）；
   - **UI**：配置页新增「审计报告保留份数 / 天数」两个文本字段，**放字段列表最末尾**；
   - **status**：新增 `auditReportRetention` 段
     （`configured` / `reportCount` / `maxReports` / `maxAgeDays`），文本多一行「现在几份 / 上限几份几天」。
4. **sync 真的按策略清**：`SyncCommand.PurgeAuditReportsAsync` 从
   `new RetentionOptions()` 改成 `RetentionOptions.FromPolicy(definition.AuditReportRetention)`；
   清理结果 JSON 多两个字段（`maxReports` / `maxAgeDays`），文本行把生效阈值写进去
   ——「已按保留策略（12 份 / 45 天）清理 3 份」比「已按保留策略清理 3 份」有用得多。

### 139.3 安全纪律：**一点没放宽**

- 只删**自己产出的**命名（`^audit-\d{14}Z(-\d{1,4})?\.md$`）—— 阈值再小也不会碰用户手工放进来的文件；
  测试 `阈值再小也绝不删名字对不上的文件` 守着这条；
- **先落 journal 审计记录再删**（`AuditReportPurged`），记录写不出去就不删；
- 配置只决定「删多少」，不决定「删什么」。

### 139.4 坑

1. **`0` 在这里是「全删」，不是「不限」**。回收区字节上限的 `0` 是「不限」，
   审计报告份数 `0` 却是「一份都不留」、天数 `0` 是「刚写的也算过期」——
   所以 CLI / UI / 配置校验**一律要求 ≥ 1**，不接受 0（不是笔误随手放行）。
2. **age 阀优先于 count 阀**：`SelectExpired` 先按年龄挑，余下的才按份数挑。
   写测试时把 `MaxAgeDays` 设成 1 天会让三份报告全部按 `age` 进候选，测不到 `count` 那条分支
   —— 第一版测试就是这么红的（`Expected: 2, Actual: 3`），改成 `MaxAgeDays = 10000` 才单测到份数阀。
3. **`status` 只数对得上名字的报告**。用户手工放进 `reports/` 的说明文件既不是证据也不该占「30 份」名额，
   数进来会让上限看起来悄悄失效。
4. **`reportCount` 的 `null` ≠ `0`**：目录读不到是 `null`，目录不存在/空是 `0`（同 §138 的坑 3）。
5. UI 字段总数断言（`UiConfigViewTests`）又一次跟着改（`27 + 2` → `29 + 2`）——
   这是**新增字段**的正常更新，不是放宽断言。

### 139.5 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（并行全量，连跑 3 轮）：**1920 项 = 1888 通过 / 32 跳过 / 0 失败**
  （前几轮各红 1–3 个既有偶发：`IpcSessionHostTests.ListTasks_Limit超上限`、
  `HostCliMonitorTests.变化提示会触发一轮同步`、`AtomicFileReplaceTests.目标一直被占用`、
  `MemoryAcceptanceToolTests.采样器_单点样本`、`AutoSyncIpcTests` —— 全是时间敏感用例，
  单跑全绿、重跑全量即绿，属 §123.3 / 待办 #33 已登记的既有 flake，与本次改动无关。）
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 新增测试 `tests/FileSync.Tests/AuditReportRetentionPolicyTests.cs`（**25 项**）：
  默认值与「只有一套口径」/ 映射 / CLI 两阈值 + 只给一项补齐 + 5 种非法值 / 落盘往返 /
  配置校验（0 与负）/ status JSON 与文本 + 只数自己的报告 / 安全纪律 / UI 四条。
- `UiConfigViewTests.打开已有配置_显示全部字段与排除规则` 字段数断言同步为 `29 + 2`。

### 139.6 待办 #24 收口状态

本章只落第 ④ 条（审计报告保留阈值可配）；①–③ 见 §140–§142，整条收口状态见 §143。
`docs/已知限制.md` §1.2–1.4 与 §4.1 里的「没有 CLI 入口 / 阈值不可配置」在四条都落地后过时了
—— 但 `docs/` 是只读的，留待文档同步那一刀统一改。

## 140. 删除熔断的 CLI 放行入口（待办 #24 ①）

### 140.1 背景

`ExecutionOptions.DeleteFuseConfirmed`（引擎侧）本来就有，执行器也认它 —— 但**没有任何 CLI 入口能把它置 true**。
后果：一旦熔断触发（单轮删除数超过「比例阈值 / 绝对数阈值」），用户只能去改配置降低阈值，
或者手工搬文件，而**正路（「我看过了，放行」）不存在**。`docs/已知限制.md` §1.2 记的就是这条。

熔断本身的判定在 `src/FileSync.Engine/Plan/Executor.cs` 的 `CheckDeleteFuse(PlanScale)`（本章不碰它），
**本章完全不碰判定逻辑** —— 只补一个「用户显式点头」的通道。

### 140.2 做法（三层）

1. **CLI 开关**：`sync --run --i-confirm-delete-fuse`。名字故意长、故意难打：
   这是跳过安全闸的开关，不该被顺手敲出来。
2. **拒绝在预览下使用**：`--preview --i-confirm-delete-fuse` → 退出码 2，文案指路
   「请先 `sync --preview` 核对删除清单，再 `sync --run --i-confirm-delete-fuse`」。
   理由：这个开关唯一正当的用法是「看过清单之后点头」；预览本身不删任何东西，带着它没有意义，
   而**允许**它存在会让「我加了开关为什么还拒绝」变成一种沉默的误导。
3. **结果必须大声说**：`ExecutionSummary.DeleteFuseConfirmed` 由执行器填入（**读执行结果，不是读命令行**——
   预览轮没有执行结果，不该报「已放行」）。CLI 文本输出多一行警告，JSON 的 `execution` 段多一个字段，
   审计报告 `reports/audit-<UTC>.md` 的守卫表多一行「删除熔断已放行 | 是（命令行 --i-confirm-delete-fuse）」。

只跳过熔断 —— 两侧可用性保护、扫描完整性保护、canonical 路径保护**全都不受影响**，警告文案里写明了。

### 140.3 安全纪律

- 放行**不写进任务定义**：它是一次性的命令行动作，不是任务的长期属性。
  （写进定义就等于「这个任务以后都可以删很多」，那不是用户点一次头的意思。）
- 放行**一定留痕**：文本输出 + JSON + 审计报告三处都有。过几天回头查「那批文件是谁删的」时，
  这是唯一线索。
- 默认值恒为 `false`，缺省路径上没有任何代码把它置 true。

### 140.4 门禁

见 §142.5（三项一起跑）。

---

## 141. 永久失败台账的 CLI 清账（待办 #24 ②）

### 141.1 背景

同一路径连续永久失败 3 次后，引擎把它降级成「需人工处理」并**不再进计划**
（`PermanentFailureLedger`，WORKLOG §21.3）。降级是保护，但之前用户**没有任何人话途径解掉它**：
只能手工编辑或删掉 `failures.json`（`docs/恢复手册.md` §7 那句「人工清账 = 删条目/整文件」就是这么写的）。
手工编辑 JSON 既容易写坏，也**不会进审计**。

### 141.2 做法

新增 `failures list` / `failures clear`（`src/FileSync.Host/Commands/FailureLedgerCommand.cs`）：

- **`list`**：读 `<任务数据目录>/failures.json`（与引擎同一个落点），输出每条的键 / 连续次数 /
  首末失败时间 / 最近错误种类与消息 / **是否已降级**。JSON 里按 key `Ordinal` 排序 —— 脚本按位置读不抖。
- **`clear --key <键>` / `clear --all`**：逐条 `PermanentFailureLedger.ClearAndSave`（引擎现成 API，不另写落盘）。
  必须且只能给一个，否则退出码 2。
- **清账要说清「清没了什么」**：返回被清掉的键与计数，否则用户分不清「清了 0 条（键对不上）」
  和「清了 1 条（已恢复）」。`--key` 对不上时额外补一行解释键的形状（`a|CopyToB|foo/bar.txt`）。
- **绝不顺带同步**：只改台账，不跑 sync、不碰基线、不碰用户文件。输出末尾提醒用户自己
  `sync --preview` 确认那条路径好了。

### 141.3 坑：台账坏了不能装作没事

`PermanentFailureLedger.Load` 读不出来时**故意**静默降级成空台账（引擎侧正确的取舍：宁可多试几次）。
但清账场景下这个取舍会害人：「清账成功、清了 0 条」被读成「本来就没有」，实际是文件早就坏了。

修法：引擎侧新增 `PermanentFailureLedger.IsDamaged(string path, out bool exists)`，
直接按源生成上下文反序列化一次并校验 `Version`，坏了解析/版本不对/无权限 → `true`。
**格式知识留在引擎侧** —— `EngineIndentedJsonContext` / `PermanentFailureLedgerFile` 都是 internal，
不该为了一个 CLI 把它们挖给 Host 用。CLI 只是转发一句。

（第一版把这段判断写在 Host 里，试图 `using FileSync.Engine.Json.EngineIndentedJsonContext`，
编译直接红 —— 这个错误恰好证明了边界是对的。）

### 141.4 门禁

见 §142.5。

---

## 142. 回收区的 CLI 还原（待办 #24 ③）

### 142.1 背景

`RecycleCenterService`（查看 / 定位 / 还原）早就写完了，但**只有 IPC 界面能用**；
UI 精简（§74）把回收区界面移除之后，命令行用户还原一个文件**没有任何正路** ——
`docs/恢复手册.md` §8 写着「没有一键还原命令」。手工搬回来最容易犯的错是**覆盖同名文件**。

### 142.2 做法

新增 `recycle list` / `recycle restore`（`src/FileSync.Host/Commands/RecycleCommand.cs`）：

- **搬移逻辑一个字都没重写**：全部转给 `RecycleCenterService.RestoreAsync`（它下面用引擎恢复器同一段
  端点原语 `RecycleArea.MoveOutAsync`）。于是「绝不覆盖」「拒绝都发生在移动之前」这些纪律自动继承。
- **`--to` 必须显式给**：回收区布局只存 basename，原相对路径已经丢了（`RecyclePath` 的已知限制）。
  列表里给出 `suggestedTarget`，但那只是**推定值**，文案里明说「用之前请核对」。
  默默还原到「root 下同名位置」很可能不是用户想要的地方 —— 放错地方比不还原更糟。
- **`--side` 必须显式给**：A/B 各有自己的回收区，蒙一个就可能搬到另一侧去。
- **被拒绝 = 退出码 5（需人工处理）**，不是 4（同步失败）：没有同步发生，只有一次被拒的搬移。
  用户脚本可以据此区分「操作没成（要改参数）」和「同步跑坏了（要看日志）」。
- **列表分页参数非法一律 2**：非法值当「没给」会让脚本默默拿到第 1 页然后以为「就这么几条」。

### 142.3 与 `RecycleCenterService` 的重叠口径

`RecycleCenterService` 自己的 `ListAsync` 已有 `MaxScanEntries = 200_000` 的翻页深度上限；
CLI 的 `--limit` 上限用 `PagedTaskQuery.MaxLimit`（100），与 IPC 分页**同一个常量**，不另定一套。

### 142.4 三个命令共同的骨架

`journals` / `failures` / `recycle` 三个新命令都走同一套：
`CommandSpec` → `CliOptions.Parse` → `TaskLoader.TryLoad`（任务不存在给退出码 3，不是 2）
→ 干活 → `CommandOutput.Succeed/Fail`（JSON 走信封 `result` 段，文本走 `lines`）。
不新增任何「命令自己解析全局选项」的分支。

### 142.5 门禁（§140–§142 一起）

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（并行全量）：**1934 项 = 1902 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 新增测试 `tests/FileSync.Tests/HostCliGapTests.cs`（**14 项**）：
  ① 预览下拒绝放行 + 默认 `deleteFuseConfirmed` 为 false；
  ② `failures` 无子命令 / 未知子命令 / 任务不存在 / 空台账 / 必须二选一 / 键对不上清 0 条；
  ③ `recycle` 无子命令 / 缺 side·to·path / 目标已存在绝不覆盖（原文件内容逐字节不变）/ 绝对路径被拒 /
  分页参数非法 / 空回收区摘要不为空。

### 142.6 待办 #24 收口

| 条 | 内容 | 状态 |
|---|---|---|
| ① | 删除熔断放行 CLI（`sync --run --i-confirm-delete-fuse`） | ✅ §140 |
| ② | 永久失败台账 CLI 清账（`failures list/clear`） | ✅ §141 |
| ③ | 回收区恢复指定文件 CLI（`recycle list/restore`） | ✅ §142 |
| ④ | 审计报告保留阈值可配 | ✅ §139 |

`docs/已知限制.md` §1.2–1.4 与 §4.1 里「没有 CLI 入口 / 阈值不可配置」的描述已过时；
`docs/恢复手册.md` §7/§8 的「没有一键还原命令」同样过时。`docs/` 只读，留待文档同步那一刀统一改。

---

## 143. 改名就地搬移（Move）阶段 2：目录整棵搬（待办 #42，2026-12-23）

### 143.1 背景

阶段 1（§128–§136）把「改名 / 挪文件」变成对端一次原地改名，但**目录改名 / 挪目录**仍按文件级处理：
一棵 10 万文件的目录改名 → 10 万个文件级 Move（每个「复核 + 改名 + 复核」3 次远端往返 ≈ 30 万次）。
阶段 2 把这些文件级成员再收成一个**目录整棵搬**计划项：一次系统调用 `MoveDirectoryAsync`（`Directory.Move`）。

详案：`docs/experiments/29-改名就地搬移详案.md`（§5.7 阶段 2 原标「本方案不做」，本轮补做）。

### 143.2 做法（按层）

| 层 | 改动 |
|---|---|
| 端点接口 | `IFileSystemEndpoint.MoveDirectoryAsync(source, target, ct)`：**没有 replaceExisting**，目标已存在一律失败；源必须是目录；不跨卷（跨卷直接失败，不递归复制） |
| 平台实现 | `WindowsFileSystemEndpoint.MoveDirectoryAsync`：源/目标预检 + `Directory.Move` + 异常翻译 |
| 判定层 | `RenameDetector` 记 `_renamedDirectoriesOnA/B`（`TryPairDirectories` 按目录签名配走的根）；`TryGetRenamedFrom` / `TryGetRenamedTo` 新增 `kind` / `isDirectory` 输出（`IsInDirectoryPairing`：自身或任一祖先是目录配对根） |
| 合并结果 | `MergeResult.RenamedFromKind`（`EntryKind`，默认 `File`）；`SyncEngine` 填充 |
| 计划模型 | `SyncPlanItem.MoveSourceIsDirectory`（只有 Move 有意义）；`PlanSummary.DirectoryMoveCount`；`PlanFormat` **4 → 5**（多 1 字节标记，非 0/1 拒绝） |
| 规划层 | `Planner`：`Copy` 项带 `MoveSourceIsDirectory = action == Copy && decision.Result.RenamedFromKind == EntryKind.Directory` |
| 改写层 | `RenameMoveRewriter` 目录组门（见 143.3）；成员合成 1 条目录 Move（组代表那条复制项当模板）；**吸收目录脚手架**（新根及子目录的 `CreateDirectory`、旧根及子目录的 `DeleteDirectory` / `DeleteDirectoryPermanent`）；目录项**追加在计划末尾**（不破坏路径前序序） |
| 执行层 | `Executor.ExecuteDirectoryMoveAsync`：落 Prepared（带粒度）→ 源端新根是目录 → 目标端新根不存在 → 目标端旧根是目录 → `MoveDirectoryAsync` → 搬后新根在（目录）旧根不在；**失败不降级逐文件**（交下一轮重扫） |
| 恢复层 | `OperationJournalPayload` / `RecoveryOperationPayload` / `PendingOperation` 带 `MoveSourceIsDirectory`（只进不退）；`StartupRecovery.DecideDirectoryMove`：新根在（目录）+ 旧根不在 → 补记提交 + 写目录 Baseline + 旧根目录墓碑；新根在但旧根也在 → 人工（`TargetChanged`，SMB 目录改名有先建后删窗口）；新根不在 → 重扫；新根是同名文件 → 人工 |
| 报告 / CLI | `AuditReportWriter` 增「其中整棵目录搬移」行；`SyncCommand` JSON 增 `directoryMoveCount` + 文本说明；`SyncEngine.RewriteForMovesAsync` 扣 `ItemCount` / `PermanentDeleteCount` / `DirectoryDeleteCount`（新增 3 个 rewrite 计数） |

### 143.3 目录组门（在文件级四道门之上再加，缺一整组放弃退回文件级）

1. 组成员必须来自**目录配对**（`MoveSourceIsDirectory` 为真）；
2. 成员在新旧路径上「根以下逐段一致」（否则是子项自己挪了位置，不是整棵目录改名）；
3. 组里**没有一个成员被拒**（指纹对不上 / 方向不同 / 被两条认领）——被拒的复制项按根**毒化**整组；
   另外：旧根下若有别的不在本组的文件级搬移对，同样整组放弃；
4. 两个不同旧根推算出同一个新根 → 计划不自洽，两边全部放弃（不是先到先得）。

### 143.4 调试中修掉的 5 个真问题

1. `RenameMoveRewriter.CoalescedMemberCount` 把目录 Move 项也算进「被吃掉成员数」→ 计数错；
2. 被拒成员没有毒化同根的组 → 可能把「部分成员不可搬」的目录仍收成整棵搬；
3. `RenameDetector.IsInDirectoryPairing` 只看自身、不看祖先 → `ExpandChildren` 补出来的子项认不出是目录配对；
4. 目录组改写后，新根下的 `CreateDirectory` 与旧根下的 `DeleteDirectoryPermanent` **没有吸收** →
   E2E 里目标端新根被先建出来（目录 Move 拒绝覆盖）、旧根删不掉；`SyncEngine` 相应扣
   `ItemCount` / `PermanentDeleteCount` / `DirectoryDeleteCount`；
5. `DirectoryMoveEndToEndTests` / `DirectoryMoveTests` 里阶段 1 遗留的冲突断言已对齐阶段 2 语义。

### 143.5 新增测试（+14）

- `tests/FileSync.Tests/DirectoryMoveTests.cs`（12 项）：改写层 5（整棵收成目录 Move / 成员内容不同源整组退回 /
  子项挪位不收成目录项 / 文件级修改名不带目录标记 / 中性成员顺序）+ 执行层 3（一次系统调用 + 基线 /
  失败不回退 / 目标新根已存在不搬）+ 恢复层 4（搬成补记 / 新旧都在→人工 / 新根不在→重扫 / 新根是同名文件→人工）。
- `tests/FileSync.Tests/DirectoryMoveEndToEndTests.cs`（2 项，真 NTFS 两端 + 真实引擎全链路）：
  ① 整棵目录改名 → 对端一次整棵搬、文件身份不变、回收区为空、下一轮收敛（`MoveCount=1, DirectoryMoveCount=1`）；
  ② 目录里一个成员「改名 + 改内容」→ `DirectoryMoveCount=0`、退回文件级但结果正确、下一轮收敛。
- 适配器：`FakeEndpoint` 实现 `MoveDirectoryAsync`（并记调用次数 / 目录存在性），`DelegatingEndpoint` 等测试端点补齐。

### 143.6 偏差 / 未做

- 详案未写的三处本轮补齐：目录脚手架吸收、目录组毒化与祖先判定、计划末尾追加目录项。
- **未做**：真 NAS 验收（SMB 目录改名中间态只在恢复判据里按「新旧都在→人工」处理，未在真机跑过）；
  `docs/已知限制.md` / `docs/使用手册.md` 里「目录改名逐文件搬」的旧描述待同步（`docs/` 只读）。
- 恢复粒度：`StartupRecovery` 目录分支只看「在不在」，不做内容级核对（目录无内容摘要）。

### 143.7 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（并行全量）：**1948 项 = 1916 通过 / 32 SMB 跳过 / 0 失败**
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 随机模型 `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**

---

## 144. 待办 #42 真 NAS 验收 + 阶段 2 计数修正（2026-12-23）

### 144.1 背景

用户提供真 NAS `\192.168.1.101\filesync` 可用，要求做真机试验；**权限撤销暂时不做**。§143 阶段 2
（目录整棵搬）此前只在本机 NTFS 验证，SMB 上目录改名的先建后删中间态未在真机跑过。

### 144.2 新增真 NAS 验收测试

`tests/FileSync.Tests/SmbDirectoryMoveAcceptanceTests.cs`（3 个 `[SmbFact]`，`Trait Category=IntegrationTests`）：

1. `真NAS_整棵目录改名_对端一次整棵搬_文件ID不变_回收区为空_下一轮收敛`：本地 `photos → pics`，
   `moveCount=1 / directoryMoveCount=1 / copyCount=0 / itemCount=1`，远端内容一致、旧路径不在、
   远端文件身份 `GetFileIdentityAsync` 前后相等、回收区 0、第二轮全 0；
2. `真NAS_目录成员内容不同源_不整棵搬_退回文件级但结果正确`：改名 + 改内容 → `directoryMoveCount=0, moveCount=1`，
   内容正确、回收区 0、下一轮收敛；
3. `真NAS_目录搬移目标已存在_拒绝不覆盖_源是文件或不存在_失败`：`WindowsFileSystemEndpoint.MoveDirectoryAsync`
   三种失败路径。

### 144.3 真 NAS 暴露并修掉的计数 bug

真 NAS 测试 1 首跑 `copyCount=3`（期望 0）、`itemCount=3`（期望 1）：
- `RenameMoveRewriter`：目录整棵搬吃掉的成员 Copy 项（C 个）没从 `CopyCount` 扣 —— 原
  `ConvertedCopyCount = ByNewPath.Count - CoalescedMemberCount`；改为
  `ConvertedCopyCount = ByNewPath.Count`（所有进了搬移对的新路径都从 Copy 里消失），
  并新增 `CoalescedCopyCount = CoalescedMemberCount` 暴露「被并进目录项的成员数」。
- `SyncEngine.RewriteForMovesAsync`：`ItemCount` 要再扣 `CoalescedCopyCount`、加上新生成的
  `DirectoryMoveCount` 个目录项。
- NTFS 旧 E2E 没断言首轮 `copyCount/itemCount`，因此之前没抓到（计数 bug 两端都存在）。

断言补齐：`DirectoryMoveEndToEndTests` 首测加 `CopyCount=0` + `ItemCount=1`、第二测加 `CopyCount=1`；
`DirectoryMoveTests` 首测加 `ConvertedCopyCount=2`、`CoalescedCopyCount=2`。

### 144.4 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（无 NAS，并行全量）：**1951 项 = 1916 通过 / 35 SMB 跳过 / 0 失败**
  （并行负载下偶发 1–3 个时间敏感用例红 —— `IpcSessionHostTests.ListTasks_应答恰好一行`、
  `AutoSyncIpcTests.删除任务后_循环停掉不留孤儿`、`HostCliMonitorTests.变化提示会触发一轮同步` ——
  均为 WORKLOG 既有 flake，单跑 25/25 全绿，未改断言）
- `FILESYNC_PROBE_SMB_ROOT=\192.168.1.101\filesync dotnet test FileSync.sln`（真 NAS 全量）：
  **1951 项 = 1949 通过 / 1 跳过 / 0 失败**；唯一跳过 = `NasAcceptanceMatrixTests.权限被撤销_报明确诊断_两端文件都保住`
  （用户说权限撤销暂时不做）；32 项 SMB 用例 + 新增 3 项全部真跑通过
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 随机模型 `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**

> 坑：Git Bash 传 UNC 环境变量时转义层会吃掉一层反斜杠，命令里要写成 4 个反斜杠
> `'\\192.168.1.101\filesync'` 才能让进程收到 `\192.168.1.101\filesync`（收到单反斜杠会导致
> 17 个 SMB 用例误红）。

### 144.5 未做

- 权限撤销真 NAS 验收（用户决定暂时不做；用例保留为跳过）；
- `docs/已知限制.md` / `docs/使用手册.md` 里「改名仍重传 / 目录改名逐文件搬」的旧描述同步（`docs/` 只读）。

## 145. UI 只读提示：列出「可访问但不可写」的文件（2026-12-23）

### 145.1 背景

用户要求：**只读（无写权限）情况下要在 UI 上提示，哪个文件能访问、但没有写入权限**。
此前同步失败只在文件对/操作条上给一行错误文本（`Describe(ex)` 的 endpoint 诊断或计划过期提示），
执行阶段某个文件因 `AccessDenied` 失败时也只有计数，看不到是哪个文件、为什么。

### 145.2 做法（三层，UI 不碰文件系统）

1. **协议**（`src/FileSync.Abstractions/Ipc/IpcRunContracts.cs`）：新增 `ReadOnlyFileEntry { Path, Reason }`
   与 `ReadOnlyAccessReport { Side, Root, RootReadable, RootWritable, Files, Truncated }`，
   `RunProgress` 加 `ReadOnlyAccess: IReadOnlyList<ReadOnlyAccessReport>?`（默认 null，`record` 位置参数带默认值）。
2. **执行层**（`src/FileSync.Engine/Plan/Executor.cs`）：`ExecutionSummary` 新增 `DeniedFiles`
   （`DeniedFileFailure { Path, Side }`），执行失败项中 `ErrorKind == AccessDenied` 的路径按侧别收集
   （`PermanentFailureLedger.SideOf(item.Direction)`），上限沿用 `MaxReportedFailures`。
3. **宿主预览/执行**（`src/FileSync.Host/Ipc/SyncRunManager.cs`）：执行完后若 `DeniedFiles.Count > 0`，
   用 `ReadOnlyEndpointInspector.Inspect(root, side)` 生成报告（在端点枚举 ≤ 上限、每个文件实际试读试写：
   - 只读属性 → "只读属性"；- 枚举/读取被拒 → "不可读取（权限不足）"；- 写被拒(ACL/共享) → "无写入权限（ACL / 共享权限）"），
   并与 denied 路径合并补漏（`BuildDeniedReports`），写入 `RunRecord.ReadOnlyAccess`，随 `RunProgress` 返回。
   端点根本不可写/不可枚举（例如预览时 `EndpointFactory.Create` 就失败）时，`CompletePreview`/`Fail` 前
   也调用 `ReadOnlyEndpointInspector.Inspect`（`CliContext` 中 `DescribeFailure` 已带与 UI 同源的错误文本）
   填入 `ReadOnlyAccess`，于是**预览阶段因权限失败**也能在 UI 展示哪个文件不可写。
4. **UI**（`src/FileSync.Ui/`）：
   - 新增纯状态 `UiReadOnlyNotice`（`UiReadOnlyNotice.cs`）：`Open(reports, intro)`、`Title`、
     `Lines`（带 `Emphasis`）、`ScrollBy(step, visible)`、`Close`、`Active`、`Summarize(reports)`（操作条一行摘要）。
   - 新增绘制 `Win32Window.ReadOnlyNotice.cs`：模态浮层，标题 + 引导语 + 侧别/根目录标题行（加粗强调）+
     每行「路径 — 原因」，禁用项高亮分隔；键盘 ↑↓/PgUp/PgDn/Home/End 滚动、Esc/Enter 关闭；
     滚轮也滚动浮层（`OnMouseWheel` 在模态 guard 前处理）。另在 `UiCommands/UiOverlays` 加了
     `ReadOnlyNoticeArea` / `ReadOnlyNoticeButton` 布局（与帮助浮层同风格）。
   - 接线：`Win32Window.SyncNow.cs`（`ApplySyncNowFailure` / `ApplySyncNowSuccess`：先 `ShowReadOnlyNoticeIfAny`，
     再把 `Summarize` 拼进 `_syncNowResult`）与 `Win32Window.FilePair.cs`（`ApplyFilePreviewFailure` 传 snapshot）。
     执行完成后成功结果只要 `ReadOnlyAccess` 非空（部分项权限失败）也会弹出。
5. **平台检查器**（`src/FileSync.Platform.Windows/Endpoints/ReadOnlyEndpointInspector.cs`）：
   `Inspect(root, side)` 只依赖 `System.IO`：根可读（枚举）、根可写（试建临时文件即删）、
   递归最多 256 条列不可写文件（只读属性 / 写拒绝 / 不可读），返回结构化报告。

### 145.3 测试（新增 13 项，`tests/FileSync.Tests/ReadOnlyNoticeTests.cs`）

- Platform：只读属性文件被列出；`icacls /deny` 拒绝写入的文件被列"无写入权限"；根目录递归列出。
- Host：只读根预览失败 → `ReadOnlyAccess` 带 side="b"；执行写入被拒目录失败 → `Completed` + `FailedCount≥1` +
  `ReadOnlyAccess` 含 `sub/new.txt`；非权限失败（指纹过期）无 `ReadOnlyAccess`；`RunProgress` JSON 往返。
- UI：`UiReadOnlyNotice` 打开/滚动/关闭/摘要/空报告不打开/不可写根提示/浮层区域与按钮。

坑（ACL 测试）：`icacls /deny user:(W)` 在本机会连 SYNCHRONIZE 一起拒 → 目录枚举与读文件都
UnauthorizedAccess（不是「可访问但不可写」）。用 `/deny "user:(WD,AD)"` 才得到「可读可枚举但不可写」。

### 145.4 门禁

- `dotnet build FileSync.sln --nologo`：**12 项目 0 错误 0 警告**
- `dotnet test FileSync.sln`（无 NAS，并行全量）：**1964 项 = 1929 通过 / 35 SMB 跳过 / 0 失败**
  （并行负载下仍有 WORKLOG 既有时间敏感 flake：本轮曾见 `HostCliMonitorTests.变化提示会触发一轮同步`、
  `IpcSessionHostTests.ListTasks_应答恰好一行` 单跑/重跑绿，未改断言）
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**
- 随机模型 `FILESYNC_MODEL_SEEDS=1..40`：**40/40 全绿**

### 145.5 未做 / 待观察

- 真机 NAS 上只读共享（权限撤销）场景的只读提示端到端未实跑（无只读共享，用户暂不做）；
- UI 端到端（Win32 窗口真实绘制）无自动截图验证，仅纯状态 + 布局常量单测，需人工看一眼浮层观感。

## 146. 运行时内存占用实测（2026-12-23，纯测量 + 发现一个产品缺陷）

> 目的：回答「现在这个程序跑起来占多少内存」。报告见 `docs/experiments/31-运行时内存占用实测-2026-12-23.md`。
> 口径：WS（工作集）/ Private Bytes / 存活托管堆三个一起给；**产品判据按 WS 峰值**（§24 已签署接受 WS 口径差距）。
> 被测：`a28971a`，.NET 11 框架依赖 Release + 本轮新发的 AOT 产物；采样为进程外 100–250 ms 轮询。

### 146.1 数字

- **空闲常驻**（双击启动后 = 2 个进程：Ui + 托盘 Host `ipc serve --tray`）：
  AOT 合计 **WS 65.4 MB / Private 32.8 MB**（Ui 27.0/8.7，Host 38.4/24.1）；
  框架依赖合计 **WS 126.1 MB / Private 51.3 MB**。差值是 .NET 运行时本身，不是我们的数据结构。
- **引擎进程内**（1 万文件，框架依赖）：scan WS 61.8 / Private 30.2 / 存活堆 1.21 MB；
  sync WS 71.8 / Private 35.5 / 1.73 MB；steady WS 74.5 / Private 38.7 / 1.90 MB。
  对比 §24（2026-12-13）：WS +2~5 MB、Private 持平，**存活托管堆仍是 1.2–1.9 MB**。
- **规模点**（产品扫描器，100 302 条目 / 946 MB）：WS 峰值 **60.2 MB** / Private 31.5 MB /
  存活托管堆 **0.95 MB** / 7.8 s —— 文件数 ×10，内存**不增**（10k→100k：WS 61.8→60.2）。
  **内存与文件数解耦（有界）**，这是最硬的证据。
- **Host CLI**（AOT）：`version` 9.3 MB、`status` 7.0 MB、`sync --run`（1 万文件稳态）
  **51.3–86.6 MB**、`sync --run`（20 文件小任务）17.4 MB。
- `monitor serve` 是**两进程**（父监督 + worker）：AOT 合计 32.6 MB / 框架依赖 88.5 MB。

### 146.2 ★ 新发现：journal 累积让峰值内存随运行时长单向爬升

- 同一 1 万文件任务，`sync --run` 峰值随 **journal 体积** 变：journal 5.43 MB → WS 51.3 MB；
  10.24 MB → WS 69.7–86.6 MB；小任务（journal 0.1 MB）→ WS 17.4 MB。
- 每轮稳态同步 journal 涨 **≈1.15 MB / 1 万文件**；自动同步 15 分钟一轮 → **约 +110 MB/天**。
- `journal --compact` 后（10.24 → 5.43 MB，21 745 → 11 528 条）峰值立刻回落到 51.3 MB —— 变量确认是 journal 体积。
- 根因是**已知未做项**（§41.2 / §41.6）：全仓 7 处 `ReplayAsync(0)`，一轮同步整本读 3–5 遍；
  `JournalCompactor` **只**被 CLI `journal --compact` 调用，**没有自动阈值触发**。
- 结论：不是泄漏，是「历史没自动收敛」。常驻托盘进程做自动同步时峰值内存会越跑越高，直到有人手工压缩。

### 146.3 ★ 顺带发现的产品缺陷（未修，待拍板）

**隔离区 sidecar 被当成孤儿临时文件 → `sync --run` / `monitor serve` 在启动清理阶段崩溃**（退出码 0xE0434352）。
根因：2026-12-19 把端点级状态搬进同步 root 内的 `.filesync-trash` 后，扫描器排除了该目录
（`src/FileSync.Engine/Scan/Scanner.cs:1386`），但**清理器没排除**
（`src/FileSync.Engine/Cleanup/TemporaryFileCleaner.cs:355-368`）；
sidecar 文件名里的 operationId 68 字符 > `QuarantinePath.TryCreate` 的 64 上限 → `QuarantinePath.Create`
抛 `ArgumentException` → 清理器没兜底 → 崩。触发条件是「某个端点发生过一次隔离」，此后每次同步都崩。
建议修法：① 清理器遍历跳过 `.filesync-trash`；② 两处 operationId 长度上限对齐 + 清理器对单条异常降级为跳过并记台账。

### 146.4 门禁

- 本轮**只写文档**（`docs/experiments/31-…md` + 本节），**未改任何产品代码**。
- `dotnet build FileSync.sln`：**12 项目 0 错误 0 警告**。
- `dotnet test FileSync.sln`（**串行全量**）：**1964 项 = 1929 通过 / 35 SMB 跳过 / 0 失败**。
  并行全量跑了两次，分别红 1 项 / 4 项，**全是 `IpcSessionHostTests`**（每次红的用例都不同，
  `GetTaskStatus往返` / `ListTasks_Limit超上限` / `Shutdown_先回应答再让服务退出`）——
  即 §123.3 记录的既有并行偶发抖，本轮单跑该类 12/12 全绿、串行全量全绿，**非本轮回归**。
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**。

### 146.5 明确没做

- 未在真 NAS（SMB）上测内存；未做 24 小时常驻爬升曲线（用压缩/不压缩对比等效替代）；
- 未做 100 万文件规模点（10 万已证明有界）；未修 §146.3 的缺陷（等拍板）。

## 147. 隔离区 sidecar 崩溃缺陷修复（2026-12-24）

> 拍板依据：§146.3 发现的缺陷（用户 2026-12-24 指示修复）。修法按 §146.3 建议的两条 + 一条兜底。
> 影响面：`sync --run` / `monitor serve` / 自动同步（启动清理阶段）。修复后**端点只要发生过一次隔离就不再崩**。

### 147.1 缺陷复现（先证明再修）

在 `85e3095`（修复前）上跑一条最小复现（真实文件系统端点，stateRoot = `<root>/.filesync-trash`，
里面放一份隔离记录 sidecar），崩溃栈与现场一致：

```
System.ArgumentException : 非法隔离区路径：操作编号含非法字符：op-abc123.quarantine-meta.json (Parameter 'dateBucket')
   at FileSync.Abstractions.Endpoints.QuarantinePath.Create(...) QuarantinePath.cs:line 50
   at FileSync.Abstractions.Endpoints.QuarantinePath.ForOperation(...) QuarantinePath.cs:line 42
   at FileSync.Storage.Quarantine.QuarantineLayout.CreateEntry(...) QuarantineLayout.cs:line 47
   at FileSync.Storage.Quarantine.QuarantineArea.CreatePath(...) QuarantineArea.cs:line 79
   at FileSync.Engine.Cleanup.TemporaryFileCleaner.QuarantineAsync(...) TemporaryFileCleaner.cs:line 666
   at FileSync.Engine.Cleanup.TemporaryFileCleaner.ProcessAsync(...) TemporaryFileCleaner.cs:line 549
   at FileSync.Engine.Cleanup.TemporaryFileCleaner.CleanupAsync(...) TemporaryFileCleaner.cs:line 159
   at FileSync.Engine.Cleanup.StartupSequence.RunAsync(...) StartupSequence.cs:line 85
```

触发条件：**某个端点发生过一次隔离** → 隔离记录 sidecar 落在保留目录里 → 此后每次同步都在启动清理阶段崩。

### 147.2 修法（四层，从根因到兜底）

1. **根因 — 清理器跳过保留目录**：`TemporaryFileCleaner.WalkAsync` 遇到名为
   `.filesync-trash` 的目录直接跳过（任意层级），与扫描器 `Scanner.cs` 同口径。
   保留目录里装的是回收区旧版本与隔离记录，不是用户数据，本来就不该进清理范围。
2. **纵深 — 操作编号合法性只有一处定义**：`TemporaryFileNaming` 新增
   `MaxOperationIdLength = 64` + `IsValidOperationId()`（非空、长度 ≤ 64、只含字母/数字/`-`/`_`）；
   `QuarantinePath.TryCreate` 与 `RecyclePath.TryCreate` 都改为调用它
   （原先三处各写一套、且临时文件侧上限 ≈240、隔离区/回收区侧 64 → 不一致）；
   `TemporaryFileNaming.Create` 也按同一口径校验（建不出「临时文件能建、隔离区路径建不出」的操作编号）。
3. **识别 — 临时文件名里的后缀必须是合法操作编号**：`TemporaryFileNaming.TryParse` 解析出后缀后
   要过 `IsValidOperationId`；非法 → 判为「不是临时文件」（完全不动）。
   这条直接堵住 sidecar：`…filesync-tmp.op-xxx.quarantine-meta.json` 的后缀带 `.` → 不是合法操作编号 → 不再进候选。
   既有契约本来就是「解析不出来 → 不是本工具的临时文件，完全不动」。
4. **兜底 — 单个候选出错不带崩整轮**：`QuarantineAsync` 建隔离区路径失败（`ArgumentException`）
   与移入时抛非预期异常，都降级为「保留文件 + 记诊断」（`CleanupReason.QuarantineFailed`）；
   `CleanupAsync` 的候选循环再加一层 catch-all（`CleanupReason.ProcessingFailed`，
   新增枚举值），保证**清理器是 housekeeping，它的失败只影响一个文件，不该让同步进程退出**。

顺带确认：产品生成的操作编号是 `op-{scanEpochId:N}-{index:D8}`（44 字符，字母/数字/`-`），
从里程碑 1-4 起格式未变 → 收紧校验不会误伤历史临时文件。

### 147.3 改动清单

- `src/FileSync.Abstractions/Paths/TemporaryFileNaming.cs`：`MaxOperationIdLength`、`IsValidOperationId()`、
  `Create` 增校验、`TryParse` 增校验。
- `src/FileSync.Abstractions/Endpoints/QuarantinePath.cs`：`TryCreate` 改用 `IsValidOperationId`（删掉重复规则）。
- `src/FileSync.Abstractions/Endpoints/RecyclePath.cs`：同口径收口（回收区目录名也用操作编号，原来也是第三份重复规则）。
- `src/FileSync.Engine/Cleanup/TemporaryFileCleaner.cs`：跳过 `.filesync-trash`；
  隔离区路径非法 / 移入抛异常 → 保留 + 诊断；候选循环 catch-all。
- `src/FileSync.Engine/Cleanup/CleanupModels.cs`：新增 `CleanupReason.ProcessingFailed`。
- `tests/FileSync.Tests/FakeEndpoint.cs`：新增故障注入钩子 `QuarantineFailure`（测试侧注入，不污染生产代码）。
- 测试新增 7 项：`TemporaryFileNamingTests` 4 项（过长/非法字符的操作编号、sidecar 不是临时文件、非法后缀不认）
  + `TemporaryFileCleanupTests` 3 项（真实文件系统复现崩溃 → 不崩；保留目录不进扫描范围；单个候选出错不带走整轮）。

### 147.4 门禁

- `dotnet build FileSync.sln`：**12 项目 0 错误 0 警告**。
- `dotnet test FileSync.sln`：**1971 项 = 1936 通过 / 35 跳过 / 0 失败**（基线 1964 + 新增 7）。
- `dotnet format FileSync.sln --verify-no-changes --no-restore`：**干净**。
- **真实 CLI 端到端**（临时目录，stateRoot 默认落在 `<root>/.filesync-trash`）：
  先放一份隔离记录 sidecar，再 `task add` + `sync --run` → **退出码 0，计划 1 项，执行成功 1 / 失败 0**，
  sidecar 原样保留没被动过（与现场「端点发生过隔离后每次同步都崩」形成对照）。
- 回归确认：修复前的 `85e3095` 用同一条复现路径**确实抛 ArgumentException**（见 §147.1）。

### 147.5 明确没做

- 没动 §146.2 的 journal 累积问题（峰值内存随运行时长爬升）—— 那是另一件事，需先标定自动压缩阈值。
- 没给隔离区做「人工处理界面」（任务计划里本来就是阶段 4 的活）。
- 没改 `docs/` 下的规范文档（只读）；本节 + 代码即记录。
- 没在真 NAS（SMB）上复跑该缺陷（SMB 端点同样走这条清理路径，风险点相同但未实测）。
