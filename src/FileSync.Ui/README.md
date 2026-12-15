# FileSync.Ui（桌面界面 / Desktop UI）

**定位**：窗口进程。自绘界面的窗口骨架层，**当前为最小可运行骨架**（一个 Win32 窗口 + 消息循环 + 错误提示框）。

## 功能

| 内容 | 说明 |
|---|---|
| `Program` | 单线程单元（STA）入口，创建窗口并进入消息循环 |
| `Win32Window` | 最小 Win32（Windows 32-bit API，Windows 平台原生接口）+ GDI（Graphics Device Interface，图形设备接口）窗口骨架：注册窗口类、`WM_PAINT` / `WM_CLOSE` / `WM_DESTROY` 处理、错误提示框 |
| 与 Host 的关系 | 只经 `IHostBridge`（IPC，Inter-Process Communication，进程间通讯）发命令，**不直接触碰同步数据** |

## 技术原理（通俗版）

界面不用 WinForms（Windows Forms，Windows 窗体库）也不用 WPF（Windows Presentation Foundation，Windows 呈现基础），而是直接调 Win32 自己画。

原因很实在：这两个框架启动即占用几十兆内存，而本项目的内存预算要求引擎与界面都保持在几十兆以内。自绘的代价是每一步都要自己写（控件、布局、重绘），所以现阶段只做骨架，界面功能在阶段 4 逐步补齐。

`ArchitectureTests` 允许本层做 P/Invoke（Platform Invocation Services，平台调用），但**不允许**引用 Engine / Storage——界面不能自己改数据。

## 依赖方向

```
FileSync.Ui → FileSync.Abstractions
```

## 状态

阶段 4（T4.2 起）才铺开界面；当前的窗口骨架用于验证「自绘 UI + 低内存」这条路线可跑。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| UI | User Interface | 用户界面 |
| Win32 | Windows 32-bit API | Windows 平台原生接口 |
| GDI | Graphics Device Interface | 图形设备接口 |
| WPF | Windows Presentation Foundation | Windows 呈现基础（微软界面框架） |
| STA | Single-Threaded Apartment | 单线程单元（COM 线程模型） |
| COM | Component Object Model | 组件对象模型 |
| IPC | Inter-Process Communication | 进程间通讯 |
| P/Invoke | Platform Invocation Services | 平台调用（调原生接口） |
