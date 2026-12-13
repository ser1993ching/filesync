using FileSync.Abstractions.Paths;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 扫描 checkpoint 的发布健壮性（Card D 回归级）。
///
/// 现场（WORKLOG §35.5.1）：checkpoint 的原子替换撞上瞬时文件锁时，
/// 旧实现直接把异常抛到扫描循环外 → **整轮扫描失败**。
/// 现在替换走 <see cref="AtomicReplace"/>：锁会自己松开 → 等一下就发布成功。
/// </summary>
public sealed class ScanCheckpointAtomicReplaceTests : IDisposable
{
    private readonly string _root;

    public ScanCheckpointAtomicReplaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-ckpt-{Guid.NewGuid():N}"[..24]);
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
    public async Task 目标被短暂占用时checkpoint仍能发布成功()
    {
        var path = Path.Combine(_root, "scan.ckpt");

        await ScanCheckpoint.WriteAsync(path, Data("first"), CancellationToken.None);

        // 持有者：只允许读，不允许删除 → 覆盖替换必然失败（Win32 5）。
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var release = Task.Run(async () =>
        {
            await Task.Delay(120);
            await holder.DisposeAsync();
        });

        // 关键断言：不再抛（旧的实现这里会抛 UnauthorizedAccessException，整轮扫描就废了）。
        await ScanCheckpoint.WriteAsync(path, Data("second"), CancellationToken.None);
        await release;

        var written = await ScanCheckpoint.ReadAsync(path, CancellationToken.None);

        Assert.NotNull(written);
        Assert.Equal("second", written!.PartialIndexFileName);
    }

    [Fact]
    public async Task 目标一直被占用时抛出的是有类型异常而不是裸UnauthorizedAccess()
    {
        var path = Path.Combine(_root, "scan.ckpt");

        await ScanCheckpoint.WriteAsync(path, Data("first"), CancellationToken.None);

        using var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var error = await Assert.ThrowsAsync<FileSync.Storage.AtomicFileReplaceException>(
            () => ScanCheckpoint.WriteAsync(path, Data("second"), CancellationToken.None));

        Assert.Equal(path, error.DestinationPath);
        Assert.Equal(5, error.Win32Error);

        // 旧内容仍在：替换失败不等于丢数据。
        var written = await ScanCheckpoint.ReadAsync(path, CancellationToken.None);
        Assert.NotNull(written);
        Assert.Equal("first", written!.PartialIndexFileName);
    }

    private static ScanCheckpointData Data(string marker) => new()
    {
        EpochId = Guid.NewGuid(),
        EndpointId = "test",
        RootIdentity = "test-root",
        NameComparison = "OrdinalIgnoreCase",
        ScannerVersion = "1.0",
        PartialIndexFileName = marker,
        ObservedEntryCount = 1,
        CompletedDirectoryCount = 1,
        CompletedDirectoryPrefix = [RelativePath.Root.Value],
    };
}
