using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Paths;

namespace FileSync.Platform.Windows.Monitoring;

/// <summary>
/// FSW（FileSystemWatcher，文件系统变化监视器）事件源的配置。
/// </summary>
public sealed record FileSystemWatcherChangeSourceOptions
{
    /// <summary>被监视的根目录（本地卷上的目录）。</summary>
    public required string RootPath { get; init; }

    /// <summary>是否递归监视子目录。</summary>
    public bool IncludeSubdirectories { get; init; } = true;

    /// <summary>提示队列容量（有界；满了就溢出并标记需要对账）。</summary>
    public int QueueCapacity { get; init; } = 1024;

    /// <summary>
    /// FSW 内部缓冲区大小（字节）。上限 64 KB（Windows 限制）。
    ///
    /// 内部缓冲区溢出会抛 <see cref="System.IO.InternalBufferOverflowException"/>，
    /// 由 <see cref="FileSystemWatcher.Error"/> 事件报上来 —— 本源把它转成
    /// <see cref="ChangeHintKind.Overflow"/> 提示，**绝不**当成「没有变化」。
    ///
    /// 默认 16 KB（L3，WORKLOG §151.5）：缓冲区是**常驻**的非托管提交（每侧一份），
    /// 64 KB 在同步期贡献非托管私有字节；溢出方向是安全的 —— 多一条 Overflow 提示，
    /// 多一轮对账，绝不丢变化。需要更大缓冲的调用方显式给。
    /// </summary>
    public int InternalBufferSize { get; init; } = 16 * 1024;
}

/// <summary>
/// 本地卷上的 FSW 变化提示源（阶段 3 T3.1）。
///
/// 定位（docs/监控设计.md 第 1 条）：**事件只是提示，不是事实**。
/// 本源只产出 <see cref="ChangeHint"/>，不产出任何删除结论 ——
/// 「某个文件没了」只能由完整的重新扫描得出。
///
/// 三条硬纪律：
/// <list type="number">
/// <item><b>有界</b>：提示进有界队列（<see cref="ChangeHintQueue"/>），队列满 → 溢出标记；</item>
/// <item><b>不静默</b>：内部缓冲区溢出 / 监视失效 → <see cref="ChangeHintKind.Overflow"/> 提示
/// （<see cref="ChangeHint.RequiresReconcile"/> 为真），由上层置「需要对账」；</item>
/// <item><b>不越权</b>：本类只在本地卷上工作。UNC/SMB 的变化通知是另一条实现（T3.3），
/// 这里明确拒绝，避免「跑起来了但静默失效」这种最难查的情况。</item>
/// </list>
///
/// 已知限制：FSW 的事件在 Windows 上由 <c>ReadDirectoryChangesW</c> 驱动，
/// 高频写入时会溢出内部缓冲区；本类把溢出如实报成 Overflow 提示，而不是假装无事发生。
/// </summary>
public sealed class FileSystemWatcherChangeSource : IChangeSource, IDisposable
{
    private readonly FileSystemWatcherChangeSourceOptions _options;

    private readonly ChangeHintQueue _queue;

    private readonly SemaphoreSlim _signal = new(0);

    private FileSystemWatcher? _watcher;

    /// <summary>是否已停止（1 = 停止）。</summary>
    private int _stopped;

    private bool _disposed;

    /// <summary>建源。</summary>
    public FileSystemWatcherChangeSource(FileSystemWatcherChangeSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.RootPath);

        var root = Path.GetFullPath(options.RootPath);

        // SMB/UNC 走专用实现（T3.3）：FSW 在网络路径上的行为不可靠，
        // 宁可明确拒绝，也不给用户一个「看起来在监控、其实可能一直丢事件」的东西。
        if (root.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"FSW 变化源只支持本地卷目录；「{root}」是 UNC 路径，"
                + "SMB 变化提示请用 T3.3 的 Change Notification 实现。");
        }

        _options = options with { RootPath = root };
        _queue = new ChangeHintQueue(options.QueueCapacity, SourceId);
    }

    /// <summary>来源标识（含被监视目录，便于诊断时看清是哪一路）。</summary>
    public string SourceId => $"fsw:{_options.RootPath}";

    /// <summary>
    /// FSW **不可信**：它可能丢事件（缓冲区溢出、网络路径不支持、监视被系统撤销）。
    /// 因此引擎永远不能靠它推断「没有变化」。
    /// </summary>
    public bool IsReliable => false;

    /// <summary>已因队列满而丢掉的提示数（累计）。</summary>
    public int DroppedCount => _queue.DroppedCount;

    /// <summary>启动监视。</summary>
    public ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_watcher is not null)
        {
            return ValueTask.CompletedTask;
        }

        // 重新启动时把停止标志复位（同一实例先停后起的场景）。
        Interlocked.Exchange(ref _stopped, 0);

        var watcher = new FileSystemWatcher(_options.RootPath)
        {
            IncludeSubdirectories = _options.IncludeSubdirectories,
            InternalBufferSize = _options.InternalBufferSize,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite
                | NotifyFilters.Size,
        };

        watcher.Created += OnCreated;
        watcher.Deleted += OnDeleted;
        watcher.Changed += OnChanged;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnError;

        _watcher = watcher;
        watcher.EnableRaisingEvents = true;

        return ValueTask.CompletedTask;
    }

    /// <summary>停止监视（幂等）。</summary>
    public ValueTask StopAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _stopped, 1);

        var watcher = _watcher;
        _watcher = null;

        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        // 唤醒还在等信号的消费者：否则 WatchAsync 会永远等下去（监控进程退不出来）。
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // 信号量已释放（Dispose 之后）：消费者已经被取消，不需要再唤醒。
        }
        catch (SemaphoreFullException)
        {
            // 已有足够的唤醒信号。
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
        while (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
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
                // 释放后还在等：直接结束（没有别的办法通知它）。
                yield break;
            }
        }
    }

    /// <summary>把一条提示塞进有界队列并唤醒消费者。</summary>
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
        }
    }

    private void OnCreated(object sender, FileSystemEventArgs e) =>
        Enqueue(ToHint(ChangeHintKind.Created, e.FullPath));

    private void OnDeleted(object sender, FileSystemEventArgs e) =>
        Enqueue(ToHint(ChangeHintKind.Deleted, e.FullPath));

    private void OnChanged(object sender, FileSystemEventArgs e) =>
        Enqueue(ToHint(ChangeHintKind.Changed, e.FullPath));

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // 重命名 = 旧名消失 + 新名出现。两边都给，是为了让上层看到完整事实
        // （「旧名没了」本身也是一条提示）。
        Enqueue(ToHint(ChangeHintKind.Deleted, e.OldFullPath));
        Enqueue(ToHint(ChangeHintKind.Renamed, e.FullPath));
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        // 内部缓冲区溢出 / 监视失效：两者都意味着「我们可能漏了变化」。
        // 报成 Overflow（RequiresReconcile = true），由上层置「需要对账」。
        Enqueue(new ChangeHint
        {
            Kind = ChangeHintKind.Overflow,
            Path = RelativePath.Root,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Source = SourceId,
        });
    }

    private ChangeHint ToHint(ChangeHintKind kind, string fullPath) => new()
    {
        Kind = kind,
        Path = ToRelative(fullPath),
        ObservedAtUtc = DateTimeOffset.UtcNow,
        Source = SourceId,
    };

    /// <summary>把绝对路径换成端点内的相对路径；换不了就退回根（提示本身仍然有效）。</summary>
    private RelativePath ToRelative(string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(_options.RootPath, fullPath)
                .Replace('\\', RelativePath.Separator);

            return RelativePath.TryCreate(relative, out var path) ? path : RelativePath.Root;
        }
        catch (ArgumentException)
        {
            return RelativePath.Root;
        }
    }

    /// <summary>释放资源（停止监视）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        // 故意不释放信号量：还可能在等信号的消费者会拿到 ObjectDisposedException，
        // 而 SemaphoreSlim 在不触碰 AvailableWaitHandle 时不需要释放（纯托管对象，GC 回收）。
    }
}
