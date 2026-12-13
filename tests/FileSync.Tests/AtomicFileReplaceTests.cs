using System.Diagnostics;
using FileSync.Storage;

namespace FileSync.Tests;

/// <summary>
/// 内部状态文件「原子替换」的瞬时锁健壮性（Card D）。
///
/// 现场（WORKLOG §35.5.1 / 监督者独立复现）：目标文件被另一个句柄以
/// <c>FileShare.Read</c> 打开（索引器 / IDE / 备份代理都可能是那个持有者）时，
/// Windows 上的覆盖替换会立刻失败：<c>File.Move(temp, target, overwrite: true)</c>
/// 抛 <c>UnauthorizedAccessException</c>（Win32 5 / 0x80070005）。
///
/// 替换助手要做两件事，而且**都必须有界**：
/// <list type="bullet">
/// <item>锁会自己松开 → 等一下就能替换成功（不该让整轮扫描因此失败）；</item>
/// <item>锁一直不松 → 必须在预算内**抛有类型的异常**（不能挂死，也不能无限重试）。</item>
/// </list>
///
/// 注意：这里测的是**内部状态文件**的替换助手（<c>FileSync.Storage.AtomicFileReplace</c>），
/// 与端点层的原子替换原语（<c>FileSync.Platform.Windows.Endpoints.AtomicReplace</c>）不是一回事：
/// 后者是「能力」判定（SMB 上不可用 → 降级协议），不参与重试。
/// </summary>
public class AtomicFileReplaceTests : IDisposable
{
    private readonly string _root;

    public AtomicFileReplaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-atomic-file-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(_root);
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task 目标被短暂占用_最终替换成功()
    {
        var target = Path.Combine(_root, "state.bin");
        var source = Path.Combine(_root, "state.bin.tmp");

        await File.WriteAllTextAsync(target, "old");
        await File.WriteAllTextAsync(source, "new");

        // 持有者：只允许别人读，不允许删除/改写 → 覆盖替换必然失败。
        var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);

        // 120 ms 后松手：在 310 ms 的重试预算内。
        var release = Task.Run(async () =>
        {
            await Task.Delay(120);
            await holder.DisposeAsync();
        });

        var stopwatch = Stopwatch.StartNew();
        await AtomicFileReplace.MoveAsync(source, target, overwrite: true);
        stopwatch.Stop();
        await release;

        Assert.Equal("new", await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(source), "替换成功后临时文件不应还在。");

        // 它确实等过（不是一撞就过），但也没等太久。
        Assert.True(
            stopwatch.ElapsedMilliseconds >= 100,
            $"没有等待就替换成功了（{stopwatch.ElapsedMilliseconds} ms）—— 说明持有者没起作用？");
    }

    [Fact]
    public async Task 目标一直被占用_在预算内抛出有类型异常()
    {
        var target = Path.Combine(_root, "state.bin");
        var source = Path.Combine(_root, "state.bin.tmp");

        await File.WriteAllTextAsync(target, "old");
        await File.WriteAllTextAsync(source, "new");

        // 持有者**永不**松手。
        using var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);

        var stopwatch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<AtomicFileReplaceException>(
            () => AtomicFileReplace.MoveAsync(source, target, overwrite: true));
        stopwatch.Stop();

        // 异常必须带类型、带原始错误码：上层要能区分「锁没等到」与「真失败」。
        Assert.Equal(target, error.DestinationPath);
        Assert.Equal(AtomicFileReplace.MaxAttempts, error.Attempts);
        Assert.Equal(5, error.Win32Error);
        Assert.IsType<UnauthorizedAccessException>(error.InnerException);

        // 有界：不能挂死，也不能无限重试。预算是 310 ms，留一倍余量给调度抖动。
        Assert.True(
            stopwatch.ElapsedMilliseconds < AtomicFileReplace.TotalBudgetMilliseconds * 2 + 500,
            $"重试没有边界：用了 {stopwatch.ElapsedMilliseconds} ms。");

        // 目标文件没有被破坏（替换失败 ≠ 丢数据）。
        Assert.Equal("old", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public void 非瞬时错误_不重试()
    {
        // 源文件不存在：不是瞬时故障，必须立刻抛，不能白等 310 ms。
        var target = Path.Combine(_root, "state.bin");
        var missing = Path.Combine(_root, "not-there.tmp");

        var stopwatch = Stopwatch.StartNew();
        Assert.ThrowsAny<FileNotFoundException>(() => AtomicFileReplace.Move(missing, target));
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 200, $"不该重试却等了 {stopwatch.ElapsedMilliseconds} ms。");
    }

    [Fact]
    public void 重试预算有界()
    {
        // 预算是写死在代码里的契约：6 次、10/20/40/80/160 ms，合计 ≤ 400 ms。
        Assert.Equal(6, AtomicFileReplace.MaxAttempts);
        Assert.Equal(5, AtomicFileReplace.BackoffMilliseconds.Count);
        Assert.Equal(310, AtomicFileReplace.TotalBudgetMilliseconds);
        Assert.True(AtomicFileReplace.TotalBudgetMilliseconds <= 400, "重试总预算超过 400 ms。");
    }

    [Theory]
    [InlineData(5, true)]     // ERROR_ACCESS_DENIED：目标被占用
    [InlineData(32, true)]    // ERROR_SHARING_VIOLATION
    [InlineData(33, true)]    // ERROR_LOCK_VIOLATION
    [InlineData(112, false)]  // ERROR_DISK_FULL：真失败，不该重试
    [InlineData(2, false)]    // ERROR_FILE_NOT_FOUND
    public void 瞬时故障判定按Win32错误码(int win32Error, bool expected)
    {
        var exception = new IOException("x", unchecked((int)(0x80070000 | win32Error)));

        Assert.Equal(expected, AtomicFileReplace.IsTransient(exception));
    }

    [Fact]
    public void 权限拒绝算瞬时_因为Windows覆盖替换被占用时抛的就是它()
    {
        Assert.True(AtomicFileReplace.IsTransient(new UnauthorizedAccessException("denied")));
    }
}
