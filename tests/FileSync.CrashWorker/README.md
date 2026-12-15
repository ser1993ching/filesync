# FileSync.CrashWorker（崩溃注入工作进程）

**定位**：测试专用可执行程序。它跑真实同步，在**指定时刻**停住等父进程强杀，用来验证「崩溃/掉电之后再启动能不能正确收敛」。

## 功能

在 5 个关键时刻可以注入崩溃：

| 注入点 | 含义 |
|---|---|
| `AfterTempCreated` | 临时文件刚建好，内容还没复制 |
| `AfterCommitIntent` | 「我要提交」已写进日志，提交还没开始 |
| `AfterOldMoved` | 旧版本已移进回收区，新版本还没就位 |
| `AfterTargetCommitted` | 新版本已改名到正式路径，但「已完成」还没写进日志 |
| `CopyProgress` | 复制到指定百分比时被杀（用于验证正式目标绝不出现半成品） |

## 技术原理（通俗版）

崩溃测试最难的是**真的在那一瞬间断掉**。常见做法是让进程自己崩，但在交互式 Windows 上会弹出「已停止工作」对话框把测试卡死。

所以改成**父子配合**：工作进程跑到注入点就写一个标记文件然后停住（不退出、不刷盘），父进程轮询到标记立刻**强杀整棵进程树**。效果与真实被杀/掉电等价——不执行 `finally`、不留缓冲、没有善后机会。

杀完之后，测试再启动一次正常流程，检查：正式目标里没有半成品、日志能收尾、基线不乱推、两端最终一致。

## 用法

```bash
FileSync.CrashWorker --source <目录> --target <目录> --state <目录> \
  --journal <文件> --base <文件> --plan <文件> \
  --crash-at <注入点> --marker <标记文件> [--progress 1..100]
```

一般不用手动跑：由 `FileSync.Tests` 的 `CrashInjectionSupport` 启动。

## 说明

- `IsTestProject=false`、`IsPackable=false`：它**不是**测试项目，只参与构建，跑在独立进程里。
- 只被 `FileSync.Tests` 以 `ReferenceOutputAssembly="false"` 引用——它必须独立成进程才有意义。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| — | — | 本机无特殊缩写；`state` 指任务数据目录，`base` 指基线文件，`plan` 指计划文件 |
