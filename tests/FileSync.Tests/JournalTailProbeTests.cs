using FileSync.Abstractions.State;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// journal 尾部探测（内存优化 L2 的第一刀）。
///
/// ### 为什么要有这个
///
/// 打开写入器前只需要一个数字（下一个序号），旧实现却是**整本重放**：
/// 10 万条记录、几十 MB 文件，光这一下就分配几十 MB —— 而这些字节用完即扔。
/// 尾部探测只读文件末尾一段（≤ 头 + TaskId + 最大 payload）就拿到同一个数字。
///
/// ### 门禁口径
///
/// 探测必须和整本重放**给出同一个答案**；拿不准时回退整本重放（宁可慢，不可错）。
/// </summary>
public sealed class JournalTailProbeTests : IDisposable
{
    private readonly string _root;

    public JournalTailProbeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-journal-probe", Guid.NewGuid().ToString("N"));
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

    private string NewJournalPath() => Path.Combine(_root, $"segment-{Guid.NewGuid():N}.log");

    private static async Task<long?> ReplayLastSequenceAsync(string path)
    {
        var reader = new JournalReader(path);
        long last = 0;
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            last = record.Sequence;
        }

        return last == 0 ? 1 : last + 1;
    }

    [Fact]
    public async Task 探测出的下一个序号_与整本重放一致()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 25; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[64], CancellationToken.None);
            }
        }

        var probed = await JournalReader.ProbeNextSequenceAsync(path, CancellationToken.None);
        var replayed = await ReplayLastSequenceAsync(path);

        Assert.NotNull(probed);
        Assert.Equal(replayed, probed);
        Assert.Equal(26, probed);
    }

    [Fact]
    public async Task 探测_忽略尾部半写_只认最后一条完整记录()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 4; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[64], CancellationToken.None);
            }
        }

        // 砍掉最后一条记录的一半（模拟追加没落完）。
        var fullLength = new FileInfo(path).Length;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(fullLength - 10);
        }

        var probed = await JournalReader.ProbeNextSequenceAsync(path, CancellationToken.None);
        var replayed = await ReplayLastSequenceAsync(path);

        Assert.NotNull(probed);
        Assert.Equal(replayed, probed);
        Assert.Equal(4, probed);
    }

    [Fact]
    public async Task 探测_空文件与不存在的文件_下一个序号为一()
    {
        var path = NewJournalPath();

        Assert.Equal(1, await JournalReader.ProbeNextSequenceAsync(path, CancellationToken.None));

        await File.WriteAllBytesAsync(path, []);
        Assert.Equal(1, await JournalReader.ProbeNextSequenceAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task 探测_大记录也能落在窗口内()
    {
        var path = NewJournalPath();

        // 单条接近上限的记录：最后一条必须完整落在探测窗口里。
        using (var writer = new JournalWriter(path))
        {
            await writer.AppendAsync(
                StateRecordType.BaseEntryUpserted,
                "task",
                new byte[JournalFormat.MaxPayloadLength - 1024],
                CancellationToken.None);
            await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
        }

        var probed = await JournalReader.ProbeNextSequenceAsync(path, CancellationToken.None);
        var replayed = await ReplayLastSequenceAsync(path);

        Assert.NotNull(probed);
        Assert.Equal(replayed, probed);
        Assert.Equal(3, probed);
    }

    [Fact]
    public async Task 状态存储重开_后续写序号连续()
    {
        var path = NewJournalPath();

        using (var store = new JournalStateStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
            await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
            await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
        }

        using (var store = new JournalStateStore(path))
        {
            var record = await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
            Assert.Equal(4, record.Sequence);
        }

        // 重开后的整本重放必须仍然是连续的（否则下一轮恢复会判「中间损坏」）。
        var reader = new JournalReader(path);
        var sequences = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            sequences.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.IsHealthy);
        Assert.Equal([1L, 2L, 3L, 4L], sequences);
    }

    [Fact]
    public async Task 状态存储_尾部半写恢复后_后续写序号连续()
    {
        var path = NewJournalPath();

        using (var store = new JournalStateStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
            await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
        }

        // 追加没落完：砍掉最后一条的一半。
        var fullLength = new FileInfo(path).Length;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(fullLength - 8);
        }

        using (var store = new JournalStateStore(path))
        {
            // 恢复器先把尾部半写截掉（这一步本来就该做）。
            var recovery = await store.RecoverAsync(CancellationToken.None);
            Assert.True(recovery.Healthy);

            var record = await store.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);

            // 最后一条本来就只写了一半 → 恢复时整条丢弃（不是「保留半条」）。
            // 所以下一个可用序号是 2，不是 3。
            Assert.Equal(2, record.Sequence);
        }

        var reader = new JournalReader(path);
        var sequences = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            sequences.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.IsHealthy);
        Assert.Equal([1L, 2L], sequences);
    }
}
