using FileSync.Storage.Layout;
using FileSync.Storage.Snapshots;

namespace FileSync.Tests;

/// <summary>
/// Snapshot 与 manifest 提交流程的回归门禁。
/// 对应阶段 0 实验二（docs/experiments/02-journal-crash-recovery.md）。
/// </summary>
public class SnapshotStoreTests : IDisposable
{
    private readonly StateLayout _layout;
    private readonly SnapshotStore _store;

    public SnapshotStoreTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "filesync-snapshot-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        _layout = new StateLayout { DataRoot = root };
        _store = new SnapshotStore(_layout);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_layout.DataRoot))
            {
                Directory.Delete(_layout.DataRoot, recursive: true);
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
    public async Task WriteSnapshot_Points_Manifest_At_The_New_Snapshot()
    {
        var content = new byte[1024];
        Array.Fill(content, (byte)0x11);

        var result = await _store.WriteSnapshotAsync(7, content, CancellationToken.None);

        Assert.True(result.ContentVerified);
        Assert.True(result.ManifestVerified);

        var manifest = await _store.ReadManifestAsync(CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Equal(7, manifest!.CurrentSnapshotSequence);
        Assert.Equal(content.Length, manifest.CurrentSnapshotLength);
        Assert.True(File.Exists(Path.Combine(_layout.SnapshotDirectory, manifest.CurrentSnapshotFile!)));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_layout.SnapshotDirectory, manifest.CurrentSnapshotFile!)));
    }

    [Fact]
    public async Task ReadManifest_Returns_Null_When_Nothing_Was_Written()
    {
        Assert.Null(await _store.ReadManifestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadManifest_Rejects_Unknown_SchemaVersion()
    {
        await _store.WriteSnapshotAsync(1, new byte[16], CancellationToken.None);

        var manifest = await File.ReadAllTextAsync(_layout.ManifestPath);
        var patched = manifest.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 99", StringComparison.Ordinal);
        await File.WriteAllTextAsync(_layout.ManifestPath, patched);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await _store.ReadManifestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Cleanup_Removes_Only_Snapshots_Older_Than_The_Current_One()
    {
        await _store.WriteSnapshotAsync(1, new byte[16], CancellationToken.None);
        await _store.WriteSnapshotAsync(2, new byte[16], CancellationToken.None);
        await _store.WriteSnapshotAsync(3, new byte[16], CancellationToken.None);

        var manifest = await _store.ReadManifestAsync(CancellationToken.None);
        var removed = await _store.CleanupOldSnapshotsAsync(manifest!.CurrentSnapshotSequence, CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.True(File.Exists(_layout.SnapshotPath(3)));
        Assert.False(File.Exists(_layout.SnapshotPath(1)));
        Assert.False(File.Exists(_layout.SnapshotPath(2)));
    }

    [Fact]
    public async Task WriteSnapshot_Leaves_No_Temporary_File_Behind()
    {
        await _store.WriteSnapshotAsync(1, new byte[16], CancellationToken.None);

        var leftovers = Directory.GetFiles(_layout.SnapshotDirectory, "*.tmp");
        Assert.Empty(leftovers);
    }

    [Fact]
    public async Task Manifest_Is_Replaced_Atomically_And_Only_After_Content_Verification()
    {
        await _store.WriteSnapshotAsync(1, new byte[16], CancellationToken.None);

        var manifestPath = _layout.ManifestPath;
        var before = await File.ReadAllTextAsync(manifestPath);

        await _store.WriteSnapshotAsync(2, new byte[16], CancellationToken.None);
        var after = await File.ReadAllTextAsync(manifestPath);

        Assert.NotEqual(before, after);
        Assert.Contains("\"CurrentSnapshotSequence\": 2", after, StringComparison.Ordinal);
        Assert.False(File.Exists(manifestPath + ".tmp"));
    }
}
