# FileSync.Abstractions（契约层 / Contracts）

**定位**：全解决方案最底层，只放**公共契约**（接口、枚举、值类型、格式常量）。**不写逻辑、不引任何第三方包，也不引用本仓库其它项目。**

## 功能

| 内容 | 说明 |
|---|---|
| 端点契约 | `IFileSystemEndpoint`：同步引擎看待「本地盘 / 网络共享」的唯一入口 |
| 端点能力 | `EndpointCapabilities` / `CapabilityPolicy`：把「这个盘支不支持原子改名、可靠锁」变成可查询的能力集合 |
| 路径语义 | `RelativePath` / `PathValidator` / `PathOrder` / `ReservedPaths`：相对路径规范、非法名拒绝、稳定排序 |
| 状态存储契约 | `IStateStore`：Journal（日志式状态存储）的实现无关接口 |
| 租约契约 | `ILeaseProvider` / `TaskLease`：多客户端互斥的接口（保证同一任务只有一个客户端在写） |
| 变化提示 | `IChangeSource` / `ChangeHintQueue`：把「文件变了」的提示统一成一种信号 |
| 任务与决策 | `SyncDirection` / `ConflictPolicy` / `DeleteMode` / `TaskRunState` |
| 通讯契约 | `IpcContracts`：UI（User Interface，用户界面）与 Host（宿主进程）之间的请求/响应/事件 |
| 文件处理 | `CommitProtocol` / `TemporaryFile` / `RecyclePath` / `QuarantinePath`：提交步骤、临时文件命名、回收区与隔离区路径 |

## 依赖方向

```
其余所有项目 → FileSync.Abstractions（单向，本层不允许引用任何其它项目）
```

`ArchitectureTests` 会逐个项目核对依赖表，多引用一条即门禁红。

## 为什么单独存在

同步逻辑要看「这个盘能不能原子改名」「这个共享的锁靠不靠得住」，但**不能**因此依赖 Windows API。
把这些差异收进接口和能力集合后，上层代码只与契约对话，测试里可以换成内存假端点跑全流程。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| IPC | Inter-Process Communication | 进程间通讯 |
| CRC | Cyclic Redundancy Check | 循环冗余校验 |
