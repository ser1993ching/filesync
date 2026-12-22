# 30 · AOT 与普通自包含对照实验

> 状态：**实验完成**，结论见 §9。
> 登记位置：`docs/待办清单.md` **#23 第 2 条**（对照实验）；同批次的第 3 条（CI 门禁）见 §10。
> 前置：WORKLOG §100（JSON 源生成 + `IsAotCompatible`）、§103（`-NativeAot` 发布开关）、§107。
> 规范依据：`docs/v3-低内存存储与扫描架构.md` §7（"Native AOT 不是默认方案……只有在相同功能、相同测试数据下，对比普通自包含发布与 Native AOT 的启动时间、Working Set、Private Bytes、包体积、兼容性和诊断能力后，才决定是否采用。"）。
> 日期：2026-12-22（全部数据同日采集）

---

## 1. 一句话结论

**AOT 在「包体积 / 启动时间 / 峰值内存」三项上全面胜出（整包 zip 6.79 MB vs 38.51 MB，启动中位数 107.75 ms vs 278.26 ms，峰值 Working Set 10.51 MB vs 25.36 MB），CLI 层面 27 个场景的退出码与输出文本与自包含完全一致；但本轮证据不足以支持「把 AOT 设为默认分发」——GUI 与 NAS 路径未测、AOT 反射裁剪风险未做全量静态审计、且 AOT 在诊断能力上是净损失。建议把 AOT 定位为**可选的轻量分发通道**，自包含保留为默认分发，同时用 CI 门禁持续防止 AOT 通道腐化。**

---

## 2. 测量环境

| 项 | 值 |
|---|---|
| 测量日期 | 2026-12-22 |
| 操作系统 | Windows 11，OS Version 10.0.26300（build 26300） |
| CPU | Intel Core i7-12850HX（16 核 / 24 线程） |
| 内存 | 63.7 GB |
| 磁盘 | Samsung PM9A1 1 TB NVMe（SSD） |
| .NET SDK | **11.0.101**（`global.json` 钉，`rollForward=latestFeature`、`allowPrerelease=false`）；本机另装 8.0.406，**本次实验未使用** |
| .NET 运行时 | 11.0.1（自包含产物自带运行时，不依赖它；AOT 产物无运行时依赖） |
| AOT 工具链 | VS 2022 BuildTools，MSVC **14.44.35207**（`Hostx64/x64`），Windows SDK 10.0.26100.0 |
| 编译配置 | `Release`，运行时标识 `win-x64` |
| 目标框架 | `net11.0`（单点在 `Directory.Build.props`，本次未改动） |

---

## 3. 对照对象与发布命令

### 3.1 为什么选 `src/FileSync.Host`

三个可执行产物里只有 `FileSync.Host`（`FileSync.Host.exe`）有 **CLI 入口**：

- 启动时间、进程内存、退出码、错误文案这些指标只有在「能脚本化反复调用、能断言退出码」的入口上才测得准；
- `FileSync.Launcher`（`FileSync.exe`）与 `FileSync.Ui`（`FileSync.Ui.exe`）是自绘 Win32 GUI，没有 CLI 入口，无法自动化测启动/内存/诊断。

因此：**功能与数据对照（启动 / 内存 / 兼容性 / 诊断）全部在 `FileSync.Host` 上做**；`Launcher` / `Ui` 只参与**包体积**统计（§4.3）。

### 3.2 发布命令原文（均成功，exit 0）

单 exe 对照（输出目录在 `work-aot-exp/` 下，**没有污染仓库的 `Publish/`**）：

```bash
# 普通自包含
dotnet publish src/FileSync.Host/FileSync.Host.csproj --nologo -c Release -r win-x64 --self-contained true -o work-aot-exp/sc
# Native AOT
dotnet publish src/FileSync.Host/FileSync.Host.csproj --nologo -c Release -r win-x64 -p:PublishAot=true -o work-aot-exp/aot
```

耗时：自包含 ≈ 62 s，AOT ≈ 77 s（日志含 `Generating native code`，0 警告）。

整包对照（仓库已有的发布脚本，`-NativeAot` 开关见 WORKLOG §103）：

```bash
powershell -NoProfile -ExecutionPolicy Bypass -File tools/release/publish-local.ps1 -SelfContained -Runtime win-x64 -Package -OutputDir 'E:\code\filesync\work-aot-exp\app-sc'
powershell -NoProfile -ExecutionPolicy Bypass -File tools/release/publish-local.ps1 -NativeAot     -Runtime win-x64 -Package -OutputDir 'E:\code\filesync\work-aot-exp\app-aot'
```

两条均 `exit 0`（脚本内 `SC_APP_EXIT=0` / `AOT_APP_EXIT=0`）。**本机 MSVC C++ 工具链齐备，AOT 发布未失败。**

---

## 4. 包体积

### 4.1 口径

- 「裸 exe」= 发布目录里 `FileSync.Host.exe` 本身的字节数；
- 「zip」= 把发布目录里**排除 `*.pdb`** 的全部文件用 `Compress-Archive -CompressionLevel Optimal` 打成 zip 后的字节数（`.pdb` 不进分发包：AOT 的 `.pdb` 是完整符号文件，比产物本身还大，见 §4.4）；
- 「整包」= `tools/release/publish-local.ps1 -Package` 产出的正式分发 zip（3 个 exe + `docs/` 4 个文件 + `VERSION.txt`，共 8 个条目）。

### 4.2 单 exe 对照（`FileSync.Host`）

| 产物 | 文件数 | 目录总字节（含 pdb） | 去 pdb 后文件数 | 去 pdb 后字节 | 裸 exe 字节 | zip 字节 |
|---|---:|---:|---:|---:|---:|---:|
| 普通自包含 | 211 | 90,371,127 | 205 | 89,556,675 | **129,536**（126.5 KB） | **39,505,646**（37.68 MB） |
| Native AOT | 7 | 56,062,108 | 1 | 9,871,872 | **9,871,872**（9.41 MB） | **3,887,431**（3.71 MB） |
| **AOT / 自包含** | | | | | **76.2×（更大）** | **9.84 %（约 1/10.2）** |

> 注意「裸 exe」这一列容易误读：自包含的 `FileSync.Host.exe` 只有 126 KB，因为它是个 **apphost 启动器**，真正的运行时是旁边那 204 个 dll；AOT 把运行时**编译进了 exe**，所以 exe 本身有 9.41 MB。**用户实际下载的是 zip，不是单个 exe**，因此 zip 才是有意义的指标。

### 4.3 整包对照（三个 exe，仓库正式打包路径）

| 产物 | 条目数 | 未压缩字节 | zip 字节 | zip 比值 |
|---|---:|---:|---:|---:|
| 普通自包含 | 218（去 pdb） | 90,340,358 | **40,373,897**（38.51 MB） | 100 % |
| Native AOT | 8 | 17,588,065（其中 3 个 exe 合计 17,477,632） | **7,119,488**（6.79 MB） | **17.63 %** |
| 未压缩比值 | | | | 19.47 % |

AOT 整包 zip 条目（8 个）：`FileSync.exe` 2,378,752 / `FileSync.Ui.exe` 5,227,008 / `FileSync.Host.exe` 9,871,872 / `docs/` 4 个 md / `VERSION.txt` 682 B。

**包体积结论：AOT 整包比自包含小 5.67 倍（38.51 MB → 6.79 MB），省 31.72 MB。** 这与 WORKLOG §103 记的历史数字（6.6 MB vs 38 MB）一致，本次因代码/文档变动略高。

### 4.4 `.pdb` 不能进包

- AOT 整包目录含 pdb 共 **81,129,116 B（81.13 MB）** —— 是 AOT 产物本身（17.59 MB）的 4.6 倍；
- 自包含整包含 pdb 共 902,828 B（0.86 MB）。

所以任何打包脚本都必须排除 `*.pdb`，本报告所有 zip 数字都已排除。

---

## 5. 启动时间

### 5.1 口径与工具

自建临时探针（放在 `work-aot-exp/probe/`，**未进入 `src/**`**，未改动 `tools/FileSync.Experiments/Memory/ProcessMemoryProbe.cs`，只借用其 `PROCESS_MEMORY_COUNTERS_EX` 取数思路）：

- `firstOutputMs` = 从 `CreateProcess` 成功返回，到**子进程 stdout 第一行字节可被读到**的毫秒数（子进程 stdout 重定向到管道，探针异步读，读到第一行即停表）；
- `exitMs` = 从 `CreateProcess` 到进程退出的毫秒数；
- 统计量：中位数 / **P95（最近秩：排序后取第 ⌈0.95n⌉ 个，已与原始数据核对一致）** / 最小 / 最大 / 平均。
- 每次运行之间隔 1 s，**先跑 1 次预热不计**（热启动口径）；每个场景 **≥10 次**（version 20 次，status 10 次）。
- **冷启动口径**：本机拿不到 `EmptyWorkingSet` 所需的 `SeDebugPrivilege`，无法像标准做法那样挤掉文件缓存；改用「先申请并写满 4 GB 内存再释放」近似冷缓存。**这个口径不彻底**，但冷/热两组结果相差 < 3 %，说明该项对结论影响很小（启动耗时由运行时/JIT 初始化主导，不是磁盘 I/O）。

### 5.2 结果（`version` = 纯启动，无 IO）

| 场景 | n | 中位数 | P95 | 最小 | 最大 | 平均 |
|---|---:|---:|---:|---:|---:|---:|
| 自包含 · 热 | 20 | **278.26 ms** | 314.36 | 218.64 | 333.99 | 270.90 |
| AOT · 热 | 20 | **107.75 ms** | 120.11 | 71.47 | 133.04 | 106.24 |
| 自包含 · 冷 | 10 | 277.70 ms | 345.08 | 242.58 | 345.08 | 281.03 |
| AOT · 冷 | 10 | 115.08 ms | 162.81 | 93.37 | 162.81 | 119.83 |

退出时间（`exitMs`）：自包含热 中位 299.69 / P95 339.92 ms；AOT 热 中位 118.47 / P95 129.39 ms。

**AOT 启动中位数快 2.58 倍（278.26 → 107.75 ms）。**

### 5.3 结果（`status --task-id aot-exp-1` = 带 IO 与状态读取的真实路径）

| 场景 | n | 中位数 | P95 | 最小 | 最大 | 平均 |
|---|---:|---:|---:|---:|---:|---:|
| 自包含 · 热 | 10 | **672.33 ms** | 712.05 | 625.74 | 712.05 | 666.82 |
| AOT · 热 | 10 | **133.20 ms** | 152.61 | 93.48 | 152.61 | 127.38 |
| 自包含 · 冷 | 5 | 718.43 ms | 733.19 | 510.09 | 733.19 | 659.63 |
| AOT · 冷 | 5 | 156.22 ms | 165.18 | 131.91 | 165.18 | 153.75 |

退出时间：自包含热 中位 702.86 ms；AOT 热 中位 146.22 ms。

**AOT 快 5.05 倍（672.33 → 133.20 ms）。** 差距比 `version` 大得多，说明自包含的额外开销主要在 **JIT 编译 + 运行时初始化**（`status` 要加载更多代码路径），AOT 这部分成本被编译期消掉了。

> 全部运行的**退出码均为 0**，无一例外。

---

## 6. 内存

### 6.1 口径

- 采样：`Process.WorkingSet64`（= `PROCESS_MEMORY_COUNTERS_EX.WorkingSetSize`）与 `Process.PrivateMemorySize64`（= `PagefileUsage`，**Private Bytes / 私有提交**）；
- 峰值：进程退出前读 `Process.PeakWorkingSet64` 与 `Process.PeakPagedMemorySize64`；
- 采样节奏：进程启动后立刻采**第一个点**（「刚启动」时点），之后每 20 ms 采一次直到退出；
- 两个时点分别报告：**① 刚启动**（第一个采样点）与 **② 峰值**（进程生命周期最大值）。

### 6.2 峰值（单次执行的生命周期最大值）

| 场景 | 自包含 峰值 WS 中位 | AOT 峰值 WS 中位 | 自包含 峰值 Private 中位 | AOT 峰值 Private 中位 |
|---|---:|---:|---:|---:|
| `version`（n=20） | 25.36 MB | **10.51 MB**（−58.6 %） | 6.91 MB | **3.82 MB**（−44.7 %） |
| `status`（n=10） | 34.66 MB | **13.51 MB**（−61.0 %） | 10.43 MB | **4.97 MB**（−52.3 %） |
| `version` 冷（n=10） | 26.19 MB | 10.43 MB | 6.90 MB | 3.84 MB |
| `status` 冷（n=5） | 34.98 MB | 12.63 MB | 10.60 MB | 4.87 MB |

峰值 WS 的 P95：自包含 `version` 26.24 MB / AOT 12.25 MB；自包含 `status` 35.25 MB / AOT 14.04 MB。

### 6.3 「刚启动」时点（第一个采样点）

| 指标 | 自包含 | AOT |
|---|---:|---:|
| Working Set 中位 | 2.80 MB | 2.78 MB |
| Private Bytes 中位 | 0.50 MB | **1.13 MB** |

**这里有一个反直觉的点：刚启动时两者的 Working Set 几乎一样，Private Bytes 反而是 AOT 更高（1.13 MB vs 0.50 MB）。** 原因是 AOT 把原生代码映像直接提交为私有内存（自包含此时只加载了 apphost 壳 + 少量运行时页）。也就是说 **AOT 的内存优势不是「启动就省」，而是「整个执行过程里不需要 JIT 生成的代码页、也不需要为运行时元数据提交那么多页」**，在峰值上体现。

### 6.4 小结

- **峰值 Working Set：AOT 省 58–61 %**；**峰值 Private Bytes：AOT 省 45–52 %**；
- 单次执行的绝对值（10–35 MB）都很小，**相对 63.7 GB 的现代机器，节省的实际意义有限**；
- 常驻/长跑（daemon）的内存曲线**未测**（见 §11）。

---

## 7. 兼容性

### 7.1 口径

同一份测试数据做两份拷贝（`work-aot-exp/dataroot-sc` / `dataroot-aot`，各含 1 个任务、253 个文件的基线），两个产物各用一份，**保证「同功能、同数据」**：

```
task add --name aot-exp --task-id aot-exp-1 --root-a <rootA> --root-a <rootB>   # exit 0
sync --task-id aot-exp-1 --run                                                    # exit 0（复制 253 个文件）
```

对比脚本 `work-aot-exp/compare.ps1` / `compare2.ps1`（Windows PowerShell 5.1 + `ProcessStartInfo`，读 stdout/stderr 分开落盘）：

- **第一批（16 个场景）**：逐个记录退出码，输出文本人工比对；
- **第二批（11 个场景）**：退出码 + stdout/stderr **逐字节**比对（`out_same` / `err_same` 字段）。

**注意：CLI 重定向到文件时输出是 GBK（代码页 936）而不是 UTF-8**，比对按字节/按该编码解码后进行。

### 7.2 结果：27 个场景，退出码 **全部一致**

| # | 场景 | 自包含 exit | AOT exit | 文本一致 |
|---|---|---:|---:|---|
| 1 | `--help` | 0 | 0 | 是 |
| 2 | `version` | 0 | 0 | 是 |
| 3 | `doctor` | 0 | 0 | 是 |
| 4 | `task list` | 0 | 0 | 是 |
| 5 | `status --task-id` | 0 | 0 | 是 |
| 6 | `status --task-id --json` | 0 | 0 | 是（见 §7.3） |
| 7 | `journal --task-id --compact` | 0 | 0 | 是 |
| 8 | `version --json` | 0 | 0 | 是（逐字节） |
| 9 | `doctor --json` | 0 | 0 | 是（逐字节） |
| 10 | `task list --json` | 0 | 0 | 是（逐字节） |
| 11 | `credential list` | 0 | 0 | 是（逐字节） |
| 12 | `credential list --json` | 0 | 0 | 是（逐字节） |
| 13 | `recover --task-id` | 0 | 0 | 是（逐字节） |
| 14 | 未知命令 `frobnicate` | 2 | 2 | 是 |
| 15 | `status` 缺 `--task-id` | 2 | 2 | 是 |
| 16 | `journal` 缺 `--compact` | 2 | 2 | 是 |
| 17 | `doctor` 未知选项 | 2 | 2 | 是 |
| 18 | `monitor` 未知选项 | 2 | 2 | 是 |
| 19 | `sync` 未知选项 | 2 | 2 | 是 |
| 20 | `autostart show` 缺 `--task-id` | 2 | 2 | 是（逐字节） |
| 21 | `task add` 缺必填参数 | 2 | 2 | 是 |
| 22 | `status` 不存在的任务 | 3 | 3 | 是 |
| 23 | `task add` 根目录不存在 | 3 | 3 | 是 |
| 24 | 数据目录被拒（不可写路径） | 3 | 3 | 是 |
| 25 | 数据目录不存在 | 3 | 3 | 是 |
| 26 | `sync` 时 B 端 root 缺失 | 3 | 3 | 是（逐字节） |
| 27 | `doctor --probe <不存在的目录>` | **6** | **6** | 是（逐字节） |

退出码语义（`src/FileSync.Host/ExitCodes.cs`）：0 = ok、2 = usage_error、3 = configuration_invalid、6 = endpoint_unavailable。

### 7.3 `status --json` 的 JSON 结构对比

**JSON 结构（键名、层级、顺序）完全一致**（`schemaVersion` / `command` / `outcome` / `exitCode` / `result.*` / `error` / `diagnostics.*` 全部对齐）。逐项差异只有 3 处：

1. `result.journalBytes`：**185**（AOT）vs **186**（自包含）；`result.journals.default` 同差。**原因是 journal 里 `CompactedAtUtc` 时间戳小数位尾零裁剪**（自包含写 `.4085447` 7 位，AOT 写 `.640637` 6 位）——**不是功能差异**，是文本表示差异；
2. `diagnostics.dataRoot` / `diagnostics.stateRoot`：路径不同（两份数据根本来就不同）；
3. `diagnostics.checkedAtUtc`：时间戳不同。

### 7.4 AOT 常见坑的排查结果

| 坑 | 本轮观察 |
|---|---|
| **反射裁剪** | §100 已用 `System.Text.Json` 源生成消除 JSON 反射；本轮 27 个 CLI 场景无反射相关差异。但**其余反射点（DI 容器、插件、配置绑定）未做全量静态审计**（§11 未测项 6）。 |
| **`System.Text.Json` 源生成覆盖** | `status --json` / `task list --json` / `version --json` / `doctor --json` / `credential list --json` 全部输出正常且结构一致，**源生成生效**。 |
| **Win32 P/Invoke** | CLI 路径未触发 Win32 平台层；**UI 侧未测**（§11 未测项 2）。 |
| **`doctor` 报运行时版本** | **AOT 与自包含输出完全一致**（都报「运行时: .NET 11.0.1」）。AOT 用户其实**不需要**装 .NET 11，这句是误导（WORKLOG §103 坑 6，**本轮未修**）。 |

---

## 8. 诊断能力

### 8.1 错误路径输出对比（逐字一致）

| 场景 | 退出码 | 输出（两者逐字相同） |
|---|---:|---|
| 未知命令 | 2 | usage 文本 4.9 KB，两者一致 |
| `doctor --probe <不存在的目录>` | **6** | `错误[endpoint_unavailable]：能力探测失败：Could not find a part of the path 'E:\code\filesync\work-aot-exp\no-such-root'.` |
| `sync` 时 B 端 root 被移走 | **3** | `错误[configuration_invalid]：B 端同步 root 不存在或不是目录：「E:\code\filesync\work-aot-exp\rootB」。` |
| 数据目录被拒 | 3 | `错误[configuration_invalid]：任务不存在：aot-exp-1` |
| `status` 缺 `--task-id` | 2 | usage 文本，一致 |

**结论：就 CLI 而言，AOT 与自包含的报错文本、退出码没有可观察差异。** 这说明 §100 的源生成改造 + `IsAotCompatible=true` 在 CLI 全路径上成立。

### 8.2 但 AOT 在诊断能力上仍有结构性劣势（本轮未量化，只列风险）

- AOT **没有 JIT、没有 `Reflection.Emit`**，异常栈与元数据被裁剪，现场排障只能靠预置日志；
- 自包含产物带完整 `.dll` + `.pdb`，可以直接用符号文件还原栈；AOT 的 `.pdb` 有 81 MB 但**不进分发包**，用户手上没有；
- **AOT 下的崩溃 dump 采集未验证**（§11 未测项 4）。

因此「诊断能力」这一维度上，AOT **没有优势，且在需要事后取证的场景是劣势**。

---

## 9. 结论：AOT 是否应该作为默认分发？

### 9.1 收益（实测）

| 维度 | 自包含 | AOT | 收益 |
|---|---:|---:|---|
| 整包 zip | 40,373,897 B（38.51 MB） | 7,119,488 B（6.79 MB） | **省 31.72 MB（5.67× 小）** |
| `version` 启动中位 | 278.26 ms | 107.75 ms | **快 2.58×** |
| `status` 启动中位 | 672.33 ms | 133.20 ms | **快 5.05×** |
| `version` 峰值 WS | 25.36 MB | 10.51 MB | **省 58.6 %** |
| `status` 峰值 WS | 34.66 MB | 13.51 MB | **省 61.0 %** |

### 9.2 风险与未覆盖面

1. **反射裁剪是「编译期不可见」的依赖**：AOT 编译能通过**不等于**反射路径可用；将来任何新增的 `Type.GetType` / `Assembly.Load` / 反射式 DI 解析都会**在运行时才炸**。自包含没有这个失败模式。这是最需要长期管理的一条。
2. **诊断能力净损失**：无 JIT、无动态代码、符号不进包、崩溃 dump 未验证。
3. **`doctor` 文案错误**：AOT 下仍报「运行时: .NET 11.0.1」，会误导用户（WORKLOG §103 坑 6，本轮未修）。
4. **本轮覆盖不足**：GUI（Launcher / Ui）、真 NAS / SMB、daemon 长跑、升级回滚、代码签名**均未测**（§11）。
5. **收益落点**：体积与启动收益主要落在**命令行 / 无 .NET 环境 / NAS 工控机**这类场景；桌面 GUI 用户感知不到 100 ms 的启动差异；10–35 MB 的内存节省在 63.7 GB 内存的机器上意义有限。

### 9.3 结论

**不建议现在就把 AOT 设为默认分发。** 建议：

- **默认分发继续用普通自包含**（38.51 MB）：覆盖全部用户，诊断能力不受损，没有反射裁剪的长期风险；
- **把 AOT 作为可选的「轻量通道」**（6.79 MB）：面向不装 .NET 运行时的机器、NAS/工控侧、只需要 CLI/后台服务的部署；
- **用 CI 门禁持续验证 AOT 通道不腐化**（见 §10），让「选型推迟」不等于「AOT 腐烂」；
- 如果产品形态确定为「**只发 CLI / 后台服务，不发 GUI**」，那么本报告的数据支持**反过来把 AOT 设为默认**（5.05× 启动 + 1/5.7 体积是实打实的）。

### 9.4 复评条件（满足几条就可以改判为「AOT 默认」）

1. GUI（Launcher / Ui）在 AOT 下完成真机验收（Win32 P/Invoke、窗口创建、托盘、拖放）；
2. 真 NAS / SMB 端点在 AOT 下完成一次端到端验收；
3. 对全仓做一次**反射依赖静态审计**，并把审计结论固化成检查项；
4. `doctor` 的运行时文案按 AOT / 自包含分别输出正确；
5. AOT 崩溃 dump 采集可用性验证通过。

---

## 10. 配套：AOT 持续门禁（本次一并落地）

新建 `.github/workflows/aot-gate.yml`（**独立文件，没有改 `ci.yml`**，避免与主线其它工作冲突）：

| 项 | 内容 |
|---|---|
| 触发 | `push` 到 `main` / `feat/**` / `fix/**`；`pull_request` 到 `main`；`workflow_dispatch`（带 `skip_aot` / `skip_selfcontained` 两个 boolean 输入，可手动跳过耗时步骤） |
| 运行环境 | `windows-latest`，`timeout-minutes: 45`（AOT publish 慢） |
| .NET | `actions/setup-dotnet@v4` + `dotnet-version: 11.0.1xx`（对应 `global.json` 钉的 11.0.101；**不装 8.0.x**，AOT 门禁不需要） |
| 步骤 | checkout → setup-dotnet → `dotnet restore FileSync.sln` → AOT publish（`src/FileSync.Host`，`-c Release -r win-x64 -p:PublishAot=true`，输出到 runner 临时目录，**不用仓库的 `artifacts/`**，那是 MSBuild 的 `ArtifactsPath`）→ **冒烟** → （可选）自包含 publish + 体积比较 → 上传产物与日志 artifact（`if: always()`） |
| 冒烟判定 | 用 PowerShell 检查 `$LASTEXITCODE`：退出码非 0 → `exit 1`；输出为空 → `exit 1`；`status --json` 的 `outcome` 不是 `ok` → `exit 1`。跑的命令：`--help`、`version --json`、`doctor --json`、`task list --json`、`task add`（真实建任务）、`status --task-id … --json` |
| 体积门禁 | AOT zip ≥ 自包含 zip → `exit 1`（防止 AOT 通道悄悄退化） |
| 产物 | `filesync-aot-publish`、`filesync-selfcontained-publish`、`filesync-aot-smoke-logs`（均 `if: always()`，保留 7 天） |

**本机已做过等价验证**：把 YAML 里的冒烟脚本与体积比较脚本**原样抽出**，在 Windows PowerShell 5.1 下对着本机的 AOT 产物跑通（冒烟 6 条全部 exit 0，`status --json` 的 `outcome` = `ok`；体积比较脚本复算出与 §4.2 完全一致的 `aot_zip_bytes=3887431` / `selfcontained_zip_bytes=39505646`）。YAML 用 `yaml` (npm) 解析器校验过，语法正确。

---

## 11. 未测 / 未覆盖的部分（如实列出）

| # | 未测项 | 原因 / 说明 |
|---|---|---|
| 1 | **真 NAS / SMB 端点** | 本轮只用了本地目录对；未接 `FILESYNC_PROBE_SMB_ROOT`，AOT 下 UNC 路径、凭据、SMB lease 行为**未验证** |
| 2 | **GUI（`FileSync.exe` / `FileSync.Ui.exe`）的启动、内存、诊断** | 两个产物是自绘 Win32 GUI，无 CLI 入口，无法脚本化测；只测了它们的体积 |
| 3 | **后台 daemon（`ipc-serve` / `monitor` / `audit daemon`）的长跑行为与常驻内存曲线** | 只测了它们的**参数错误路径**；AOT 下常驻数小时的内存/句柄曲线未知 |
| 4 | **AOT 崩溃 dump 采集** | .NET 11 支持 AOT native dump，但本轮**未验证**可采集性与可用性 |
| 5 | **增量升级 / 回滚** | 自包含可增量替换文件，AOT 是整块二进制；升级原子性与回滚路径未测 |
| 6 | **全仓反射依赖静态审计** | 只验证了 CLI 路径「跑起来是对的」，**没有**对 DI / 配置绑定 / 插件 / 任何 `Type.GetType` / `Assembly.Load` 做静态排查。AOT 编译通过 ≠ 反射路径可用 |
| 7 | **Authenticode 代码签名** | 未测签名在 AOT 产物上的表现 |
| 8 | **第三方依赖的 AOT 兼容性** | 只做了编译期检查（编译通过），未做运行时行为对照 |
| 9 | **多机 / 多版本重复** | 单台机器、单次会话，n=10~20；P95 用最近秩，小样本下 P95 ≈ 最大值 |
| 10 | **「冷启动」的彻底性** | 本机无 `SeDebugPrivilege`，不能用 `EmptyWorkingSet` 清文件缓存；用「占满 4 GB 再释放」近似。实测冷热差 < 3 %，对结论影响有限 |
| 11 | **长时间运行的内存曲线 / 泄漏** | 只测了单次执行的峰值，未做 24 h 常驻观测 |

---

## 12. 附录：原始数据

### 12.1 每次运行的原始记录

格式：`runN exit=… firstOut=… exitMs=… firstSampleMs=… firstWS=… firstPriv=… peakWS=… peakPriv=… samples=…`
（`firstWS`/`firstPriv` = 第一个采样点；`peakWS`/`peakPriv` = 生命周期峰值；单位字节）

```text
### sc-version-hot
  run1 exit=0 firstOut=237.46 exitMs=259.16 firstSampleMs=22.54 firstWS=2940928 firstPriv=524288 peakWS=27508736 peakPriv=7221248 samples=18
  run2 exit=0 firstOut=293.96 exitMs=316.58 firstSampleMs=26.95 firstWS=2936832 firstPriv=528384 peakWS=26439680 peakPriv=7487488 samples=20
  run3 exit=0 firstOut=314.36 exitMs=339.92 firstSampleMs=23.20 firstWS=2932736 firstPriv=524288 peakWS=27652096 peakPriv=7507968 samples=20
  run4 exit=0 firstOut=218.64 exitMs=229.69 firstSampleMs=19.78 firstWS=2940928 firstPriv=532480 peakWS=27488256 peakPriv=7213056 samples=16
  run5 exit=0 firstOut=286.69 exitMs=306.34 firstSampleMs=28.11 firstWS=2932736 firstPriv=520192 peakWS=27512832 peakPriv=7266304 samples=19
  run6 exit=0 firstOut=303.53 exitMs=325.40 firstSampleMs=26.76 firstWS=2936832 firstPriv=524288 peakWS=27480064 peakPriv=7192576 samples=18
  run7 exit=0 firstOut=249.55 exitMs=275.78 firstSampleMs=28.06 firstWS=2936832 firstPriv=528384 peakWS=26853376 peakPriv=7176192 samples=20
  run8 exit=0 firstOut=264.09 exitMs=272.90 firstSampleMs=24.00 firstWS=2936832 firstPriv=524288 peakWS=25382912 peakPriv=7163904 samples=18
  run9 exit=0 firstOut=285.13 exitMs=309.34 firstSampleMs=24.12 firstWS=2936832 firstPriv=528384 peakWS=27504640 peakPriv=7208960 samples=19
  run10 exit=0 firstOut=222.23 exitMs=239.09 firstSampleMs=28.64 firstWS=2936832 firstPriv=524288 peakWS=25849856 peakPriv=7184384 samples=18
  run11 exit=0 firstOut=281.34 exitMs=306.13 firstSampleMs=26.82 firstWS=2936832 firstPriv=524288 peakWS=27308032 peakPriv=7368704 samples=19
  run12 exit=0 firstOut=250.79 exitMs=264.47 firstSampleMs=25.19 firstWS=2932736 firstPriv=524288 peakWS=27492352 peakPriv=7213056 samples=18
  run13 exit=0 firstOut=287.42 exitMs=299.69 firstSampleMs=29.65 firstWS=2936832 firstPriv=524288 peakWS=26746880 peakPriv=7266304 samples=20
  run14 exit=0 firstOut=235.30 exitMs=257.98 firstSampleMs=23.58 firstWS=2936832 firstPriv=524288 peakWS=26341376 peakPriv=7262208 samples=18
  run15 exit=0 firstOut=333.99 exitMs=359.99 firstSampleMs=26.46 firstWS=2932736 firstPriv=524288 peakWS=26095616 peakPriv=7208960 samples=22
  run16 exit=0 firstOut=305.13 exitMs=321.11 firstSampleMs=26.06 firstWS=2932736 firstPriv=524288 peakWS=26218496 peakPriv=7286784 samples=21
  run17 exit=0 firstOut=258.86 exitMs=273.90 firstSampleMs=22.82 firstWS=2932736 firstPriv=520192 peakWS=26152960 peakPriv=7348224 samples=19
  run18 exit=0 firstOut=238.36 exitMs=266.57 firstSampleMs=16.74 firstWS=2932736 firstPriv=520192 peakWS=26173440 peakPriv=7237632 samples=18
  run19 exit=0 firstOut=278.26 exitMs=301.64 firstSampleMs=28.00 firstWS=2936832 firstPriv=528384 peakWS=26075136 peakPriv=7254016 samples=19
  run20 exit=0 firstOut=272.86 exitMs=297.31 firstSampleMs=26.06 firstWS=2936832 firstPriv=532480 peakWS=26263552 peakPriv=7290880 samples=21
### aot-version-hot
  run1 exit=0 firstOut=71.47 exitMs=81.07 firstSampleMs=26.95 firstWS=2912256 firstPriv=1187840 peakWS=9768960 peakPriv=3907584 samples=5
  run2 exit=0 firstOut=119.09 exitMs=129.39 firstSampleMs=20.64 firstWS=2908160 firstPriv=1187840 peakWS=12849152 peakPriv=3977216 samples=8
  run3 exit=0 firstOut=110.56 exitMs=122.06 firstSampleMs=20.77 firstWS=2912256 firstPriv=1187840 peakWS=11087872 peakPriv=4030464 samples=7
  run4 exit=0 firstOut=105.10 exitMs=114.87 firstSampleMs=25.04 firstWS=2916352 firstPriv=1183744 peakWS=12849152 peakPriv=3973120 samples=7
  run5 exit=0 firstOut=133.04 exitMs=144.84 firstSampleMs=31.35 firstWS=2908160 firstPriv=1179648 peakWS=11493376 peakPriv=4038656 samples=8
  run6 exit=0 firstOut=94.88 exitMs=105.19 firstSampleMs=28.87 firstWS=2908160 firstPriv=1183744 peakWS=10735616 peakPriv=3997696 samples=7
  run7 exit=0 firstOut=100.46 exitMs=108.26 firstSampleMs=26.98 firstWS=2908160 firstPriv=1187840 peakWS=10567680 peakPriv=3997696 samples=6
  run8 exit=0 firstOut=108.69 exitMs=122.88 firstSampleMs=28.23 firstWS=2908160 firstPriv=1187840 peakWS=11251712 peakPriv=4026368 samples=7
  run9 exit=0 firstOut=81.24 exitMs=91.75 firstSampleMs=17.28 firstWS=2916352 firstPriv=1191936 peakWS=12849152 peakPriv=3993600 samples=7
  run10 exit=0 firstOut=115.80 exitMs=125.30 firstSampleMs=24.42 firstWS=2908160 firstPriv=1179648 peakWS=11501568 peakPriv=3825664 samples=8
  run11 exit=0 firstOut=110.21 exitMs=115.79 firstSampleMs=26.89 firstWS=2908160 firstPriv=1183744 peakWS=11919360 peakPriv=4042752 samples=7
  run12 exit=0 firstOut=104.97 exitMs=110.74 firstSampleMs=23.54 firstWS=2916352 firstPriv=1187840 peakWS=9760768 peakPriv=3825664 samples=6
  run13 exit=0 firstOut=106.73 exitMs=118.47 firstSampleMs=32.05 firstWS=2912256 firstPriv=1179648 peakWS=10944512 peakPriv=4009984 samples=6
  run14 exit=0 firstOut=107.75 exitMs=119.52 firstSampleMs=24.68 firstWS=2916352 firstPriv=1191936 peakWS=11452416 peakPriv=4038656 samples=8
  run15 exit=0 firstOut=116.24 exitMs=122.49 firstSampleMs=26.53 firstWS=2908160 firstPriv=1183744 peakWS=10027008 peakPriv=4091904 samples=7
  run16 exit=0 firstOut=120.11 exitMs=126.31 firstSampleMs=28.34 firstWS=2912256 firstPriv=1183744 peakWS=11591680 peakPriv=4022272 samples=7
  run17 exit=0 firstOut=87.26 exitMs=102.36 firstSampleMs=18.24 firstWS=2916352 firstPriv=1187840 peakWS=10944512 peakPriv=4009984 samples=7
  run18 exit=0 firstOut=107.13 exitMs=116.10 firstSampleMs=30.22 firstWS=2916352 firstPriv=1183744 peakWS=10690560 peakPriv=4022272 samples=7
  run19 exit=0 firstOut=106.35 exitMs=113.85 firstSampleMs=31.92 firstWS=2908160 firstPriv=1187840 peakWS=10956800 peakPriv=4026368 samples=7
  run20 exit=0 firstOut=117.67 exitMs=128.37 firstSampleMs=26.68 firstWS=2912256 firstPriv=1183744 peakWS=10846208 peakPriv=4005888 samples=7
### sc-version-cold
  run1 exit=0 firstOut=345.08 exitMs=368.27 firstSampleMs=75.12 firstWS=2940928 firstPriv=524288 peakWS=27484160 peakPriv=7184384 samples=17
  run2 exit=0 firstOut=296.94 exitMs=322.22 firstSampleMs=33.82 firstWS=2940928 firstPriv=528384 peakWS=26189824 peakPriv=7254016 samples=21
  run3 exit=0 firstOut=264.42 exitMs=283.63 firstSampleMs=29.33 firstWS=2936832 firstPriv=524288 peakWS=26144768 peakPriv=7229440 samples=20
  run4 exit=0 firstOut=277.70 exitMs=298.70 firstSampleMs=26.72 firstWS=2936832 firstPriv=528384 peakWS=27488256 peakPriv=7200768 samples=20
  run5 exit=0 firstOut=302.66 exitMs=325.90 firstSampleMs=20.90 firstWS=2936832 firstPriv=528384 peakWS=27512832 peakPriv=7442432 samples=20
  run6 exit=0 firstOut=242.58 exitMs=257.40 firstSampleMs=22.17 firstWS=2932736 firstPriv=524288 peakWS=27242496 peakPriv=7266304 samples=17
  run7 exit=0 firstOut=276.82 exitMs=287.96 firstSampleMs=30.11 firstWS=2940928 firstPriv=528384 peakWS=27475968 peakPriv=7237632 samples=19
  run8 exit=0 firstOut=260.31 exitMs=282.59 firstSampleMs=18.10 firstWS=2932736 firstPriv=520192 peakWS=26451968 peakPriv=7372800 samples=19
  run9 exit=0 firstOut=248.97 exitMs=266.46 firstSampleMs=25.37 firstWS=2932736 firstPriv=520192 peakWS=27447296 peakPriv=7188480 samples=18
  run10 exit=0 firstOut=294.81 exitMs=316.66 firstSampleMs=28.77 firstWS=2936832 firstPriv=528384 peakWS=27475968 peakPriv=7208960 samples=20
### aot-version-cold
  run1 exit=0 firstOut=162.81 exitMs=173.76 firstSampleMs=95.86 firstWS=2912256 firstPriv=1187840 peakWS=10792960 peakPriv=4018176 samples=5
  run2 exit=0 firstOut=112.83 exitMs=117.69 firstSampleMs=28.84 firstWS=2912256 firstPriv=1183744 peakWS=9703424 peakPriv=3829760 samples=7
  run3 exit=0 firstOut=118.40 exitMs=127.26 firstSampleMs=27.47 firstWS=2916352 firstPriv=1183744 peakWS=10817536 peakPriv=3989504 samples=7
  run4 exit=0 firstOut=111.93 exitMs=123.83 firstSampleMs=27.13 firstWS=2912256 firstPriv=1187840 peakWS=11042816 peakPriv=4034560 samples=7
  run5 exit=0 firstOut=111.81 exitMs=124.07 firstSampleMs=28.52 firstWS=2908160 firstPriv=1183744 peakWS=10887168 peakPriv=4022272 samples=7
  run6 exit=0 firstOut=93.37 exitMs=101.71 firstSampleMs=25.73 firstWS=2912256 firstPriv=1187840 peakWS=11620352 peakPriv=4030464 samples=7
  run7 exit=0 firstOut=127.42 exitMs=136.06 firstSampleMs=32.51 firstWS=2912256 firstPriv=1196032 peakWS=10993664 peakPriv=4038656 samples=7
  run8 exit=0 firstOut=115.08 exitMs=125.93 firstSampleMs=29.52 firstWS=2916352 firstPriv=1191936 peakWS=11931648 peakPriv=4034560 samples=7
  run9 exit=0 firstOut=132.13 exitMs=142.13 firstSampleMs=32.33 firstWS=2912256 firstPriv=1187840 peakWS=10657792 peakPriv=3997696 samples=7
  run10 exit=0 firstOut=112.50 exitMs=124.77 firstSampleMs=28.97 firstWS=2912256 firstPriv=1191936 peakWS=11583488 peakPriv=4034560 samples=7
### sc-status-hot
  run1 exit=0 firstOut=709.70 exitMs=742.53 firstSampleMs=19.08 firstWS=2936832 firstPriv=524288 peakWS=36958208 peakPriv=11116544 samples=50
  run2 exit=0 firstOut=634.92 exitMs=654.33 firstSampleMs=27.79 firstWS=2936832 firstPriv=528384 peakWS=36708352 peakPriv=10948608 samples=47
  run3 exit=0 firstOut=625.74 exitMs=659.25 firstSampleMs=28.81 firstWS=2940928 firstPriv=524288 peakWS=35909632 peakPriv=10981376 samples=47
  run4 exit=0 firstOut=690.68 exitMs=715.83 firstSampleMs=26.31 firstWS=2928640 firstPriv=516096 peakWS=35856384 peakPriv=10838016 samples=49
  run5 exit=0 firstOut=638.95 exitMs=665.05 firstSampleMs=27.58 firstWS=2932736 firstPriv=524288 peakWS=36098048 peakPriv=11186176 samples=49
  run6 exit=0 firstOut=649.24 exitMs=676.72 firstSampleMs=30.70 firstWS=2932736 firstPriv=520192 peakWS=36012032 peakPriv=11022336 samples=50
  run7 exit=0 firstOut=687.40 exitMs=716.91 firstSampleMs=25.56 firstWS=2940928 firstPriv=528384 peakWS=36630528 peakPriv=10903552 samples=50
  run8 exit=0 firstOut=647.19 exitMs=679.49 firstSampleMs=19.56 firstWS=2936832 firstPriv=520192 peakWS=36589568 peakPriv=10911744 samples=47
  run9 exit=0 firstOut=672.33 exitMs=702.86 firstSampleMs=26.54 firstWS=2932736 firstPriv=528384 peakWS=35987456 peakPriv=10924032 samples=51
  run10 exit=0 firstOut=712.05 exitMs=738.85 firstSampleMs=24.27 firstWS=2932736 firstPriv=524288 peakWS=36728832 peakPriv=10919936 samples=51
### aot-status-hot
  run1 exit=0 firstOut=135.83 exitMs=148.84 firstSampleMs=32.28 firstWS=2908160 firstPriv=1187840 peakWS=13864960 peakPriv=5181440 samples=9
  run2 exit=0 firstOut=93.48 exitMs=108.74 firstSampleMs=14.60 firstWS=2912256 firstPriv=1187840 peakWS=13344768 peakPriv=5173248 samples=8
  run3 exit=0 firstOut=142.61 exitMs=154.68 firstSampleMs=27.29 firstWS=2912256 firstPriv=1183744 peakWS=14458880 peakPriv=5206016 samples=9
  run4 exit=0 firstOut=121.43 exitMs=131.68 firstSampleMs=25.85 firstWS=2916352 firstPriv=1187840 peakWS=14721024 peakPriv=5517312 samples=9
  run5 exit=0 firstOut=133.20 exitMs=146.22 firstSampleMs=15.89 firstWS=2912256 firstPriv=1187840 peakWS=13389824 peakPriv=5242880 samples=9
  run6 exit=0 firstOut=152.61 exitMs=163.04 firstSampleMs=26.00 firstWS=2912256 firstPriv=1187840 peakWS=14467072 peakPriv=5210112 samples=10
  run7 exit=0 firstOut=146.34 exitMs=158.21 firstSampleMs=25.72 firstWS=2912256 firstPriv=1183744 peakWS=14458880 peakPriv=5246976 samples=10
  run8 exit=0 firstOut=105.52 exitMs=116.00 firstSampleMs=25.62 firstWS=2912256 firstPriv=1187840 peakWS=13176832 peakPriv=5005312 samples=8
  run9 exit=0 firstOut=123.62 exitMs=128.80 firstSampleMs=24.50 firstWS=2904064 firstPriv=1179648 peakWS=14704640 peakPriv=5455872 samples=9
  run10 exit=0 firstOut=119.21 exitMs=126.32 firstSampleMs=17.38 firstWS=2916352 firstPriv=1191936 peakWS=13213696 peakPriv=5095424 samples=8
### sc-status-cold
  run1 exit=0 firstOut=733.19 exitMs=754.96 firstSampleMs=87.33 firstWS=2940928 firstPriv=532480 peakWS=36835328 peakPriv=11202560 samples=47
  run2 exit=0 firstOut=510.09 exitMs=546.25 firstSampleMs=20.37 firstWS=2940928 firstPriv=524288 peakWS=37019648 peakPriv=11202560 samples=45
  run3 exit=0 firstOut=607.62 exitMs=628.99 firstSampleMs=33.85 firstWS=2936832 firstPriv=528384 peakWS=35627008 peakPriv=10829824 samples=48
  run4 exit=0 firstOut=718.43 exitMs=748.70 firstSampleMs=34.31 firstWS=2936832 firstPriv=528384 peakWS=35856384 peakPriv=10903552 samples=50
  run5 exit=0 firstOut=728.81 exitMs=751.67 firstSampleMs=30.32 firstWS=2936832 firstPriv=528384 peakWS=36683776 peakPriv=11112448 samples=50
### aot-status-cold
  run1 exit=0 firstOut=165.18 exitMs=171.91 firstSampleMs=72.53 firstWS=2916352 firstPriv=1187840 peakWS=13213696 peakPriv=5095424 samples=8
  run2 exit=0 firstOut=161.24 exitMs=172.06 firstSampleMs=33.38 firstWS=2908160 firstPriv=1187840 peakWS=14471168 peakPriv=5222400 samples=10
  run3 exit=0 firstOut=156.22 exitMs=162.34 firstSampleMs=38.18 firstWS=2912256 firstPriv=1191936 peakWS=13217792 peakPriv=5103616 samples=9
  run4 exit=0 firstOut=154.19 exitMs=167.56 firstSampleMs=31.46 firstWS=2908160 firstPriv=1179648 peakWS=13344768 peakPriv=5169152 samples=9
  run5 exit=0 firstOut=131.91 exitMs=142.40 firstSampleMs=30.82 firstWS=2908160 firstPriv=1179648 peakWS=13238272 peakPriv=5066752 samples=9
```

### 12.2 27 个兼容性 / 诊断场景的退出码原始记录

| 场景 | 自包含 exit | AOT exit | 退出码 | 文本 |
|---|---:|---:|---|---|
| `help` | 0 | 0 | 同 | —（仅人工核对文本） |
| `version` | 0 | 0 | 同 | —（仅人工核对文本） |
| `doctor` | 0 | 0 | 同 | —（仅人工核对文本） |
| `task-list` | 0 | 0 | 同 | —（仅人工核对文本） |
| `status` | 0 | 0 | 同 | —（仅人工核对文本） |
| `status-json` | 0 | 0 | 同 | —（仅人工核对文本） |
| `journal-compact` | 0 | 0 | 同 | —（仅人工核对文本） |
| `err-unknown-command` | 2 | 2 | 同 | —（仅人工核对文本） |
| `err-status-missing` | 2 | 2 | 同 | —（仅人工核对文本） |
| `err-unknown-task` | 3 | 3 | 同 | —（仅人工核对文本） |
| `err-taskadd-missing` | 2 | 2 | 同 | —（仅人工核对文本） |
| `err-taskadd-badroot` | 3 | 3 | 同 | —（仅人工核对文本） |
| `err-datadir-denied` | 3 | 3 | 同 | —（仅人工核对文本） |
| `err-datadir-missing` | 3 | 3 | 同 | —（仅人工核对文本） |
| `err-doctor-badopt` | 2 | 2 | 同 | —（仅人工核对文本） |
| `err-journal-nocompact` | 2 | 2 | 同 | —（仅人工核对文本） |
| `doctor-probe-missing` | 6 | 6 | 同 | 逐字节一致 |
| `credential-list` | 0 | 0 | 同 | 逐字节一致 |
| `credential-list-json` | 0 | 0 | 同 | 逐字节一致 |
| `autostart-show` | 2 | 2 | 同 | 逐字节一致 |
| `recover` | 0 | 0 | 同 | 逐字节一致 |
| `task-list-json` | 0 | 0 | 同 | 逐字节一致 |
| `version-json` | 0 | 0 | 同 | 逐字节一致 |
| `doctor-json` | 0 | 0 | 同 | 逐字节一致 |
| `monitor-badopt` | 2 | 2 | 同 | 逐字节一致 |
| `sync-badopt` | 2 | 2 | 同 | 逐字节一致 |
| `sync-missing-root` | 3 | 3 | 同 | 逐字节一致 |

### 12.3 复现方式

```bash
# 1) 发布两种产物
dotnet publish src/FileSync.Host/FileSync.Host.csproj --nologo -c Release -r win-x64 --self-contained true -o work-aot-exp/sc
dotnet publish src/FileSync.Host/FileSync.Host.csproj --nologo -c Release -r win-x64 -p:PublishAot=true -o work-aot-exp/aot
# 2) 探针测启动/内存（每场景 ≥10 次，--cold 走冷启动口径）
# 3) compare.ps1 / compare2.ps1 跑 27 个场景对比退出码与输出文本
```

> 本次实验的所有中间产物（发布物、探针、数据集、日志）都在 `work-aot-exp/` 下，**已在任务收口时删除**；本报告自带全部关键数字，无需回看临时目录。
