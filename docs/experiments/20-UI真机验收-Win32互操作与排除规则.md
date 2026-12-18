# 20 — UI 真机验收：原生标题截断、触发键字符、排除规则计数

> 日期：2026-12-18
> 触发：精简版 UI（见 [19-UI精简重构方案.md](19-UI精简重构方案.md)）落地后做**真机**验收。
> 状态：已修复并收口（`src/FileSync.Ui`、`tests/FileSync.Tests`）。
> 对应 WORKLOG：§77。

## 1. 为什么非要真机

纯状态层测试（`UiConfigView` / `UiLogView` / `UiTextInput`）与布局测试
（`UiLayout` / `Win32StructLayoutTests`）**测不出 Win32 层的问题**。

这一轮挖出的三个缺陷，**每一个**都是纯逻辑测试看不见的：

| 缺陷 | 为什么纯逻辑测不到 |
|---|---|
| 原生标题栏只显示首字母 `F` | 字符串在托管侧完全正确；截断发生在原生窗口层 |
| 按 `A` 新增排除规则得到 `a*.tmp` | 依赖 Win32 的 `WM_KEYDOWN` → `WM_CHAR` 消息顺序 |
| 配置概要「排除规则 0 条」永远是 0 | 依赖绘制时读的是哪个集合 |

验收方式：起真实 `FileSync.Ui.exe` + 真实 `FileSync.Host.exe`，
用 `PostMessage` 驱动 `WM_KEYDOWN` / `WM_CHAR` 走完整配置流程，每步截图人工复核。

> 复用脚本：[`tools/ui-check/run-ui-check.ps1`](../../tools/ui-check/run-ui-check.ps1)。

## 2. 缺陷一：原生标题栏只显示首字母「F」

### 2.1 症状

- 应用**自绘**的标题行：正常显示「FileSync — 配置详情 ui-check-task」；
- Windows **原生**标题栏：只有首字母 `F`。

### 2.2 排查（每一步排除一个猜测）

1. 进程内诊断：`_title` 字符串本身**完全正确** ——
   长度 15，码点 `0046,0069,006C,0065,0053,0079,006E,0063,0020,2014,0020,4EFB,52A1,914D,7F6E`；
2. `GetWindowTextLengthW` 返回 **1**，原始字节 `46-00`
   ⇒ 截断发生在**原生窗口层**，且恰好断在 `F` 后面的 UTF-16 高位零字节处；
3. `IsWindowUnicode` = True ⇒ 窗口本身是 Unicode 的；
4. 改成 ASCII 标题后仍只显示 `Z` ⇒ **不是编码问题，是「按字节读 UTF-16」**；
5. 显式把 `CreateWindowEx` 绑到 `CreateWindowExW` 仍只显示 `F`
   ⇒ **不是创建窗口那一步的问题**；
6. 独立复现程序逐步收窄：
   - 裸委托 + `CreateWindowExW` + `DefWindowProcW` ⇒ 标题完整（15 字符）；
   - 裸委托 + `CreateWindowExW` + **`DefWindowProcA`** ⇒ 标题截断成 1 字符；
   - 托管委托 → `DefWindowProcW` ⇒ 标题完整。

### 2.3 根因

```csharp
// 修复前
[DllImport("user32.dll")]
private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
```

**没写 `CharSet`** —— 而 `DllImportAttribute.CharSet` 的默认值是 **`CharSet.Ansi`**。
CLR 的探测顺序是「先找 `<名字>A`，找不到再找 `<名字>`（无后缀）」，
而 `user32.dll` 里 `DefWindowProcA` **存在**、`DefWindowProc`（无后缀）**不存在**
⇒ 它就绑上了 **`DefWindowProcA`**。

（实测反证：`[DllImport("user32.dll")] extern IntPtr DefWindowProc(...)` 这个声明能正常解析，
说明 CLR 找到的正是 `DefWindowProcA`。）

窗口是 Unicode 创建的，默认消息处理却走 ANSI 路径：
UTF-16 标题按 ANSI 字节读，在第一个零字节处截断 ⇒ 只剩 `F`。

> **关键教训：「不写 `CharSet`」≠「不指定编码」—— 它等于主动选了 ANSI。**
> `CharSet.Unicode` 的含义是「**探测时优先找 W 变体**」，
> 但只要 API 有 A 变体且你没显式写死入口，它就会绑 A。

### 2.4 修复

所有 P/Invoke **写死 `EntryPoint` + `ExactSpelling = true`**；
凡有 A/W 双版本的**一律绑 W 变体**：

| API | 绑定的入口 |
|---|---|
| 默认消息处理 | `DefWindowProcW` |
| 取消息 / 翻译 / 分发 | `GetMessageW` / `TranslateMessage` / `DispatchMessageW` |
| 建窗口 / 注册窗口类 | `CreateWindowExW` / `RegisterClassExW` |
| 取模块句柄 | `GetModuleHandleW`（kernel32） |
| 文字绘制 / 建字体 / 消息框 | `DrawTextW` / `CreateFontW` / `MessageBoxW` |
| 图标 / 光标 | `LoadIconW` / `LoadCursorW` |

## 3. 坑：`TranslateMessage` **没有** A/W 双版本

修 §2 时顺手把 `TranslateMessage` 也绑成 `TranslateMessageW` ——
**编译通过、构建通过、纯逻辑测试全绿**，但运行时抛 `EntryPointNotFoundException`，
进程以 `0xE0434352` 退出，窗口一闪就没。

用 `GetProcAddress` 实测导出表：

```
user32  GetMessageW            YES
user32  GetMessageA            YES
user32  TranslateMessageW      no     ← 不存在
user32  TranslateMessageA      no     ← 不存在
user32  TranslateMessage       YES    ← 只有无后缀的
user32  DefWindowProcW         YES
user32  DefWindowProcA         YES
kernel32 GetModuleHandleW      YES
```

**写错入口名这种错，编译期发现不了，纯逻辑测试也发现不了。**
所以补了一道门禁：用 `GetProcAddress` 把每个写死的入口点**当场验一遍**（7 ms 就红）。

## 4. 缺陷二：按 `A` 新增排除规则，规则变成 `a*.tmp`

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

## 5. 缺陷三：配置概要「排除规则 0 条」永远是 0

截图复核时发现：右侧字段列表明明显示「排除规则 1」，左侧概要却写「排除规则 0 条」。

**根因**：`Win32Window.DrawConfigSummary` 读的是 `_config.Draft.Exclude.Count`，
而 `Draft` 的排除规则列表是**保存那一刻才拼出来的**
（`UiConfigView.TryBuildConfig` 里 `Exclude = [.. _excludes]`），平时**恒为空数组**；
真正编辑中的规则在 `UiConfigView._excludes` 里。

**修复**：`UiConfigView` 新增 `ExcludeCount`（读 `_excludes.Count`），概要改用它。

## 6. 新增门禁

| 用例 | 抓什么 | 需要桌面 |
|---|---|---|
| `Win32UnicodeInteropTests.有AW双版本的API必须显式绑定W版本` | 又写回不写 `CharSet` 的 A/W 陷阱 | 否 |
| `Win32UnicodeInteropTests.所有互操作声明都要写死入口名` | 又写回「靠 CLR 自己探测」 | 否 |
| `Win32UnicodeInteropTests.DefWindowProc必须绑W版本` | §2 的直接根因单独钉一条 | 否 |
| `Win32UnicodeInteropTests.写死的入口点必须在DLL里真实存在` | §3 的「入口名根本不存在」 | 否（7 ms） |
| `UiWindowStartupTests.原生窗口标题是完整标题而不是首字母` | §2 端到端（从**另一个进程**读回用户真正看到的那一行） | 是 |
| `UiConfigViewTests.排除规则条数不能从草稿的Exclude里读` | §5 | 否 |
| `UiTextInputTests`（4 条新增） | §4 | 否 |

### 6.1 反向验证（确认门禁真的能红）

| 人为改坏 | 结果 |
|---|---|
| `DefWindowProcW` → `DefWindowProcA` | 标题用例红：「实际「F」（长度 1），期望「FileSync — 任务配置」」 |
| `TranslateMessage` → `TranslateMessageW` | 入口点存在性用例红：「user32.dll 里没有导出「TranslateMessageW」」 |

## 7. 真机验收结果

脚本 `tools/ui-check/run-ui-check.ps1`，全绿：

| # | 验收点 | 结果 |
|---|---|---|
| 1 | 空配置保存被 Host 拒绝，且**不落盘** | ✅ |
| 2 | 名称 / A 路径 / B 路径正确保存 | ✅ |
| 3 | 默认方向 `TwoWay`、默认冲突策略 `KeepBoth`、默认删除模式 `Recycle` | ✅ |
| 4 | 排除规则保存为 **`*.tmp`**（不是 `a*.tmp`） | ✅ |
| 5 | Host 生成 `taskId` | ✅ |
| 6 | 重开配置后并发数 `1` → `2`（不是 `12`） | ✅ |
| 7 | 方向枚举循环为 `OneWayToB` | ✅ |
| 8 | 新增第二条规则；Esc 放弃确认按 `N` 取消后仍可保存 | ✅ |
| 9 | `Delete` 删除选中的排除规则并保存 | ✅ |
| 10 | 删除任务：先 `N` 取消（任务仍在）→ 再 `Y` 确认（任务消失） | ✅ |
| 11 | `Esc` 退出 UI，退出码 0 | ✅ |

截图复核：

- 原生标题栏显示完整「FileSync — 任务配置」（修复前只有 `F`）；
- 排除规则字段显示「规则 *.tmp」；
- 配置概要显示「字段：17 项 + 排除规则 1 条」（修复前是「18 项 + 排除规则 0 条」）；
- 无乱码、无控件重叠；左侧窄栏的路径省略号是正常截断。

## 8. 门禁

- Build：`dotnet build FileSync.sln --nologo` **11 项目 0 错误 0 警告**
- Test：**1322 项 = 1289 通过 / 32 跳过 / 0 失败**（不设 SMB；排除 1 项已确认在基线复现的 flake）
- Format：`dotnet format FileSync.sln --verify-no-changes --no-restore` 干净
- `ArchitectureTests` 继续通过（UI 引用集精确等于 `FileSync.Abstractions`）

## 9. 明确没做的

- **本轮没有重测 NAS**：NAS（`192.168.1.101`）在收尾时已离线
  （ping 100% 丢包、445 不可达、Win32 错误 67），`FILESYNC_PROBE_SMB_ROOT` 指向它时
  27 项 SMB 用例红（全是「端点不可达」，不是功能失败）。
  NAS 相关的真机结论仍以 [15-nas-field-真实NAS验收矩阵.md](15-nas-field-真实NAS验收矩阵.md)
  与 WORKLOG §59 / §62 / §63 为准；本轮改动（UI 层 P/Invoke + 排除规则计数）不触及 NAS 路径。
- T4.6 精简 UI 的内存与隔离验收仍未重测。
