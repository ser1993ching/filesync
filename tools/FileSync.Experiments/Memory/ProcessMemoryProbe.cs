using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FileSync.Experiments.Memory;

/// <summary>
/// 一个采样点的进程内存指标（六口径）。
///
/// 口径定义（与 docs/v3-测试策略与可靠性验收.md §4、docs/v3-低内存存储与扫描架构.md §5 一致）：
/// <list type="bullet">
/// <item><see cref="ManagedHeapBytes"/>：托管堆当前占用（GC.GetTotalMemory(false)，含未回收垃圾）。
/// 另有 <see cref="LiveManagedHeapBytes"/> 是强制完整 GC 后的存活量。</item>
/// <item><see cref="WorkingSetBytes"/>：进程工作集（驻留物理内存，含托管堆、原生堆、映射文件、驱动页）。</item>
/// <item><see cref="PrivateBytesBytes"/>：进程私有提交（Private Bytes / Commit Charge）。</item>
/// <item><see cref="NonManagedPrivateBytes"/>：**非托管私有内存**（派生口径）=
/// <see cref="PrivateBytesBytes"/> − <see cref="GcTotalCommittedBytes"/>，
/// 覆盖原生堆、线程栈、JIT 代码页、映射文件等一切非托管占用。</item>
/// <item><see cref="HandleCount"/> / <see cref="ThreadCount"/>：句柄数与线程数（线程栈不在 Working Set 统计口径里，
/// 但会体现在 Private Bytes 上）。</item>
/// <item><see cref="TotalAllocatedBytes"/> / <see cref="TotalPauseDuration"/>：累计托管分配量与 GC 暂停总时长。</item>
/// </list>
/// </summary>
/// <param name="Timestamp">采样时刻。</param>
/// <param name="ManagedHeapBytes">托管堆当前占用（含未回收垃圾）。</param>
/// <param name="LiveManagedHeapBytes">强制完整 GC 后的存活托管堆；未做强制 GC 的采样点为 -1。</param>
/// <param name="WorkingSetBytes">进程工作集字节数。</param>
/// <param name="PeakWorkingSetBytes">进程工作集峰值（由系统维护，比采样更准）。</param>
/// <param name="PrivateBytesBytes">进程私有提交字节数。</param>
/// <param name="NonManagedPrivateBytes">非托管私有内存（私有提交 − GC 已提交）。</param>
/// <param name="GcTotalCommittedBytes">GC 已提交字节数（GCMemoryInfo）。</param>
/// <param name="GcHeapSizeBytes">GC 堆大小（GCMemoryInfo）。</param>
/// <param name="NativeHeapCount">进程内原生堆个数。</param>
/// <param name="HandleCount">句柄数。</param>
/// <param name="ThreadCount">线程数。</param>
/// <param name="TotalAllocatedBytes">进程启动以来的累计托管分配字节数。</param>
/// <param name="TotalPauseDuration">进程启动以来的 GC 累计暂停时长。</param>
/// <param name="Gen0Collections">Gen0 回收次数。</param>
/// <param name="Gen1Collections">Gen1 回收次数。</param>
/// <param name="Gen2Collections">Gen2 回收次数。</param>
public sealed record ProcessMemorySample(
    DateTimeOffset Timestamp,
    long ManagedHeapBytes,
    long LiveManagedHeapBytes,
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    long PrivateBytesBytes,
    long NonManagedPrivateBytes,
    long GcTotalCommittedBytes,
    long GcHeapSizeBytes,
    int NativeHeapCount,
    int HandleCount,
    int ThreadCount,
    long TotalAllocatedBytes,
    TimeSpan TotalPauseDuration,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections);

/// <summary>
/// 进程内存采样器。
///
/// **为什么单独起进程测**：验收口径是「引擎稳态 &lt; 40 MB、普通同步峰值 &lt; 50 MB」。
/// 如果在测试宿主（testhost）里测，测试框架本身就占几十 MB，测出来的数字没法归因到引擎。
/// 因此测量作业跑在**独立进程**里，进程里除了引擎没有别的东西。
///
/// 采样用后台定时器按固定间隔取点；峰值另外用系统的 PeakWorkingSetSize 交叉验证
/// （系统峰值不会因为采样间隔而漏掉尖峰）。
///
/// ### 量具零扰动（Card N，2026-12-16）
///
/// 采样器读的是**自己所在的进程**，所以每一步都不能抬高被测量：
/// <list type="bullet">
/// <item>内存计数走 <c>GetCurrentProcess()</c> 伪句柄（见 <see cref="ProcessMemoryProbe.GetProcessMemoryInfo"/>），
/// 不开句柄、不建 <c>Process</c> 对象；</item>
/// <item>句柄数走 <c>GetProcessHandleCount</c>（单次核调用），不走 <c>Process.HandleCount</c>
/// （后者要新开一个进程句柄，读一次抬高一次，且漏 Dispose 时只增不减）；</item>
/// <item>线程数走 <c>GetProcessThreadCount</c>（Toolhelp32 快照），不走 <c>Process.Threads</c>
/// （后者每次枚举全系统进程，实测把私有提交抬高 ~5 MB，而峰值工作集一旦被抬高就永远记住）。</item>
/// </list>
/// </summary>
public sealed class ProcessMemorySampler : IDisposable
{
    private readonly Process _process;
    private readonly System.Threading.Timer _timer;
    private readonly List<ProcessMemorySample> _samples = [];
    private readonly Lock _gate = new();
    private int _sampleCounter;
    private int _lastThreadCount;
    private bool _disposed;

    /// <summary>采样间隔（毫秒）。</summary>
    public int IntervalMilliseconds { get; }

    /// <summary>
    /// 线程数每隔多少个采样点刷新一次。
    ///
    /// 读线程数要走 <c>Process.Threads</c>，它内部要枚举**全系统**的进程信息，
    /// 每次都会申请一块不小的原生缓冲区；采样太频繁时这块缓冲区会把进程自身的
    /// 私有提交顶上去（实测约 5 MB），那就是**量具自己把被测量抬高了**。
    /// 线程数变化很慢，按秒刷新足够。
    ///
    /// 节流之外还有一层限制：即便节流，<c>Process.Threads</c> 本身就会抬高工作集，
    /// 而抬高后的峰值会被 <c>PeakWorkingSetSize</c> **永久记住**，等于量具给被测进程记了一笔假账。
    /// 因此**线程数也改走纯核调用**（<see cref="ProcessMemoryProbe.GetThreadCount"/>，Toolhelp32 快照）；
    /// 保留 <see cref="ThreadSampleEvery"/> 只是不想在每个采样点都建一次快照。
    /// </summary>
    public int ThreadSampleEvery { get; }

    public ProcessMemorySampler(int intervalMilliseconds = 100, int threadSampleEvery = 10)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalMilliseconds, 10);
        ArgumentOutOfRangeException.ThrowIfLessThan(threadSampleEvery, 1);

        IntervalMilliseconds = intervalMilliseconds;
        ThreadSampleEvery = threadSampleEvery;
        _process = Process.GetCurrentProcess();
        _timer = new Timer(
            _ => SafeSample(),
            state: null,
            TimeSpan.FromMilliseconds(intervalMilliseconds),
            TimeSpan.FromMilliseconds(intervalMilliseconds));
    }

    /// <summary>已采集的样本（按时间顺序）。</summary>
    public IReadOnlyList<ProcessMemorySample> Samples
    {
        get
        {
            lock (_gate)
            {
                return _samples.ToArray();
            }
        }
    }

    /// <summary>取一个即时样本（不强制 GC）。</summary>
    ///
    /// ### 工作集与峰值必须来自**同一次**读取（Card M §5）
    ///
    /// 旧实现先 <c>_process.Refresh()</c>（.NET 自己走一遍 ProcessMemoryInfo）再单独调
    /// <c>GetProcessMemoryInfo()</c> —— 那是**两次读取**，中间隔着几百微秒到几毫秒。
    /// 全量并行跑测试时（别的测试线程在疯狂建/销毁线程与句柄），进程工作集在一次回升里
    /// 被两次读到，于是偶尔出现 <c>PeakWorkingSetSize &lt; WorkingSetSize</c>，
    /// 实测 1/15 轮把 <c>MemoryAcceptanceToolTests</c> 弄红（见 work-night-exec/REPORT-flake-1700.md §3）。
    ///
    /// 现在**只读一次** <c>GetProcessMemoryInfo</c>：Windows 在同一个 PROCESS_MEMORY_COUNTERS_EX
    /// 里同时给出 <c>WorkingSetSize</c> 与 <c>PeakWorkingSetSize</c>，两者同源同刻，
    /// <c>Peak ≥ Current</c> 在该结构里恒成立。原来那次 <c>_process.Refresh()</c> 已经删掉，
    /// 它的唯一作用就是把「当前工作集」再读一遍（而那个值这里根本不用）。
    ///
    /// 为什么**不**改成「允许负向抖动 / Peak ≥ Current − 1MB」：那是把量具的缺陷
    /// 写进断言去迁就它，真实的工作集回落的缺口会被一起放过。
    /// </summary>
    public ProcessMemorySample Sample()
    {
        // 单次快照：WorkingSetSize 与 PeakWorkingSetSize 出自同一次系统调用（见方法注释）。
        // **不要**在这里插 _process.Refresh() 或第二个 Process.Memory 读数。
        var info = ProcessMemoryProbe.GetProcessMemoryInfo();
        var gc = GC.GetGCMemoryInfo();
        var privateBytes = (long)info.PagefileUsage;

        // 线程数按固定节流刷新（见 <see cref="ThreadSampleEvery"/>）；第一次一定采。
        // 用纯核调用（Toolhelp32 快照），不用 Process.Threads：后者每次枚举全系统进程、
        // 分配原生缓冲区，把量具自己的工作集顶上去，而峰值一旦抬高就被系统永久记住。
        var counter = Interlocked.Increment(ref _sampleCounter);
        if (counter == 1 || counter % ThreadSampleEvery == 0)
        {
            _lastThreadCount = ProcessMemoryProbe.GetThreadCount();
        }

        return new ProcessMemorySample(
            DateTimeOffset.UtcNow,
            GC.GetTotalMemory(forceFullCollection: false),
            -1,
            (long)info.WorkingSetSize,
            (long)info.PeakWorkingSetSize,
            privateBytes,
            Math.Max(0, privateBytes - gc.TotalCommittedBytes),
            gc.TotalCommittedBytes,
            gc.HeapSizeBytes,
            NativeHeapProbe.GetNativeHeapCount(),
            ProcessMemoryProbe.GetHandleCount(),
            _lastThreadCount,
            GC.GetTotalAllocatedBytes(precise: false),
            GC.GetTotalPauseDuration(),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2));
    }

    /// <summary>强制一次完整 GC 后的存活托管堆（真实常驻量口径）。</summary>
    public static long MeasureLiveManagedHeap()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        return GC.GetTotalMemory(forceFullCollection: false);
    }

    private void SafeSample()
    {
        try
        {
            // 采样与入列在同一把锁里：否则两次回调重叠时，
            // 列表顺序会和时间戳顺序不一致（时间戳是在采样时取的）。
            lock (_gate)
            {
                _samples.Add(Sample());
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                      or System.ComponentModel.Win32Exception
                                      or DllNotFoundException
                                      or EntryPointNotFoundException)
        {
            // 采样失败绝不能让测量进程崩掉：丢一个采样点比整个作业失败强。
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Dispose();
        _process.Dispose();
    }
}

/// <summary>
/// <c>GetProcessMemoryInfo</c> 的薄封装（psapi.dll）。
/// </summary>
public static class ProcessMemoryProbe
{
    /// <summary>PROCESS_MEMORY_COUNTERS_EX。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessMemoryCountersEx
    {
        public uint Cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(
        IntPtr process,
        ref ProcessMemoryCountersEx counters,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>
    /// 取本进程的内存计数。
    ///
    /// ### 用伪句柄，不要用 <c>Process.Handle</c>
    ///
    /// 旧实现传的是 <c>Process.GetCurrentProcess().Handle</c>：那会**新开一个指向自己的句柄**，
    /// 用完还得靠 <c>Process</c> 的终结器/Dispose 关。量具为了读数而使自己的句柄数上下浮动，
    /// 这本身就是「测量扰动」；更糟的是在 <c>ProcessMemorySampler.Sample()</c> 里每次采样都漏一个
    /// 未 Dispose 的 <c>Process</c> 对象（<c>_process.HandleCount</c> 走的是同一个句柄），
    /// 句柄与终结器队列会随采样次数增长 —— 测量作业跑得越久，量具抬得越高。
    ///
    /// Windows 的 <c>GetCurrentProcess()</c> 返回的是伪句柄 <c>(HANDLE)-1</c>，
    /// **不需要关闭、不占句柄表**，语义上就是「本进程」，用它读数不会扰动被测量。
    /// </summary>
    public static ProcessMemoryCountersEx GetProcessMemoryInfo()
    {
        var counters = new ProcessMemoryCountersEx
        {
            Cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>(),
        };

        if (!GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Cb))
        {
            throw new InvalidOperationException(
                $"GetProcessMemoryInfo 失败，Win32 错误码 {Marshal.GetLastWin32Error()}。");
        }

        return counters;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint handleCount);

    /// <summary>
    /// 本进程当前句柄数（<c>GetProcessHandleCount</c>）。
    ///
    /// **不要换成 <c>Process.HandleCount</c>**：那个属性为了读数会先开一个指向自己的进程句柄，
    /// 读完再关；如果有任何一处漏调 Dispose，量出来的句柄数就是「真实值 + 泄漏量」。
    /// 采样器每采一次就抬一次，几百个采样点下来量具自己就能把指标顶起来。
    /// 伪句柄单次核调用不会动句柄表，读多少次都一样。
    /// </summary>
    public static int GetHandleCount()
    {
        if (!GetProcessHandleCount(GetCurrentProcess(), out var count))
        {
            throw new InvalidOperationException(
                $"GetProcessHandleCount 失败，Win32 错误码 {Marshal.GetLastWin32Error()}。");
        }

        return (int)count;
    }

    private const uint Th32csSnapThread = 0x00000004;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadEntry32
    {
        public uint DwSize;
        public uint CntUsage;
        public uint Th32ThreadId;
        public uint Th32OwnerProcessId;
        public int TpBasePri;
        public int TpDeltaPri;
        public uint DwFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Thread32First(IntPtr snapshot, ref ThreadEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Thread32Next(IntPtr snapshot, ref ThreadEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    /// <summary>
    /// 本进程的线程数（Toolhelp32 线程快照，数 <c>th32OwnerProcessId == 本进程</c> 的项）。
    ///
    /// **不要换成 <c>Process.Threads.Count</c>**：那个属性每次都要枚举**全系统**进程，
    /// 分配原生缓冲区（实测把私有提交抬高约 5 MB）。因为采样器测的就是自己这个进程，
    /// 那一块缓冲区直接变成被测量的一部分；更严重的是工作集尖峰一旦发生，
    /// 系统的 <c>PeakWorkingSetSize</c> 就永久记住（不会回落），量具从此一直在记假账。
    /// 快照只占区几 KB，而且立即关闭。
    /// </summary>
    public static int GetThreadCount()
    {
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapThread, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
        {
            throw new InvalidOperationException(
                $"CreateToolhelp32Snapshot 失败，Win32 错误码 {Marshal.GetLastWin32Error()}。");
        }

        try
        {
            var pid = GetCurrentProcessId();
            var entry = new ThreadEntry32 { DwSize = (uint)Marshal.SizeOf<ThreadEntry32>() };
            var count = 0;

            if (!Thread32First(snapshot, ref entry))
            {
                throw new InvalidOperationException(
                    $"Thread32First 失败，Win32 错误码 {Marshal.GetLastWin32Error()}。");
            }

            do
            {
                if (entry.Th32OwnerProcessId == pid)
                {
                    count++;
                }

                entry.DwSize = (uint)Marshal.SizeOf<ThreadEntry32>();
            }
            while (Thread32Next(snapshot, ref entry));

            return count;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }
}

/// <summary>
/// 原生堆（native heap）探测。
///
/// 口径说明（很重要，别被误读）：
/// <list type="bullet">
/// <item>本机（Windows 11 Insider build 26300）上 <c>HeapSize</c> 会触发 0xC0000005 访问冲突，
/// 因此**逐堆已提交字节数无法直接测量**（复现：任意有效堆句柄 + <c>HeapSize(h, 0, NULL)</c>）。</item>
/// <item>可用的替代口径：<c>GetProcessHeaps</c> 给出进程内原生堆的**个数**（可用），
/// 而「原生占用」用派生口径给出：<c>私有提交 − GC 已提交</c>（见 <see cref="ProcessMemorySample.NonManagedPrivateBytes"/>），
/// 它覆盖原生堆 + 线程栈 + JIT 代码页 + 映射文件。</item>
/// <item>报告里会写明这一条限制，不拿派生口径冒充「逐堆原生堆大小」。</item>
/// </list>
/// </summary>
public static class NativeHeapProbe
{
    private const int MaxHeaps = 512;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessHeaps(uint processHeapCount, [Out] IntPtr[] processHeaps);

    /// <summary>进程内的原生堆个数（诊断用）。</summary>
    public static int GetNativeHeapCount()
    {
        var heaps = new IntPtr[MaxHeaps];

        return (int)GetProcessHeaps((uint)MaxHeaps, heaps);
    }
}
