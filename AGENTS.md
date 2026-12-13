# FileSync 项目约定（给在本仓库工作的 agent）

> 本文件是**项目级**指令，优先于全局偏好。新会话读它 + `WORKLOG.md` 头部即可续上。
> 排期与任务卡以 [`docs/任务计划.md`](docs/任务计划.md) 为准。

## 1. 技术基线（2026-12-13 起）

| 项 | 值 |
|---|---|
| 目标框架 | **`net11.0`**（.NET 11）。**不再是 .NET 8**，不要写回 `net8.0` |
| SDK | `global.json` 钉 **11.0.101**，`rollForward=latestFeature`，`allowPrerelease=false` |
| TFM 落点 | 单点在 `Directory.Build.props`；项目 csproj **不要**重复写 `<TargetFramework>` |
| 包版本 | 集中管理 `Directory.Packages.props`（CPM），csproj 里不写 `Version` |
| 编译策略 | `Nullable=enable`、`TreatWarningsAsErrors=true`、`AnalysisLevel=latest`、`EnableNETAnalyzers=true` |
| 运行时 | 纯托管 Journal + Snapshot；**禁止 SQLite**；GC 为 Workstation + 非并发（`FileSync.Host.csproj`） |
| UI | 自绘 Win32（`user32`/`gdi32`/`kernel32`），`UseWPF=false`、`UseWindowsForms=false` |

迁移过程、内存对照数据与「明确没做的事」见 `WORKLOG.md` §23。
**`tests/FileSync.Tests/Fixtures/net8-state/` 不要删**：它是 .NET 8 真实写出的状态字节，
由 `CrossVersionStateTests` 用来守住存储格式向后兼容；改存储格式前先让它继续绿。

## 2. 门禁（每个增量都必须过）

```bash
dotnet build FileSync.sln --nologo          # 0 错误 0 警告
dotnet test  FileSync.sln --nologo          # 全绿：489 项 = 482 通过 / 7 SMB 跳过 / 0 失败
dotnet format FileSync.sln --verify-no-changes --no-restore   # 提交前干净
```

- 7 项 SMB 测试需要 `FILESYNC_PROBE_SMB_ROOT` 才真跑，跳过**不代表** NAS 验收。
- 分层门禁 `ArchitectureTests` 必须继续通过（依赖方向不能反向）。
- 随机模型复跑：`FILESYNC_MODEL_SEEDS=$(seq -s, 1 40) dotnet test FileSync.sln --filter 'FullyQualifiedName~SyncRandomModelTests'`。
- 只改格式时用 `dotnet format whitespace --include <file>`，**不要**整仓重排。

## 3. 工作流（每个增量固定顺序）

1. 实现 → 单测 → build → test（红就不提交）。
2. 更新 `WORKLOG.md`：**追加新章节**（写清背景 / 做法 / 坑 / 门禁数字），同时同步 §1 当前状态与 §2 断点。
3. 更新 `docs/任务计划.md`：只允许改**状态勾选**，不改规范正文。
4. `git commit`：中文 conventional commit（`feat|fix|test|docs|chore(build)`），正文写门禁数字。
5. **不要 `git push`、不要开 PR**：推送由监督者统一做（GitHub 为主 + Gitee 镜像）。

## 4. 硬约束（违反即事故）

- `docs/` 下的规范文档**只读**（唯一例外：`docs/任务计划.md` 的状态框）。实验结论写 `docs/experiments/`。
- 已确认的产品决策不得改：TwoWay 对等 A/B、KeepBoth 默认、删除进回收区 + 熔断、
  仅**空目录**可回收（非空拒绝、不递归）、数据目录与同步 root 重叠必须拒绝运行（F15）、
  NAS 走 SMB/UNC 且不装 agent。
- 生产代码（`src/**`）**不加测试专用钩子**；故障注入一律在测试侧（装饰器 / 独立工作进程）。
- **禁止 `Environment.FailFast`** 做崩溃注入：交互式 Windows 会弹「已停止工作」对话框卡死实验。
  用「标记文件 + 父进程 `Process.Kill(entireProcessTree: true)`」。
- 禁止为过测试放宽断言、禁止留红测试、禁止留未提交残骸；预算/内存不达标只能记差距或优化，
  **不得改测量口径**宣称达标。
- 删除/清理文件前先确认归属（见全局 `AGENTS.md` 的删除规则）。

## 5. 并行工作规则（多 agent 时）

- 写代码的子 agent 必须 `isolation: "worktree"`，主线按依赖顺序合并；只读调研跑主线。
- 每个写者要有**互不重叠的文件所有权**，否则会互相覆盖。
- 多阶段确定性编排用 `SubagentWorkflow`；并发上限 2–4。
- 子 agent 交付前必须在自己 worktree 里跑完 build + test。

## 6. 已知坑（摘自 WORKLOG，动手前扫一眼）

1. 目录删除**不是递归**：非空目录停在计划里等人工，这是有意为之。
2. KeepBoth 冲突副本按代数命名（`…-2`、`…-3`），落点被占就递增找空位，满 64 报失败，绝不覆盖。
3. 扫描 checkpoint 同源校验是「严格早于归并边界」，不是「等于」；排序段文件必须由帧统一 Dispose。
4. `ScanIndexReader.IsVerified` 要**读完**才成立，打开即断言会假红。
5. 目录 mtime / 条目数不变不代表内容没变：靠完整指纹，不靠目录时间跳过（F09）。
6. 永久失败项连续 3 次后降级为「需人工处理」，人工清账可恢复。
7. SDK 浮动会制造「本机绿 / CI 红」的格式差异——现在已由 `global.json` 钉住，别再放开。

## 7. 常用命令

```bash
# 门禁
dotnet build FileSync.sln --nologo -v q
dotnet test  FileSync.sln --nologo -v q

# 随机模型（40 种子）
FILESYNC_MODEL_SEEDS=$(seq -s, 1 40) dotnet test FileSync.sln --filter 'FullyQualifiedName~SyncRandomModelTests'

# 100k 文件的规模实验（数据集不入库，.gitignore 的 work-*/）
dotnet run --project tools/FileSync.Experiments -c Release -- scan-memory --root work-scan-100k --files 100000 --dirs 100 --deep-depth 100 --large-files 2
```

环境：Windows + Git Bash；bash 命令按 `rtk` 习惯写（`rtk git …`、`rtk dotnet build …`），
需要原始输出时加 `RTK_DISABLED=1`。

## 8. 临时数据约定（work-*/）

- 实验测量目录一律建在仓库根的 `work-*/` 下（已被 `.gitignore` 忽略）：例如 `work-t1.12-final/`、
  `work-scan-10k/`。**只删自己这次建的 `work-*`，不碰别人的、不碰 `tests/…/Fixtures/`。**
- **`work-*/` 测量数据在任务收口时清掉**：报告落库（`docs/experiments/`）之后立即删，
  10 万文件级别的数据集 + 1 GB 大文件能占几十 GB。
  删除前先 `ls -la <path>` 确认里面确实是测量数据（见全局 `AGENTS.md` 的删除规则）。
- 报告必须**自带全部关键数字**：不能出现「结论在已删除的临时目录里」的情况。
- 临时探针程序（.NET 单文件工程之类）也放 `work-*/`，任务结束一并清掉。
