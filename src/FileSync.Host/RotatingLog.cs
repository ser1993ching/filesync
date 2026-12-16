using System.Globalization;

namespace FileSync.Host;

/// <summary>
/// 按大小轮转的运行日志（T3.4 剩余项：monitor 服务化的「日志轮转」一块）。
///
/// ### 为什么需要它
///
/// 常驻进程的日志是**只增不减**的：`monitor` 每轮写一行，跑一个月就是几十万行；
/// 出故障时恰好是最需要日志的时候，而那时磁盘往往也被同一场故障填满了。
/// 轮转不是打磨，是常驻进程能不能长期活着的前提。
///
/// ### 轮转规则（越简单越好，不引入日志框架）
///
/// 当前文件写满 <see cref="MaxBytes"/> 就把它改名成 `<name>.1`，旧的 `<name>.1` 变成
/// `<name>.2`……最多保留 <see cref="MaxFiles"/> 个历史文件，更老的直接删掉。
/// 于是磁盘占用上限是 `MaxBytes × (MaxFiles + 1)`，**可算、可预期**。
///
/// 为什么不用「按天轮转」：日期边界与「进程什么时候真的写了日志」无关，
/// 一个一天只写两行的进程会留下几百个几乎空空的文件。
/// 按大小轮转的磁盘上限是硬保证，按时间轮转不是。
/// </summary>
public sealed class RotatingLog : IDisposable
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private FileStream? _stream;
    private long _written;
    private bool _disposed;

    /// <summary>单个文件的大小上限（字节）。写满就轮转。</summary>
    public long MaxBytes { get; }

    /// <summary>保留几个历史文件（<c>.1</c>…<c>.N</c>）。</summary>
    public int MaxFiles { get; }

    /// <summary>日志文件全路径。</summary>
    public string Path => _path;

    /// <summary>当前文件已写字节数（轮转前）。</summary>
    public long WrittenBytes
    {
        get
        {
            lock (_gate)
            {
                return _written;
            }
        }
    }

    /// <summary>已经发生过多少次轮转（测试与自检用）。</summary>
    public int RotationCount { get; private set; }

    public RotatingLog(string path, long maxBytes, int maxFiles)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFiles, 0);

        _path = System.IO.Path.GetFullPath(path);
        MaxBytes = maxBytes;
        MaxFiles = maxFiles;

        var directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 接着已有文件往下写（进程重启后不该把上一段的末尾覆盖掉）。
        _written = File.Exists(_path) ? new FileInfo(_path).Length : 0;
    }

    /// <summary>写一行（自动补换行）。</summary>
    public void WriteLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        // 先把行拼好再判轮转：一条日志要么整条进旧文件、要么整条进新文件，
        // 不会出现「轮转点落在行中间」的断行。
        var payload = line + Environment.NewLine;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var bytes = System.Text.Encoding.UTF8.GetByteCount(payload);

            if (_written > 0 && _written + bytes > MaxBytes)
            {
                Rotate();
            }

            _stream ??= Open();
            var raw = System.Text.Encoding.UTF8.GetBytes(payload);
            _stream.Write(raw, 0, raw.Length);
            _stream.Flush();
            _written += raw.Length;
        }
    }

    /// <summary>带时间戳的日志行。</summary>
    public void WriteLine(DateTimeOffset timestamp, string message) =>
        WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{timestamp.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} {message}"));

    // FileShare 必须开后两个：常驻进程的日志要能被别的进程**边写边读**（记事本 / tail / 排障脚本），
    // 后台轮转也要求其他句柄允许 Delete（改名时不能因为有人在读就失败）。
    // 只开 Read 看着更“安全”，实际是把“盯一个还在跑的监控日志”这个最常见的排障动作堵死。
    private FileStream Open() =>
        new(
            _path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096);

    private void Rotate()
    {
        _stream?.Dispose();
        _stream = null;

        // .N 最老，先删；然后 .N-1 → .N …… .1 → .2，最后当前文件 → .1。
        if (MaxFiles == 0)
        {
            File.Delete(_path);
            _written = 0;
            RotationCount++;
            return;
        }

        var oldest = $"{_path}.{MaxFiles.ToString(CultureInfo.InvariantCulture)}";
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var index = MaxFiles - 1; index >= 1; index--)
        {
            var from = $"{_path}.{index.ToString(CultureInfo.InvariantCulture)}";
            var to = $"{_path}.{(index + 1).ToString(CultureInfo.InvariantCulture)}";

            if (File.Exists(from))
            {
                File.Move(from, to, overwrite: true);
            }
        }

        if (File.Exists(_path))
        {
            File.Move(_path, $"{_path}.1", overwrite: true);
        }

        _written = 0;
        RotationCount++;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}
