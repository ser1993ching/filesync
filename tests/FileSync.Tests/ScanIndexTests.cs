using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;

namespace FileSync.Tests;

/// <summary>
/// 扫描索引（有序段）测试。
///
/// 索引是扫描结果的落盘载体：写完必须重新读取校验，校验不通过不得发布；
/// 读出必须严格按前序遍历序递增，否则 merge-walk 会漏项。
/// </summary>
public class ScanIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filesync-idx-" + Guid.NewGuid().ToString("N"));

    public ScanIndexTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private static ScanEntry Entry(string path, EntryKind kind = EntryKind.File, long length = 10) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = kind,
        Length = length,
        LastWriteTimeUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Attributes = kind == EntryKind.Directory ? FileAttributes.Directory : FileAttributes.Normal,
        FileId = "F1",
    };

    [Fact]
    public async Task Write_And_Read_Round_Trip()
    {
        var path = Path.Combine(_root, "a.idx");
        var epoch = Guid.NewGuid();

        using (var writer = new ScanIndexWriter(path, epoch, "端点A"))
        {
            await writer.WriteAsync(Entry("a"), CancellationToken.None);
            await writer.WriteAsync(Entry("a/b", EntryKind.Directory), CancellationToken.None);
            await writer.WriteAsync(Entry("a/b/c"), CancellationToken.None);

            var summary = await writer.CompleteAsync(CancellationToken.None);

            Assert.True(summary.Verified);
            Assert.Equal(3, summary.EntryCount);
        }

        Assert.True(File.Exists(path));

        using var reader = ScanIndexReader.Open(path);
        var entries = new List<ScanEntry>();
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        Assert.True(reader.IsVerified);
        Assert.Equal(3, reader.FooterEntryCount);
        Assert.Equal(epoch, reader.Header.EpochId);
        Assert.Equal("端点A", reader.Header.EndpointId);
        Assert.Equal(["a", "a/b", "a/b/c"], entries.Select(e => e.Path.Value));
        Assert.Equal(EntryKind.Directory, entries[1].Kind);
        Assert.Equal("F1", entries[0].FileId);
    }

    [Fact]
    public async Task Temp_File_Is_Removed_When_Not_Completed()
    {
        var path = Path.Combine(_root, "b.idx");

        using (var writer = new ScanIndexWriter(path, Guid.NewGuid(), "端点A"))
        {
            await writer.WriteAsync(Entry("a"), CancellationToken.None);
        }

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Corrupted_Payload_Is_Detected_On_Read()
    {
        var path = Path.Combine(_root, "c.idx");

        using (var writer = new ScanIndexWriter(path, Guid.NewGuid(), "端点A"))
        {
            await writer.WriteAsync(Entry("a"), CancellationToken.None);
            await writer.CompleteAsync(CancellationToken.None);
        }

        // 破坏中间的一个字节。
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);

        using var reader = ScanIndexReader.Open(path);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task Truncated_Index_Is_Detected_On_Read()
    {
        var path = Path.Combine(_root, "d.idx");

        using (var writer = new ScanIndexWriter(path, Guid.NewGuid(), "端点A"))
        {
            await writer.WriteAsync(Entry("a"), CancellationToken.None);
            await writer.CompleteAsync(CancellationToken.None);
        }

        var bytes = await File.ReadAllBytesAsync(path);
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length - 4)]);

        using var reader = ScanIndexReader.Open(path);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task Unordered_Index_Is_Rejected()
    {
        var path = Path.Combine(_root, "e.idx");

        using (var writer = new ScanIndexWriter(path, Guid.NewGuid(), "端点A"))
        {
            // 故意乱序写入。
            await writer.WriteAsync(Entry("b"), CancellationToken.None);
            await writer.WriteAsync(Entry("a"), CancellationToken.None);
            await writer.CompleteAsync(CancellationToken.None);
        }

        using var reader = ScanIndexReader.Open(path);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in reader.ReadEntriesAsync(CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public void Foreign_File_Is_Rejected()
    {
        var path = Path.Combine(_root, "f.idx");
        File.WriteAllText(path, "not a scan index");

        Assert.Throws<InvalidDataException>(() => ScanIndexReader.Open(path));
    }
}
