# 实验：非管理员权限下的 USN Journal 实测与 USN 定位

> 目的：回答 X1「非管理员下 USN 全部读失败 —— 到底是权限不足，还是卷不支持」，
> 并据此把 USN 从「阶段 3 的增量方案」收紧为「**有权限才启用的加速器**」。
> 规范依据：`docs/优化方案-USN与内存.md`（USN 只服务于本地 NTFS 增量发现；读取失败或权限不足时立即失去增量可信度并触发对账）、
> `docs/v3-低内存存储与扫描架构.md`；任务卡 `docs/任务计划.md` T3.2 / X1。
> 只记录观察与命令，**不改任何规范语义**。

## 1. 环境

| 项 | 值 |
|---|---|
| 时间 | 2026-12-15 |
| 系统 | Windows 11 家庭中文版，`10.0.26300`，AMD64 |
| 卷 | `C:`、`E:`，均为 NTFS |
| 会话权限 | 普通用户 `QFZ`，**非管理员**（`net session` 失败，未提权、无 UAC） |
| 工具 | 单文件探针（`dotnet run probe.cs`，.NET 11 SDK），跑完即删，未入库 |

## 2. 实测矩阵（非管理员）

| # | 句柄 | 调用 | 结果 |
|---|---|---|---|
| 1 | 卷 `\\.\C:`，`GENERIC_READ` | `CreateFileW` | **失败 win32=5（ERROR_ACCESS_DENIED）**；`\\.\E:` 同 |
| 2 | 卷 `\\.\C:`，`FILE_READ_ATTRIBUTES`（**现有探测器 `EndpointCapabilityProbe.ReadUsnJournal` 的写法**） | `CreateFileW` + 三个 FSCTL | 句柄打开成功，但 `QUERY` / `READ` / `ENUM` **一律 win32=1（ERROR_INVALID_FUNCTION）** |
| 3 | 目录 `E:\code\filesync`，`GENERIC_READ` + `FILE_FLAG_BACKUP_SEMANTICS` | `FSCTL_QUERY_USN_JOURNAL`（`0x000900F4`） | **成功**，返回 80 字节 `USN_JOURNAL_DATA_V2`：`JournalId=0x1DA784888182A26`、`FirstUsn=1048576000`、`NextUsn=1088076536`、`LowestValidUsn=0`、`MaxUsn=17592185978880`、`MaximumSize=33554432`、`AllocationDelta=8388608` |
| 4 | 同 3 | `FSCTL_READ_USN_JOURNAL`（`0x000900BB`，36 字节请求头，`MinMajorVersion=2` / `MaxMajorVersion=3`） | **失败 win32=5** |
| 5 | 同 3 | `FSCTL_ENUM_USN_DATA`（`0x000900B3`，`StartFileReferenceNumber=0`、`LowUsn=0`、`HighUsn=MaxValue`） | **失败 win32=5** |
| 6 | 目录 `C:\Windows\Temp` | 同 3 / 4 / 5 | 同结论：`JournalId=0x1D8EC1AE6620ED2`，`READ` / `ENUM` 均 win32=5 |

**读法**：

- 非管理员**能**拿到日志的元数据（JournalId / NextUsn / 容量），**但一条记录都读不到**（READ / ENUM 都是 5）。
- 想拿记录，**必须**打开卷句柄 `\\.\X:` 且带 `GENERIC_READ` —— 这一步在非管理员下直接被拒（#1）。
  卷设备的 ACL 只给 Administrators / SYSTEM，改它本身就要管理员。
- 现有能力探测器（#2）在非管理员下报「不可用」是**正确**的结论，只是它的证据文字
  「可能是权限不足，也可能是卷不支持」分不清原因 —— 本实验把原因钉死为**权限不足**（两卷都是 NTFS，
  且元数据可读，说明卷支持 USN，只是读不到记录）。

## 3. 复现命令

在任意**非管理员**终端里（不要提权）新建 `probe.cs`，`dotnet run probe.cs` 即可复现本表：

```csharp
using System.Runtime.InteropServices;

static class P
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string n, uint acc, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, byte[]? inBuf, int inLen, byte[] outBuf, int outLen, out int ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    const uint SHARE = 7, OPEN_EXISTING = 3, BACKUP = 0x02000000;
    const uint QUERY = 0x000900F4, READ = 0x000900BB, ENUM = 0x000900B3;
    static readonly IntPtr INV = new IntPtr(-1);

    static void Main()
    {
        var bs = ((char)92).ToString();
        // #1 卷句柄 + GENERIC_READ → 期望 win32=5
        var vol = CreateFileW(bs + bs + "." + bs + "C:", 0x80000000, SHARE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        Console.WriteLine($"#1 卷句柄 GENERIC_READ -> {(vol == INV ? "FAIL win32=" + Marshal.GetLastWin32Error() : "OK")}");
        if (vol != INV) CloseHandle(vol);

        // #2 卷句柄 + FILE_READ_ATTRIBUTES（现有探测器写法）→ 期望三个 FSCTL 都 win32=1
        var h2 = CreateFileW(bs + bs + "." + bs + "C:", 0x80, SHARE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h2 != INV)
        {
            var buf = new byte[128];
            DeviceIoControl(h2, QUERY, null, 0, buf, buf.Length, out _, IntPtr.Zero);
            Console.WriteLine($"#2 QUERY -> win32={Marshal.GetLastWin32Error()}");
            DeviceIoControl(h2, READ, null, 0, buf, buf.Length, out _, IntPtr.Zero);
            Console.WriteLine($"#2 READ(空输入) -> win32={Marshal.GetLastWin32Error()}");
            CloseHandle(h2);
        }

        // #3~#5 目录句柄：QUERY 成功；READ / ENUM 失败 win32=5
        var dh = CreateFileW("E:/code/filesync".Replace('/', (char)92), 0x80000000, SHARE, IntPtr.Zero, OPEN_EXISTING, BACKUP, IntPtr.Zero);
        if (dh == INV) { Console.WriteLine($"目录句柄打开失败 win32={Marshal.GetLastWin32Error()}"); return; }
        var q = new byte[1024];
        if (DeviceIoControl(dh, QUERY, null, 0, q, q.Length, out var qr, IntPtr.Zero))
            Console.WriteLine($"#3 QUERY ok bytes={qr} JournalId=0x{BitConverter.ToInt64(q, 0):X16} " +
                              $"FirstUsn={BitConverter.ToInt64(q, 8)} NextUsn={BitConverter.ToInt64(q, 16)}");
        var req = new byte[36];
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(req, 8);
        BitConverter.GetBytes((ushort)2).CopyTo(req, 32);
        BitConverter.GetBytes((ushort)3).CopyTo(req, 34);
        var o = new byte[65536];
        DeviceIoControl(dh, READ, req, req.Length, o, o.Length, out _, IntPtr.Zero);
        Console.WriteLine($"#4 READ -> win32={Marshal.GetLastWin32Error()}");
        var en = new byte[24];
        BitConverter.GetBytes(long.MaxValue).CopyTo(en, 16);
        DeviceIoControl(dh, ENUM, en, en.Length, o, o.Length, out _, IntPtr.Zero);
        Console.WriteLine($"#5 ENUM -> win32={Marshal.GetLastWin32Error()}");
        CloseHandle(dh);
    }
}
```

> 探针是**临时文件**，本实验结束后已删除；上面代码即全部内容（约 50 行）。
> 需要 `dotnet` SDK（仓库 `global.json` 钉的 11.0.101 即可）。

## 4. 结论

1. **读 USN 记录必须管理员**（非管理员 → win32=5）。只有 `FSCTL_QUERY_USN_JOURNAL`
   元数据能在普通用户下读到，**不构成增量能力**（拿不到记录就不知道任何变化）。
2. X1 原来的「无法区分权限不足与卷不支持」**已由本实验回答**：是**权限不足**。
   `C:` / `E:` 都是 NTFS，元数据可读，日志存在；只是记录读不出来。
3. 因此 USN 的定位收紧为：**有权限才启用的加速器**（opt-in），不是任何功能或门禁的前提。
   - **默认路径**：FSW（`ReadDirectoryChangesW`，已实现，免管理员）+ 周期全量对账（完整指纹驱动，
     不靠目录 mtime）。USN 读不到时**功能等价**，只是更慢。
   - **有权限时**：能力探测把 `EndpointCapabilities.UsnJournal` 置上 → `CapabilityPolicy`
     放行 `EndpointBehavior.IncrementalScan`；读不到时按现状降级为「只能全量扫描」。
   - 这条正好与规范原文一致（读取失败或权限不足 → 立即失去增量可信度并触发对账），
     **不需要改任何规范语义**。
4. `IncrementalUsn` 至今只在 `ScanEpoch` 枚举里存在（无任何代码产出它）。在 USN 增量实现之前，
   这一枚举值**保持不产出**，不得用「探测报告里有 USN」当作增量已启用的依据。

## 5. 影响到的任务与状态

| 项 | 原状态 | 本实验之后 |
|---|---|---|
| **X1**（管理员复跑 `endpoint` 复测 USN） | ⬜ 阻塞阶段 2 前的判断 | 🟡 非管理员侧已实测并定位（本实验）；**管理员下的记录可读性仍未取证**，但已不再是阶段 2/3 的门槛 |
| **T3.2**（USN 增量） | ⬜ | 🟡 定位为**可选加速器**：降级分支（读不到 → 完整遍历）已有实测证据；增量分支等有管理员会话时再做 |
| **T3.5**（F13 丢事件收敛） | 🟡（USN Journal 重建那一路待 T3.2） | 门禁只依赖「事件丢失 → 置脏 → 收敛」，与 USN 无关；USN Journal 重建那一路随 T3.2 一起变成可选 |
| **G3 门禁** | 只点亮「事件队列溢出 / 事件全丢」两条 | 不变（USN 不是 G3 的前置） |

## 6. 没做的事 / 未取证

- **管理员下的 USN 行为未取证**：记录能否真读出来（`FSCTL_READ_USN_JOURNAL` 返回记录）、
  `NextUsn` 推进、JournalId 改变（重建/回绕）的边界。要管理员会话（X1 仍挂 🟡）或者
  GitHub Actions 的 `windows-latest`（默认管理员）跑一条「提升才执行、否则跳过」的用例。
- **没有实现任何 USN 读取代码**：本实验只有一次性探针（已删）；产品代码本刀一个字节没动。
- **没有做服务化**：把 USN 读取放进 LocalSystem 服务（安装时一次 UAC，之后普通用户可用）
  是**产品形态决策**（多一个服务 + 安装步骤），归 T5.4 打包与发布的待决清单，
  不该在 T3.2 里顺手决定。
- **没有改 `docs/` 下任何规范**（含 `docs/已知限制.md` §6.1 的「未取证」措辞）——
  需要监督者动手。
