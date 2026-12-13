using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;

namespace FileSync.Tests;

/// <summary>
/// 端点级数据目录：回收区必须落在**该侧**数据目录里。
///
/// 这是「删除可恢复」的事务前提：`File.Move` 同卷是改名（原子），跨卷是复制 + 删除。
/// 真实 NAS 实测（WORKLOG §34）里，配置只有一份本地数据目录时，NAS 侧删除的回收副本
/// 落到了本机盘上 —— 那就是跨卷。
/// </summary>
public sealed class PerEndpointStateRootTests : IDisposable
{
    private readonly string _basePath = Path.Combine(
        Path.GetTempPath(),
        "filesync-side-state-" + Guid.NewGuid().ToString("N"));

    public PerEndpointStateRootTests()
    {
        Directory.CreateDirectory(_basePath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_basePath))
            {
                Directory.Delete(_basePath, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结论。
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 回收区根目录落在该侧数据目录内()
    {
        var rootB = Path.Combine(_basePath, "B");
        var stateB = Path.Combine(_basePath, "state-b");
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(stateB);

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(
            rootB, resolveFileIds: false, stateRootPath: stateB);

        Assert.Equal(Path.Combine(stateB, "recycle"), endpoint.RecycleRootPath);
        Assert.Equal(Path.Combine(stateB, "quarantine"), endpoint.QuarantineRootPath);
    }

    [Fact]
    public async Task 删除进入该侧数据目录的回收区_而不是任务数据目录()
    {
        var rootB = Path.Combine(_basePath, "B");
        var stateB = Path.Combine(_basePath, "state-b");
        var taskState = Path.Combine(_basePath, "state-task");
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(stateB);
        Directory.CreateDirectory(taskState);

        File.WriteAllText(Path.Combine(rootB, "gone.txt"), "payload");

        var endpoint = WindowsFileSystemEndpoint.CreateProbed(
            rootB, resolveFileIds: false, stateRootPath: stateB);

        var recyclePath = RecyclePath.ForOperation(
            DateTimeOffset.UtcNow, "op-side-state-0001", "gone.txt");

        var moved = await endpoint.MoveToRecycleAsync(RelativePath.Parse("gone.txt"), recyclePath, CancellationToken.None);

        Assert.True(moved.Succeeded);

        // 回收副本必须在 B 侧数据目录里。
        var recycled = Path.Combine(stateB, "recycle", recyclePath.Value.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(recycled), $"回收副本不在该侧数据目录内：{recycled}");

        // 任务数据目录（另一卷）里不该出现这份副本。
        Assert.False(Directory.Exists(Path.Combine(taskState, "recycle")));
    }

    [Fact]
    public void 该侧数据目录与同步root同卷才允许回收()
    {
        // 配置校验期的前置条件：这两条路径必须同卷，否则删除不是原子改名。
        Assert.True(VolumeIdentity.SameVolume(
            Path.Combine(_basePath, "B"),
            Path.Combine(_basePath, "state-b")));
    }
}
