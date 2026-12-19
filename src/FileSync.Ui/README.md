# FileSync.Ui（桌面界面 / Desktop UI）

**定位**：独立窗口进程（Win32 + GDI 自绘，无 WinForms / WPF / 第三方 UI 库）。
精简后只做两件事：**配置同步任务**、**查看配置的日志与完成项**。

## 功能

| 模块 | 说明 |
|---|---|
| `Program` | STA 入口、DPI 感知（`PER_MONITOR_AWARE_V2`）、`--pipe` 参数 |
| `Win32Window` | Win32 + GDI 自绘主窗口：顶部工具条（标题 + 操作按钮）、三区、底部状态行、键盘/鼠标/滚动、任务列表 / 配置详情 / 日志与完成项绘制 |
| `UiLayout` | 纯几何布局（顶部工具条 + 三区 + 底部状态行）+ `UiSelection` 虚拟滚动 + `UiKeyMap` 按键映射 |
| `UiConfigView` | 配置详情纯状态：字段展示、枚举/开关循环、文本编辑、同步目录选择、任务名自动生成、排除规则增删、构建保存请求 |
| `UiNewTaskView` / `UiNewTaskLayout` | 新建任务快速对话框（只选 A/B 两个目录 + 自动任务名）的状态与几何 |
| `UiTaskNaming` | 按两端目录自动生成任务名的纯函数 |
| `Win32FolderPicker` | 系统文件夹选择框（现代 `IFileOpenDialog` 手写 COM vtable，只允许选目录；失败回退 `SHBrowseForFolderW`） |
| `UiLogView` | 日志与完成项纯状态：日志文件选择、尾部滚动、完成项切换与滚动 |
| `UiTextInput` / `UiConfirm` | 单行文本输入 / 二次确认浮层（Y 确认，N / Esc 取消） |
| `HostBridge` | UI 唯一数据通路：命名管道行分隔 JSON，自写 4 KB 栈缓冲读行，不缓存全量清单 |
| `UiScreen` | 三个画面：`TaskList` / `ConfigDetail` / `LogView` |

不做文件对比 / 差异预览 / 冲突处理 / 恢复中心 / 回收区界面；那些能力仍在 CLI 与 Host IPC 中。

## 与 Host 的关系

只经 `HostBridge` 发请求，**不直接触碰同步数据**：

- 配置：`GetTaskConfig` / `SaveTaskConfig` / `DeleteTask`（写入由 Host 校验并回读确认）；
- 任务列表：`ListTasks`（分页）；
- 日志与完成项：`ListLogs` / `GetLogTail` / `ListCompletedItems`（只读、有界）。

## 依赖方向

```
FileSync.Ui → FileSync.Abstractions
```

`ArchitectureTests` 允许本层做 P/Invoke，但**不允许**引用 Engine / Storage，也禁止直接写文件。

## 设计文档

- `docs/experiments/19-UI精简重构方案.md`（本次精简后的画面、按键、字段与契约）
- `docs/待开发-UI完整画面.md`（被移出的预览/决策进度/冲突/恢复/回收区/独立设置页待开发规格）
- `docs/UI方案-自绘低内存.md`（历史完整 UI 方案，画面范围已被精简方案取代）

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| UI | User Interface | 用户界面 |
| Win32 | Windows 32-bit API | Windows 平台原生接口 |
| GDI | Graphics Device Interface | 图形设备接口 |
| IPC | Inter-Process Communication | 进程间通讯 |
| P/Invoke | Platform Invocation Services | 平台调用 |
