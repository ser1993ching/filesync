using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 常驻进程的运行日志按大小轮转（T3.4 剩余项：monitor 服务化的「日志轮转」）。
///
/// 这里测的不是「日志写得好不好看」，而是**磁盘占用有硬上限**：
/// 一个跑一个月的监控进程不能把用户盘写满，而且出故障时日志必须还在。
/// </summary>
public sealed class RotatingLogTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "filesync-rotlog-" + Guid.NewGuid().ToString("N"));

    private string LogPath => Path.Combine(_root, "logs", "monitor.log");

    public RotatingLogTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void 未写满时只有当前文件_且内容完整()
    {
        using var log = new RotatingLog(LogPath, maxBytes: 10_000, maxFiles: 3);

        log.WriteLine("第一行");
        log.WriteLine("第二行");

        Assert.Equal(0, log.RotationCount);
        Assert.False(File.Exists(LogPath + ".1"));

        var text = ReadShared(LogPath);
        Assert.Contains("第一行", text, StringComparison.Ordinal);
        Assert.Contains("第二行", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 写满后轮转_当前文件清空_历史留有上一条()
    {
        using var log = new RotatingLog(LogPath, maxBytes: 200, maxFiles: 3);

        // 写够多的行，确保跨过 200 字节。
        for (var i = 0; i < 20; i++)
        {
            log.WriteLine($"第 {i} 行 xxx xxx xxx xxx xxx xxx xxx");
        }

        Assert.True(log.RotationCount >= 1);
        Assert.True(File.Exists(LogPath + ".1"));

        // 轮转后的当前文件比上限小（新的一段从零开始）。
        Assert.True(new FileInfo(LogPath).Length <= 200);
    }

    [Fact]
    public void 历史文件数量不超过上限_且最老的先被删()
    {
        const int maxFiles = 2;
        using var log = new RotatingLog(LogPath, maxBytes: 100, maxFiles: maxFiles);

        // 写很多行，制造远超上限的轮转次数。
        for (var i = 0; i < 60; i++)
        {
            log.WriteLine($"行 {i} ---------------------------------");
        }

        // 磁盘上限：当前文件 + maxFiles 个历史文件，一个都不许多。
        var files = Directory.GetFiles(Path.GetDirectoryName(LogPath)!);
        Assert.Equal(maxFiles + 1, files.Length);

        Assert.True(File.Exists(LogPath));
        Assert.True(File.Exists(LogPath + ".1"));
        Assert.True(File.Exists(LogPath + ".2"));
        Assert.False(File.Exists(LogPath + ".3"));
    }

    [Fact]
    public void maxFiles为零时只留当前文件_轮转直接丢弃旧内容()
    {
        using var log = new RotatingLog(LogPath, maxBytes: 100, maxFiles: 0);

        for (var i = 0; i < 10; i++)
        {
            log.WriteLine($"行 {i} ---------------------------------");
        }

        Assert.True(log.RotationCount >= 1);

        var files = Directory.GetFiles(Path.GetDirectoryName(LogPath)!);
        Assert.Single(files);
    }

    [Fact]
    public void 总占用始终不超过上限乘文件数()
    {
        const long maxBytes = 300;
        const int maxFiles = 3;

        using var log = new RotatingLog(LogPath, maxBytes, maxFiles);

        for (var i = 0; i < 300; i++)
        {
            log.WriteLine($"行 {i} " + new string('x', 40));
        }

        var directory = Path.GetDirectoryName(LogPath)!;
        var total = Directory.GetFiles(directory).Sum(f => new FileInfo(f).Length);

        // 允许一行的溢出（轮转点按整行判定，不切断行）。
        Assert.True(
            total <= (maxBytes * (maxFiles + 1)) + 200,
            $"日志总占用 {total} 字节，超过上限 {maxBytes * (maxFiles + 1)}。");
    }

    [Fact]
    public void 进程重启后接着已有文件写_不覆盖上一段()
    {
        using (var first = new RotatingLog(LogPath, maxBytes: 10_000, maxFiles: 2))
        {
            first.WriteLine("重启前的一行");
        }

        using (var second = new RotatingLog(LogPath, maxBytes: 10_000, maxFiles: 2))
        {
            second.WriteLine("重启后的一行");
        }

        var text = ReadShared(LogPath);
        Assert.Contains("重启前的一行", text, StringComparison.Ordinal);
        Assert.Contains("重启后的一行", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 重启后沿用已有大小_不会把已满的文件当成空文件()
    {
        using (var first = new RotatingLog(LogPath, maxBytes: 120, maxFiles: 2))
        {
            first.WriteLine(new string('a', 100));
        }

        using (var second = new RotatingLog(LogPath, maxBytes: 120, maxFiles: 2))
        {
            Assert.Equal(100 + Environment.NewLine.Length, second.WrittenBytes);

            // 这一行会越过 120 —— 必须轮转，而不是继续往满文件里塞。
            second.WriteLine(new string('b', 100));

            Assert.True(second.RotationCount >= 1);
            Assert.True(File.Exists(LogPath + ".1"));
        }
    }

    [Fact]
    public void 带时间戳的行用UTC且格式固定()
    {
        using var log = new RotatingLog(LogPath, maxBytes: 10_000, maxFiles: 1);

        log.WriteLine(new DateTimeOffset(2026, 12, 17, 9, 30, 0, TimeSpan.Zero), "轮次开始");

        var text = ReadShared(LogPath);
        Assert.StartsWith("2026-12-17T09:30:00Z 轮次开始", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 目录不存在时会自动建()
    {
        var deep = Path.Combine(_root, "a", "b", "c", "monitor.log");

        using var log = new RotatingLog(deep, maxBytes: 10_000, maxFiles: 1);
        log.WriteLine("x");

        Assert.True(File.Exists(deep));
    }

    [Fact]
    public void 参数非法时直接拒绝()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RotatingLog(LogPath, maxBytes: 0, maxFiles: 1));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RotatingLog(LogPath, maxBytes: 10, maxFiles: -1));

        Assert.Throws<ArgumentException>(
            () => new RotatingLog(string.Empty, maxBytes: 10, maxFiles: 1));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响判定。
        }
    }

    /// <summary>
    /// 边写边读一个还开着的日志文件。
    ///
    /// <c>File.ReadAllText</c> 用 <c>FileShare.Read</c> 打开，**不授予** Write ——
    /// 而 Windows 的共享检查是双向的：我这边持着写句柄，对方就必须允许 Write，
    /// 否则直接「文件被占用」。这正是常驻进程日志的现场情形，所以读的时候也要声明共享。
    /// </summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
