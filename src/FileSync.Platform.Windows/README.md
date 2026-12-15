# FileSync.Platform.Windows（Windows 平台适配层）

**定位**：**唯一**允许出现 P/Invoke（Platform Invocation Services，平台调用，即调 Win32 原生接口）的服务端代码。把 Windows 的文件、网络、凭据差异翻译成 `FileSync.Abstractions` 里的契约。

## 功能

| 模块 | 作用 |
|---|---|
| `Endpoints/WindowsFileSystemEndpoint` | `IFileSystemEndpoint` 的 Windows 实现：枚举、读写、改名、改时间；NAS 走 SMB（Server Message Block，服务器消息块，Windows 文件共享协议）/UNC（Universal Naming Convention，通用命名约定，即 `\\服务器\共享` 形式），本地盘走 NTFS |
| `Endpoints/EndpointCapabilityProbe` | 探测「这个端点实际支持什么」：原子创建、同目录改名、稳定文件 ID、回收站、可靠租约、空目录回收、原子替换。能力**实测得到，不假设** |
| `Endpoints/WindowsErrorClassifier` | 把 Win32 错误码翻译成语义：断线、权限不足、凭据失效、空间不足、可重试……决定「继续 / 退避 / 上报人工」 |
| `Endpoints/EndpointDiagnostics` | 故障时的可读诊断（谁不可用、为什么、建议做什么） |
| `Endpoints/WindowsPathIdentity` | 路径等价判定（大小写、`\\?\` 长路径前缀、短名等） |
| `Endpoints/AtomicReplace` | 原子替换能力封装；不可用时**明确失败**，绝不降级成「删除再写」 |
| `Monitoring/FileSystemWatcherChangeSource` | 文件变化提示来源；提示丢失或溢出时转成「需要对账」信号 |
| `Credentials/WindowsCredentialStore` | 凭据存进 Windows 凭据管理器（不进配置文件、不进日志） |
| `Native/` | P/Invoke 声明：`kernel32` / `mpr` / `advapi32` |

## 技术原理（通俗版）

同一件「把新文件放到目标位置」的活，在不同存储上代价和保证完全不同：

- **本地 NTFS**：改名是原子的，创建时「不覆盖」也是原子的。
- **SMB 共享**：改名一般可用，但**原子替换往往不可用**（本项目实测真机返回 Win32 87），而「不覆盖创建」是否原子**取决于 NAS 服务端实现**。

所以本层不猜：先**探测**，把结果做成能力集合交给上层。上层据此选择提交策略；缺关键能力时**拒绝执行**并说明原因，而不是用「看起来能跑」的近似做法偷偷降级——降级出来的 bug 往往就是数据丢失。

错误码翻译同理：「文件不存在」和「网络断开」在调用方眼里都是 `IOException`，但处理方式相反（一个该跳过，一个该等）。分类清楚才能既不误报也不硬撑。

## 依赖方向

```
FileSync.Platform.Windows → FileSync.Abstractions
```

`ArchitectureTests` 规定只有本层与 `FileSync.Ui` 允许 P/Invoke，其它项目出现原生调用即门禁红。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| P/Invoke | Platform Invocation Services | 平台调用（调原生 Win32 接口） |
| Win32 | Windows 32-bit API | Windows 平台原生接口 |
| SMB | Server Message Block | 服务器消息块（Windows 文件共享协议） |
| UNC | Universal Naming Convention | 通用命名约定（`\\server\share`） |
| NAS | Network Attached Storage | 网络附加存储 |
| NTFS | New Technology File System | 新技术文件系统 |
| FSW | FileSystemWatcher | 文件系统变化监视器 |
| DPAPI | Data Protection Application Programming Interface | 数据保护接口（此处用作凭据管理器的对照方案） |
