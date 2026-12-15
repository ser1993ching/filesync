using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Monitoring;

/// <summary>
/// SMB Change Notification 变化源的配置。
/// </summary>
public sealed record SmbChangeNotificationSourceOptions
{
    /// <summary>被监视的根目录（UNC 或网络映射盘路径）。</summary>
    public required string RootPath { get; init; }

    /// <summary>
    /// 是否递归监视子目录。
    ///
    /// 真机实测：目标 NAS 的 SMB 服务端**支持**递归通知（<c>bWatchSubtree=TRUE</c>，
    /// 子目录里的变化会以「相对被监视根」的路径送达）。
    /// 但这是服务端行为，不是 SMB 协议保证 —— 服务端不支持时源会自动降级为
    /// 只监视本目录，并在诊断里说清楚（漏掉的由周期对账兜底）。
    /// </summary>
    public bool IncludeSubdirectories { get; init; } = true;

    /// <summary>提示队列容量（有界；满了就溢出并标记需要对账）。</summary>
    public int QueueCapacity { get; init; } = 1024;

    /// <summary>内核通知缓冲大小（字节）。</summary>
    public int BufferSize { get; init; } = 64 * 1024;

    /// <summary>源失效后的首次重连间隔。</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>重连间隔上限（退避封顶）。</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// SMB Change Notification 变化提示源（阶段 3 T3.3）。
///
/// 定位（docs/监控设计.md 第 1 条）：**事件只是提示，不是事实**。
/// 本源只产出 <see cref="ChangeHint"/>，不产出任何删除结论 ——
/// 「某个文件没了」只能由完整的重新扫描得出。
///
/// 与本地 FSW 源（T3.1）的关系：两者是**互补**的两条路。
/// <list type="bullet">
/// <item>FSW 只在本地卷上工作，明确拒绝 UNC；</item>
/// <item>本源只接受 UNC，明确拒绝本地卷（本地用 FSW）。</item>
/// </list>
///
/// 四条硬纪律：
/// <list type="number">
/// <item><b>有界</b>：提示进有界队列（<see cref="ChangeHintQueue"/>），队列满 → 溢出标记；</item>
/// <item><b>不静默</b>：内核缓冲溢出 → <see cref="ChangeHintKind.Overflow"/>；
/// 监视失效（连接断开、句柄失效）→ <see cref="ChangeHintKind.SourceLost"/>；</item>
/// <item><b>不可信</b>：<see cref="IsReliable"/> 恒为 false —— 服务端可能不投递、可能合并、可能丢；</item>
/// <item><b>不越权</b>：本类只产出提示，置脏与对账由引擎决定。</item>
/// </list>
///
/// 源失效后的处置（对应契约里 SourceLost 的定义）：
/// <list type="number">
/// <item>监视出错 → 产出一条 <see cref="ChangeHintKind.SourceLost"/>（<b>必须对账</b>），
/// 上层据此置脏并强制全量；</item>
/// <item>随后按指数退避重连（5s → 60s 封顶）；</item>
/// <item>重连成功 → 再产出一条 <see cref="ChangeHintKind.Overflow"/>（<b>必须对账</b>），
/// 含义是「断线期间可能漏了提示」。</item>
/// </list>
/// </summary>
public sealed class SmbChangeNotificationSource : IChangeSource, IDisposable
{
    private readonly SmbChangeNotificationSourceOptions _options;

    private readonly ChangeHintQueue _queue;

    private readonly SemaphoreSlim _signal = new(0);

    private readonly object _startGate = new();

    private CancellationTokenSource? _stop;

    private Thread? _worker;

    private volatile bool _stopped = true;

    private volatile bool _recursiveDegraded;

    private int _lastError;

    private string? _lastLossReason;

    private bool _disposed;

    /// <summary>建源。</summary>
    /// <exception cref="NotSupportedException">路径不是远端（本地卷请用 FSW 源）。</exception>
    public SmbChangeNotificationSource(SmbChangeNotificationSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.RootPath);

        var root = options.RootPath.TrimEnd('\\');

        // 与 FSW 源互斥：本地卷走 FSW，SMB 走本源。
        // 混用会得到两个都在跑、其中一个必然静默失效的监视器 ——
        // 那正是「看起来在监控、其实一直丢事件」的最难查形态。
        //
        // 远端 = UNC **或**网络映射盘：两者指向同一个 SMB 共享，语义一致
        // （只认 UNC 会把映射盘当本地卷，参见 WindowsPathIdentity 的说明）。
        if (!WindowsPathIdentity.IsRemote(root))
        {
            throw new NotSupportedException(
                $"SMB 变化通知源只接受远端路径（UNC 或网络映射盘）；「{root}」是本地路径，"
                + "本地卷请用 FileSystemWatcherChangeSource（T3.1）。");
        }

        _options = options with { RootPath = root };
        _queue = new ChangeHintQueue(options.QueueCapacity, SourceId);
    }

    /// <summary>来源标识（含被监视目录，便于诊断时看清是哪一路）。</summary>
    public string SourceId => $"smbcn:{_options.RootPath}";

    /// <summary>
    /// SMB 变化通知**不可信**：服务端可能不投递、可能合并、可能丢。
    /// 因此引擎永远不能靠它推断「没有变化」。
    /// </summary>
    public bool IsReliable => false;

    /// <summary>已因队列满而丢掉的提示数（累计）。</summary>
    public int DroppedCount => _queue.DroppedCount;

    /// <summary>监视是否已降级为「只监视本目录」（服务端不支持递归通知时）。</summary>
    public bool IsRecursiveDegraded => _recursiveDegraded;

    /// <summary>最近一次故障的 Win32 错误码（0 = 没有）。</summary>
    public int LastError => Volatile.Read(ref _lastError);

    /// <summary>最近一次源失效的原因（诊断用）。</summary>
    public string? LastLossReason => _lastLossReason;

    /// <summary>
    /// 启动监视。
    ///
    /// 打不开目录**不抛异常**：连接断开是常态，不是编程错误。
    /// 源会按退避重试，并在失败时产出 <see cref="ChangeHintKind.SourceLost"/> 提示 ——
    /// 上层据此置脏、强制全量对账，周期对账继续兜底。
    ///
    /// **返回时监视已经真正挂上**（或已经确定失败并报出 SourceLost）：
    /// 否则调用方紧接着改的那个文件会被漏掉 —— 那种漏是必然发生的，不是概率问题。
    /// </summary>
    public ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_startGate)
        {
            if (_worker is not null)
            {
                return ValueTask.CompletedTask;
            }

            var stop = new CancellationTokenSource();
            _stop = stop;
            _stopped = false;

            using var ready = new ManualResetEventSlim(false);

            _worker = new Thread(() => WorkerLoop(stop.Token, ready.Set))
            {
                IsBackground = true,
                Name = $"smbcn:{_options.RootPath}",
            };

            _worker.Start();

            // 等到「监视已挂上」或「已经确定失败」再返回。
            ready.Wait(TimeSpan.FromSeconds(StartReadyTimeoutSeconds));
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>停止监视（幂等）。</summary>
    public ValueTask StopAsync(CancellationToken ct)
    {
        _stopped = true;

        try
        {
            _stop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放过了。
        }

        // 唤醒还在等信号的消费者：否则 WatchAsync 会永远等下去（监控进程退不出来）。
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 流式产出变化提示。
    ///
    /// 消费端慢下来不会有危险：队列有界，满了就溢出并产出 Overflow 提示。
    /// </summary>
    public async IAsyncEnumerable<ChangeHint> WatchAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_stopped)
        {
            if (_queue.TryDequeue(out var hint))
            {
                yield return hint!;
                continue;
            }

            try
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            catch (ObjectDisposedException)
            {
                yield break;
            }
        }
    }

    // ---------------------------------------------------------------- 内部

    /// <summary>后台线程：监视 → 出错 → 退避重连 → 再监视。</summary>
    private void WorkerLoop(CancellationToken ct, Action onReady)
    {
        var delay = _options.ReconnectDelay;
        var reportedLoss = false;
        var recursive = _options.IncludeSubdirectories;
        var readySignalled = false;

        while (!ct.IsCancellationRequested)
        {
            using var watcher = new DirectoryChangeWatcher(
                _options.RootPath,
                recursive,
                DefaultNotifyFilter,
                _options.BufferSize);

            SafeFileHandle handle;
            try
            {
                handle = watcher.OpenDirectory();
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _lastError, ex is Win32Exception win32 ? win32.NativeErrorCode : 0);

                if (!reportedLoss)
                {
                    reportedLoss = true;
                    ReportLoss($"打不开远端目录（Win32 错误 {LastError}）：{ex.Message}");
                }

                if (!readySignalled)
                {
                    // 已经确定失败：不用让调用方干等。
                    readySignalled = true;
                    onReady();
                }

                if (!Sleep(ct, delay))
                {
                    return;
                }

                delay = Grow(delay);
                continue;
            }

            using (handle)
            {
                if (reportedLoss)
                {
                    // 源恢复了。断线期间可能漏了提示，必须补一条「需要对账」。
                    reportedLoss = false;
                    Enqueue(new ChangeHint
                    {
                        Kind = ChangeHintKind.Overflow,
                        Path = RelativePath.Root,
                        ObservedAtUtc = DateTimeOffset.UtcNow,
                        Source = SourceId,
                    });
                }

                var outcome = watcher.Watch(
                    handle,
                    ct,
                    OnChanged,
                    OnOverflow,
                    () =>
                    {
                        if (!readySignalled)
                        {
                            readySignalled = true;
                            onReady();
                        }
                    },
                    out var error);

                if (outcome == WatchOutcome.Stopped)
                {
                    return;
                }

                // 服务端不支持递归通知（ERROR_INVALID_PARAMETER）：降级为只监视本目录。
                // 宁可少收提示，也不能让上层以为整棵树都被盯着。
                if (recursive && error == WindowsNative.ErrorInvalidParameter)
                {
                    recursive = false;
                    _recursiveDegraded = true;
                    continue;
                }

                Volatile.Write(ref _lastError, error);

                if (!reportedLoss)
                {
                    reportedLoss = true;
                    ReportLoss($"远端目录监视中断（Win32 错误 {error}）。");
                }
            }

            if (!Sleep(ct, delay))
            {
                return;
            }

            delay = Grow(delay);
        }
    }

    private void OnChanged(IReadOnlyList<DirectoryChangeEntry> entries)
    {
        foreach (var entry in entries)
        {
            Enqueue(ToHint(entry));
        }
    }

    private void OnOverflow(int error)
    {
        Volatile.Write(ref _lastError, error);

        // 内核缓冲溢出：这一批通知被丢弃了。绝不静默 —— 上层必须知道「可能漏了」。
        Enqueue(new ChangeHint
        {
            Kind = ChangeHintKind.Overflow,
            Path = RelativePath.Root,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Source = SourceId,
        });
    }

    /// <summary>
    /// 报「整条源失效」。
    ///
    /// SourceLost 与 Overflow 的区别是契约里写死的：前者是**整条源**没了
    /// （必须立刻全量对账，并在重新 Start 成功之前按「无源」处理），
    /// 后者只是丢了一部分。
    /// </summary>
    private void ReportLoss(string reason)
    {
        _lastLossReason = reason;

        Enqueue(new ChangeHint
        {
            Kind = ChangeHintKind.SourceLost,
            Path = RelativePath.Root,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Source = SourceId,
        });
    }

    private ChangeHint ToHint(DirectoryChangeEntry entry)
    {
        var kind = entry.Action switch
        {
            DirectoryChangeAction.Added => ChangeHintKind.Created,
            DirectoryChangeAction.Removed => ChangeHintKind.Deleted,
            DirectoryChangeAction.Modified => ChangeHintKind.Changed,

            // 改名 = 旧名消失 + 新名出现。两边都给，与 FSW 源保持同一口径。
            DirectoryChangeAction.RenamedOldName => ChangeHintKind.Deleted,
            DirectoryChangeAction.RenamedNewName => ChangeHintKind.Renamed,
            _ => ChangeHintKind.Unknown,
        };

        return new ChangeHint
        {
            Kind = kind,
            Path = ToRelative(entry.Name),
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Source = SourceId,
        };
    }

    /// <summary>把内核给的名字（反斜杠）换成端点内相对路径；换不了就退回根。</summary>
    private static RelativePath ToRelative(string name)
    {
        var normalized = name.Replace('\\', RelativePath.Separator);

        return RelativePath.TryCreate(normalized, out var path) ? path : RelativePath.Root;
    }

    private void Enqueue(ChangeHint hint)
    {
        _queue.TryEnqueue(hint);

        // 信号量计数封顶：队列本身已经有界，信号量再无限增长就成了第二个无界容器。
        if (_signal.CurrentCount < _queue.Capacity)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // 并发下可能已被别人补满；不影响提示本身的正确性。
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>等待一段时间；返回 false 表示被取消。</summary>
    private static bool Sleep(CancellationToken ct, TimeSpan duration)
    {
        try
        {
            ct.WaitHandle.WaitOne(duration);
            return !ct.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private TimeSpan Grow(TimeSpan delay)
    {
        var next = TimeSpan.FromTicks(delay.Ticks * 2);

        return next > _options.MaxReconnectDelay ? _options.MaxReconnectDelay : next;
    }

    /// <summary>等待“监视挂上”的最长秒数（超时也只是不等，不影响功能：提示本来就不可信）。</summary>
    private const int StartReadyTimeoutSeconds = 30;

    /// <summary>默认的通知过滤位：文件名、目录名、大小、最后写入时间、创建时间。</summary>
    private const uint DefaultNotifyFilter =
        WindowsNative.FileNotifyChangeFileName
        | WindowsNative.FileNotifyChangeDirName
        | WindowsNative.FileNotifyChangeSize
        | WindowsNative.FileNotifyChangeLastWrite
        | WindowsNative.FileNotifyChangeCreation;

    /// <summary>释放资源（停止监视）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        _worker?.Join(TimeSpan.FromSeconds(5));
        _worker = null;

        _stop?.Dispose();
        _stop = null;

        // 故意不释放信号量：还可能在等信号的消费者会拿到 ObjectDisposedException，
        // 而 SemaphoreSlim 在不触碰 AvailableWaitHandle 时不需要释放（纯托管对象，GC 回收）。
    }
}
