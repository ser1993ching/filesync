using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using FileSync.Platform.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Platform.Windows.Monitoring;

/// <summary>监视循环的结束方式。</summary>
internal enum WatchOutcome
{
    /// <summary>被调用方主动停止（取消）。</summary>
    Stopped,

    /// <summary>出了故障（看 <c>Watch</c> 的 out 参数里的 Win32 错误码）。</summary>
    Failed,
}

/// <summary>
/// 目录变化监视的**底层**实现（<c>ReadDirectoryChangesW</c>）。
///
/// 本类只管「拿到内核通知」，不解释、不排队、不决定要不要对账 ——
/// 那是 <see cref="SmbChangeNotificationSource"/> 的事。
///
/// 三条从真机实测里换来的硬知识（详见 docs/experiments/14-smb-change-notification-真机验收.md）：
/// <list type="number">
/// <item><b>OVERLAPPED 布局必须与原生一致</b>。中间那个成员是**联合体**
/// （DWORD Offset + DWORD OffsetHigh，共 8 字节），多写一个成员就会把 hEvent 挪到错误偏移，
/// 表现为「调用成功、事件永远不响」——而且本地目录也一样不响，最容易被误判成「NAS 不支持」。</item>
/// <item><b>每次武装都要用全新的 OVERLAPPED</b>，且 <c>ReadDirectoryChangesW</c> 是**一次性**的：
/// 收到一批通知后必须重新武装，否则后续事件全丢（而这正是「看起来在监控、其实一直丢事件」）。</item>
/// <item><b>不能用 GetLastError 判断是否挂起</b>：实测 .NET 下拿到的是 0 而不是 ERROR_IO_PENDING。
/// 可靠的做法是直接问内核「结果好了没」（GetOverlappedResult 非阻塞），
/// 没好啊（ERROR_IO_INCOMPLETE）才去等事件。</item>
/// </list>
/// </summary>
internal sealed class DirectoryChangeWatcher : IDisposable
{
    private readonly string _path;

    private readonly bool _includeSubdirectories;

    private readonly uint _notifyFilter;

    private readonly int _bufferSize;

    private readonly IntPtr _buffer;

    private readonly ManualResetEvent _event = new(false);

    private bool _disposed;

    public DirectoryChangeWatcher(string path, bool includeSubdirectories, uint notifyFilter, int bufferSize)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 4096);

        _path = path;
        _includeSubdirectories = includeSubdirectories;
        _notifyFilter = notifyFilter;
        _bufferSize = bufferSize;
        _buffer = Marshal.AllocHGlobal(bufferSize);
    }

    /// <summary>被监视的路径。</summary>
    public string Path => _path;

    /// <summary>是否监视子目录。</summary>
    public bool IncludeSubdirectories => _includeSubdirectories;

    /// <summary>
    /// 打开目录句柄（带 <c>FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED</c>）。
    /// </summary>
    /// <exception cref="Win32Exception">打开失败（错误码在异常里）。</exception>
    public SafeFileHandle OpenDirectory()
    {
        var handle = WindowsNative.CreateFileW(
            ToExtendedPath(_path),
            WindowsNative.FileListDirectory,
            WindowsNative.FileShareRead | WindowsNative.FileShareWrite | WindowsNative.FileShareDelete,
            IntPtr.Zero,
            WindowsNative.OpenExisting,
            WindowsNative.FileFlagBackupSemantics | WindowsNative.FileFlagOverlapped,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();

            throw new Win32Exception(error, $"打开目录失败（Win32 错误 {error}）：{_path}");
        }

        return handle;
    }

    /// <summary>
    /// 阻塞式监视循环，直到取消或出错。
    /// </summary>
    /// <param name="handle">目录句柄（调用方负责关闭）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="onChanged">收到一批通知时的回调。</param>
    /// <param name="onOverflow">内核通知缓冲溢出时的回调（意味着「丢了一批提示」）。</param>
    /// <param name="onArmed">监视**真正挂上**之后的回调（只调一次）。</param>
    /// <param name="error">失败时的 Win32 错误码。</param>
    public WatchOutcome Watch(
        SafeFileHandle handle,
        CancellationToken ct,
        Action<IReadOnlyList<DirectoryChangeEntry>> onChanged,
        Action<int> onOverflow,
        Action? onArmed,
        out int error)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(onChanged);
        ArgumentNullException.ThrowIfNull(onOverflow);

        error = 0;

        // 取消时把挂起的 I/O 掐掉，等待中的线程立刻醒（否则停止监视要等通知到来）。
        using var registration = ct.Register(() => WindowsNative.CancelIoEx(handle, IntPtr.Zero));

        var armed = false;

        while (!ct.IsCancellationRequested)
        {
            // 武装前复位事件：上一次完成时它可能还处于置位状态。
            _event.Reset();

            var overlapped = new WindowsNative.Overlapped
            {
                Event = _event.SafeWaitHandle.DangerousGetHandle(),
            };

            if (!WindowsNative.ReadDirectoryChangesW(
                    handle,
                    _buffer,
                    _bufferSize,
                    _includeSubdirectories,
                    _notifyFilter,
                    out _,
                    ref overlapped,
                    IntPtr.Zero))
            {
                var lastError = Marshal.GetLastWin32Error();

                if (lastError == WindowsNative.ErrorNotifyEnumDir)
                {
                    // 内核缓冲溢出：这一批通知被丢弃了。
                    // 绝不静默 —— 必须让上层知道「可能漏了」，由上层触发对账。
                    onOverflow(lastError);
                    continue;
                }

                error = lastError;
                return WatchOutcome.Failed;
            }

            if (!armed)
            {
                // 第一次武装成功：告诉调用方「现在起监视真的生效了」。
                // 不这么做的后果：StartAsync 先返回、调用方立刻改文件 → 那个变化被漏掉
                // （提示漏了就漏了，可这种漏是**必然**发生的，不是概率问题）。
                armed = true;
                onArmed?.Invoke();
            }

            uint bytes;

            if (!WindowsNative.GetOverlappedResult(handle, ref overlapped, out bytes, false))
            {
                var lastError = Marshal.GetLastWin32Error();

                if (lastError != WindowsNative.ErrorIoIncomplete)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return WatchOutcome.Stopped;
                    }

                    error = lastError;
                    return WatchOutcome.Failed;
                }

                // 还没好：等事件。注意**先取结果再复位事件**的顺序 ——
                // 复位的早会让等待中的线程永远醒不过来。
                try
                {
                    _event.WaitOne();
                }
                catch (ObjectDisposedException)
                {
                    return WatchOutcome.Stopped;
                }

                if (ct.IsCancellationRequested)
                {
                    return WatchOutcome.Stopped;
                }

                if (!WindowsNative.GetOverlappedResult(handle, ref overlapped, out bytes, true))
                {
                    var finalError = Marshal.GetLastWin32Error();

                    if (ct.IsCancellationRequested)
                    {
                        return WatchOutcome.Stopped;
                    }

                    error = finalError;
                    return WatchOutcome.Failed;
                }
            }

            if (bytes == 0)
            {
                continue;
            }

            var entries = ReadEntries((int)bytes);

            if (entries.Count > 0)
            {
                onChanged(entries);
            }
        }

        return WatchOutcome.Stopped;
    }

    /// <summary>把内核缓冲读出来并解析。</summary>
    private IReadOnlyList<DirectoryChangeEntry> ReadEntries(int bytes)
    {
        var rented = ArrayPool<byte>.Shared.Rent(bytes);

        try
        {
            Marshal.Copy(_buffer, rented, 0, bytes);
            return SmbChangeNotificationParser.Parse(rented, bytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>扩展长度路径：UNC 必须用 <c>\\?\UNC\</c> 前缀。</summary>
    private static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _event.Dispose();
        Marshal.FreeHGlobal(_buffer);
    }
}
