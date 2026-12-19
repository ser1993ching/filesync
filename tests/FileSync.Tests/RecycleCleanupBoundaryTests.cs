using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Recycle;

namespace FileSync.Tests;

/// <summary>
/// 回收区清理器的**边界**门禁（待办 #29 第 4 条）。
///
/// 盯的是「清理器敢删什么」：
/// 回收区目录在**用户的同步 root 里**（`<root>\.filesync-trash`），
/// 用户或第三方工具完全可能往里放东西 —— 清理器只许删**台账登记的条目**
/// （`<yyyyMMdd>/<OperationId>/<原名>` 三段式结构），其余一律不碰。
///
/// 认不出来时的默认动作是**不动**，不是猜：
/// 猜错一次就是「用户的文件被工具删了」，而工具没有权利替用户做这个决定。
/// </summary>
public sealed class RecycleCleanupBoundaryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _root;

    private readonly string _stateRoot;

    public RecycleCleanupBoundaryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-recycle-boundary-{Guid.NewGuid():N}");
        _stateRoot = Path.Combine(_root, ".filesync-trash");

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_stateRoot);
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
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 清理_只删台账登记的条目_用户放进去的文件一律不动()
    {
        var endpoint = WindowsFileSystemEndpoint.CreateProbed(
            _root,
            resolveFileIds: false,
            stateRootPath: _stateRoot);

        var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = _stateRoot }, () => Now);

        // 1) 合规的旧条目（三段式结构 + 过期）→ 该被清理。
        var registered = RecyclePath.ForOperation(Now.AddDays(-100), "op-old", "old.txt");
        var registeredPath = WriteEntry(endpoint.RecycleRootPath, registered, new byte[100], Now.AddDays(-100));

        // 2) 用户直接放在回收区根下的文件 → 不是台账条目 → 不许动。
        Directory.CreateDirectory(endpoint.RecycleRootPath);
        var strayAtRoot = Path.Combine(endpoint.RecycleRootPath, "user-note.txt");
        await File.WriteAllTextAsync(strayAtRoot, "用户自己放的文件");

        // 3) 日期桶不合规的目录下的文件 → 认不出来 → 不许动（不许猜）。
        var strayInOddBucket = Path.Combine(endpoint.RecycleRootPath, "not-a-bucket", "op-x", "file.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(strayInOddBucket)!);
        await File.WriteAllTextAsync(strayInOddBucket, "结构不对，认不出来");

        var report = await area.CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(1, report.DeletedCount);
        Assert.False(File.Exists(registeredPath));
        Assert.True(File.Exists(strayAtRoot));
        Assert.True(File.Exists(strayInOddBucket));
    }

    [Fact]
    public async Task 清理_不登记在台账里的条目不会被删()
    {
        var endpoint = WindowsFileSystemEndpoint.CreateProbed(
            _root,
            resolveFileIds: false,
            stateRootPath: _stateRoot);

        var area = new RecycleArea(endpoint, new RecycleLayout { StateRoot = _stateRoot }, () => Now);

        // 一条刚建的条目：没过期 → 保留（这轮不该删它）。
        var fresh = RecyclePath.ForOperation(Now, "op-fresh", "fresh.txt");
        var freshPath = WriteEntry(endpoint.RecycleRootPath, fresh, new byte[100], Now);

        var report = await area.CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(0, report.DeletedCount);
        Assert.True(File.Exists(freshPath));
    }

    /// <summary>
    /// 按三段式布局写一条回收区条目，返回绝对路径。
    ///
    /// 条目的「创建时间」取的是**文件最后写入时间**（端点枚举就是这么读的），
    /// 所以要显式设时间才能造出「过期条目」。
    /// </summary>
    private static string WriteEntry(string recycleRoot, RecyclePath path, byte[] content, DateTimeOffset writtenAtUtc)
    {
        var full = Path.Combine(recycleRoot, path.Value.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        File.SetLastWriteTimeUtc(full, writtenAtUtc.UtcDateTime);
        return full;
    }
}
