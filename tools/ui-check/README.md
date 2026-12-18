# ui-check — 精简版 UI 的真机验收脚本

> 用途：起**真实**的 `FileSync.Ui.exe` + `FileSync.Host.exe`，用键盘消息驱动走一遍
> 「任务配置」的完整流程，逐项断言并把每一步截图存下来。
>
> 背景与结论见 [`docs/experiments/20-UI真机验收-Win32互操作与排除规则.md`](../../docs/experiments/20-UI真机验收-Win32互操作与排除规则.md)。
>
> **为什么要有这个脚本**：纯状态层测试（`UiConfigView` / `UiTextInput` / `UiLayout`）
> **测不出 Win32 层的问题**。§20 里挖出的三个缺陷 —— 原生标题只显示首字母 `F`、
> 按 `A` 新增排除规则变成 `a*.tmp`、配置概要「排除规则 0 条」永远是 0 ——
> 每一个都是纯逻辑测试看不见的，只有真机能暴露。

## 用法

```bash
# 1. 先构建（脚本用的是 artifacts/bin 下的产物）
dotnet build FileSync.sln --nologo

# 2. 跑验收（Windows + Git Bash / PowerShell）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-check.ps1
```

脚本会：

- 自建一份临时数据目录（`$TempDir`，默认 `%TEMP%\filesync-ui-check`），
  起 Host（`ipc serve`）与 UI 两个**真实进程**；
- 用 `PostMessage` 发 `WM_KEYDOWN` / `WM_CHAR` 走完整流程；
- 把每一步截图存到 `$ShotDir`（默认 `$TempDir\shots`）；
- 把逐项断言写进 `$TempDir\run.log`；
- **最后一定清理自己起的进程**。

退出码 0 = 全部通过；非 0 = 失败（原因在 `run.log` 里）。

## 参数

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui-check/run-ui-check.ps1 `
    -RepoRoot 'E:\code\filesync' `
    -TempDir  'E:\tmp\filesync-ui-check' `
    -ShotDir  'E:\tmp\filesync-ui-check\shots'
```

| 参数 | 默认 | 说明 |
|---|---|---|
| `-RepoRoot` | 脚本所在目录的仓库根 | 找 `artifacts/bin` 下的可执行文件 |
| `-TempDir` | `%TEMP%\filesync-ui-check` | 临时数据目录（Host 数据根 + 同步目录） |
| `-ShotDir` | `$TempDir\shots` | 截图输出目录 |

## 覆盖的验收点

| # | 验收点 |
|---|---|
| 1 | 空配置保存**被 Host 拒绝**，且**不落盘** |
| 2 | 名称 / A 路径 / B 路径正确保存 |
| 3 | 默认方向 `TwoWay`、默认冲突策略 `KeepBoth`、默认删除模式 `Recycle` |
| 4 | 排除规则保存为 `*.tmp`（不是 `a*.tmp`） |
| 5 | Host 生成 `taskId` |
| 6 | 重开配置后并发数 `1` → `2`（不是 `12`） |
| 7 | 方向枚举循环为 `OneWayToB` |
| 8 | 新增第二条规则；`Esc` 放弃确认按 `N` 取消后仍可保存 |
| 9 | `Delete` 删除选中的排除规则并保存 |
| 10 | 删除任务：先 `N` 取消（任务仍在）→ 再 `Y` 确认（任务消失） |
| 11 | `Esc` 退出 UI，退出码 0 |

## 坑

- **跑之前先清掉遗留的 `FileSync.Ui` 进程**：窗口类名是固定的
  （`FileSyncUiWindow`），旧进程还活着会让 `FindWindow` 找到**别人**的窗口，
  表现为莫名其妙的断言失败。脚本开头已经做了这一步，但如果你手工跑过 UI，先自己清一遍：
  ```powershell
  Get-Process -Name 'FileSync.Ui' -ErrorAction SilentlyContinue | Stop-Process -Force
  ```
- **PowerShell 的 `$Host` 是只读内置变量**，别拿它当宿主进程变量（脚本里用的是 `$hostProc`）。
- **`FindWindow` 的标题参数必须显式传 `$null`**，否则 PowerShell 可能传空字符串而找不到窗口。
- **`Add-Type` 内嵌的 C# 块里不要写中文注释**：可能按 ANSI 编译失败。诊断脚本用纯 ASCII 注释。
