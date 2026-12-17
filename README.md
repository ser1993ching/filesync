# FileSync

Windows 上的**低内存双目录双向同步工具**，支持本地盘、本地盘与 NAS（Network Attached Storage，网络附加存储）/SMB 共享目录之间的同步。

- **双向同步**：本地 → NAS、NAS → 本地均为核心能力。
- **低内存优先**：流式扫描、有界队列、固定复制缓冲、磁盘化索引、轻量自绘 UI（User Interface，用户界面）。
- **技术约束**：按产品决策使用 .NET 11（2026-12-13 由 .NET 8 迁移，见 `WORKLOG.md` §23）、纯托管 Journal + Snapshot、无 SQLite。
- **安全可靠**：三方基线、KeepBoth、首次同步只读预览、删除回收、熔断和崩溃恢复。
- **NAS 免安装**：通过 SMB（Server Message Block，服务器消息块，Windows 的文件共享协议）/UNC 访问，不要求 NAS 安装 Agent。

> 当前状态：产品与技术设计阶段；尚未开始功能编码。v3.0 文档用于指导技术验证和后续实现。

## 从这里开始

1. **[v3.0 技术架构总览](docs/v3-技术架构总览.md)**：唯一架构入口、文档优先级、模块边界、开发门禁。
2. [同步引擎与三方状态机](docs/v3-同步引擎与三方状态机.md)：Base/A/B 判定、扫描完整性、指纹、计划与基线提交。
3. [文件操作事务与崩溃恢复](docs/v3-文件操作事务与崩溃恢复.md)：Operation 状态机、临时文件、提交、恢复与故障边界。
4. [低内存存储与扫描架构](docs/v3-低内存存储与扫描架构.md)：无 SQLite Journal、Snapshot、磁盘索引、流式扫描和内存预算。
5. [NAS 与本地文件系统适配层](docs/v3-NAS与本地文件系统适配层.md)：端点能力、NTFS（New Technology File System，新技术文件系统）/SMB、路径语义和多客户端租约。
6. [测试策略与可靠性验收](docs/v3-测试策略与可靠性验收.md)：属性测试、故障注入、真实 NAS 测试和发布门禁。
7. **[术语表](docs/术语表.md)**：文档里所有缩写的全称与中文含义速查。
8. **[任务计划](docs/任务计划.md)**：阶段 1–5 剩余任务、DoD、门禁与执行顺序（接续开发从这里开工）。
9. **[各项目 README 索引](docs/项目README索引.md)**：每个项目做什么、依赖方向与术语速查。

## 产品与 UI 文档

| 文档 | 用途 |
|---|---|
| [产品定义与开发基线](docs/产品定义与开发基线-v2.md) | 产品定位、范围与用户体验约束（架构细节以 v3 为准） |
| [PRD](docs/PRD.md) | 面向用户的功能需求和验收标准 |
| [UI 方案](docs/UI方案-自绘低内存.md) | Win32（Windows 32-bit API，Windows 平台原生应用编程接口） + GDI（Graphics Device Interface，图形设备接口） 轻量 UI（历史完整画面集） |
| [UI 精简重构方案](docs/experiments/19-UI精简重构方案.md) | 精简后的 UI：只做任务配置 + 日志/完成项（取代旧画面范围） |
| [UI 完整画面待开发](docs/待开发-UI完整画面.md) | 被移出的首次预览/决策进度/冲突/恢复/回收区/独立设置页待开发规格 |
| [旧技术方案索引](docs/技术方案.md) | 历史方案迁移说明，不再作为实现依据 |
| [旧监控设计索引](docs/监控设计.md) | 监控方案迁移说明 |
| [旧 USN 与内存方案索引](docs/优化方案-USN与内存.md) | USN（Update Sequence Number，更新序列号） 与内存方案迁移说明 |
| [旧无 SQLite 方案索引](docs/变体方案-无SQLite与本地双盘.md) | 状态存储方案迁移说明 |
| [旧骨架图索引](docs/骨架图.md) | 架构图迁移说明 |

## 已确认的产品约束

- A/B 是对等端点，默认 TwoWay；NAS → 本地和本地 → NAS 都是 P0。
- NAS 通过 SMB/UNC 访问，不要求 NAS 安装 Agent。
- 低内存是核心产品要求；所有队列、缓存、并发和传输缓冲必须有上限。
- 按已确认决策使用 .NET 11（SDK 由 `global.json` 钉在 11.0.101）；不在文档升级过程中擅自改为其他目标框架。
- 默认无 SQLite，使用纯托管 Journal + Snapshot；其一致性、压实和恢复由 FileSync 自己负责。
- 首轮只读清点；默认 KeepBoth；删除先进入回收区并受熔断保护。
- FSW（FileSystemWatcher，文件系统变化监视器）、USN 和 SMB Change Notification 都是变化提示；最终一致性依赖完整性可验证的对账。

## 重要风险说明

项目原有约束是 .NET 8，而 .NET 8 已于 2026-11-10 结束 Microsoft 支持。2026-12-13 已按用户决定迁移到 **.NET 11**（`net11.0`）：换运行时后全量门禁复跑、内存对照无回归、并用「.NET 8 真实写出的状态字节」验证了 .NET 11 能读旧状态（`CrossVersionStateTests`）。
仍需注意：.NET 11 属标准支持（STS）版本，支持期短于 LTS；正式发行前的支持周期决策与自包含打包验证尚未完成（`WORKLOG.md` §23.5）。

**实现规则：** 旧文档与 v3 实现规范冲突时，以 v3 技术架构总览及其五份专题规范为准；产品行为以 PRD（Product Requirements Document，产品需求文档） 为准。任何实现变更必须同步更新测试门禁。
