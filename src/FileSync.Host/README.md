# FileSync.Host（宿主与命令行 / Host & CLI）

**定位**：可执行入口。负责进程生命周期、任务仓库（任务的增删查）、命令行、控制台/JSON（JavaScript Object Notation，JavaScript 对象表示法）输出与**对外退出码契约**。

## 功能

| 命令 | 作用 |
|---|---|
| `task add / list / remove` | 任务定义（可落盘的纯数据）增删查；`add` 时校验路径、数据目录与同步目录不得重叠 |
| `sync --preview` / `sync --run` | 预览（只出计划，**零写入**）/ 真正执行 |
| `status` | 只读状态查询；**不碰端点**，NAS 掉线也能用 |
| `recover` | 启动恢复：把上次未完成的操作用日志收尾 |
| `monitor` | 变化监控：把文件变化转成「下一轮需要对账」的标记 |
| `journal` | 日志检查/压实等维护动作 |
| `doctor` / `version` / `help` | 环境自检、版本、帮助 |

全局选项：`--data-root <目录>`（任务清单与状态所在，默认 `%LOCALAPPDATA%\FileSync`）、`--json`（机器可读输出）。

## 技术原理（通俗版）

**Host 是唯一碰状态的进程**。UI（User Interface，用户界面）只能通过 IPC（Inter-Process Communication，进程间通讯）发命令给它，绝不直接改基线或文件——这样「谁改了数据」永远只有一个答案，排查不会变成猜谜。

**退出码是对外契约**：一个失败类别一个码，不合并、不复用，历史码的语义永不改变。脚本和将来的 UI 全靠它判断「能不能自动重试」，例如「执行失败（可重试）」与「需人工处理（重试没意义）」必须分开。

## 常用命令

```bash
dotnet run --project src/FileSync.Host -- task list
dotnet run --project src/FileSync.Host -- sync --preview
dotnet run --project src/FileSync.Host -- doctor
```

## 依赖方向

```
FileSync.Host → FileSync.Abstractions, FileSync.Core, FileSync.Engine, FileSync.Platform.Windows, FileSync.Storage
```

垃圾回收按产品决策配为工作站模式 + 非并发（低内存优先，见 `FileSync.Host.csproj`）。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| CLI | Command-Line Interface | 命令行界面 |
| IPC | Inter-Process Communication | 进程间通讯 |
| JSON | JavaScript Object Notation | JavaScript 对象表示法 |
| UI | User Interface | 用户界面 |
| GC | Garbage Collector | 垃圾回收器 |
| NAS | Network Attached Storage | 网络附加存储 |
