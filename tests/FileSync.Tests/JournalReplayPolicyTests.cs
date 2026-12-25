using System.Text;
using FileSync.Abstractions.State;
using FileSync.Engine.Recovery;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// journal 重放策略门禁（WORKLOG §150，L2「减少整本重放」）。
///
/// 策略只裁剪「内存里物化多少载荷」，不改变记录条数、顺序、序号连续性校验与 CRC 校验结果。
/// 这里把这条红线钉死：任何裁剪都必须能被外部观察到「记录本身一个不少、一个不多」。
/// </summary>
public class JournalReplayPolicyTests : IDisposable
{
    private readonly string _root;

    public JournalReplayPolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-replay-policy-tests", Guid.NewGuid().ToString("N"));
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

    /// <summary>写一组 journal 记录（同一个写入器，序号连续）。</summary>
    private static async Task WriteAsync(
        string path,
        params (StateRecordType Type, string TaskId, byte[] Payload)[] records)
    {
        using var writer = new JournalWriter(path);
        foreach (var (type, taskId, payload) in records)
        {
            await writer.AppendAsync(type, taskId, payload, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ValidateOnly_Keeps_Sequences_And_Types_But_Omits_TaskId_And_Payload()
    {
        var path = NewJournalPath();
        await WriteAsync(
            path,
            (StateRecordType.BaseEntryUpserted, "task-a", new byte[] { 1, 2, 3 }),
            (StateRecordType.OperationCompleted, "task-b", new byte[] { 4, 5 }));

        var reader = new JournalReader(path);
        var replayed = new List<StateRecord>();
        await foreach (var record in reader.ReplayAsync(0, JournalReplayPolicy.ValidateOnly, CancellationToken.None))
        {
            replayed.Add(record);
        }

        Assert.True(reader.Diagnosis.IsHealthy);

        // 记录一条不少、顺序与序号不变。
        Assert.Equal(2, replayed.Count);
        Assert.Equal([1L, 2L], replayed.Select(r => r.Sequence));
        Assert.Equal(
            [StateRecordType.BaseEntryUpserted, StateRecordType.OperationCompleted],
            replayed.Select(r => r.Type));

        // 载荷与 taskId 不物化。
        Assert.All(replayed, r => Assert.Equal(string.Empty, r.TaskId));
        Assert.All(replayed, r => Assert.True(r.Payload.IsEmpty));
    }

    [Fact]
    public async Task PayloadTypeFilter_Materializes_Only_Matching_Payloads()
    {
        var path = NewJournalPath();
        await WriteAsync(
            path,
            (StateRecordType.OperationCompleted, "task", new byte[] { 7 }),
            (StateRecordType.BaseEntryUpserted, "task", new byte[] { 8 }));

        var reader = new JournalReader(path);
        var replayed = new List<StateRecord>();
        var policy = JournalReplayPolicy.PayloadTypes([StateRecordType.OperationCompleted], materializeTaskId: false);
        await foreach (var record in reader.ReplayAsync(0, policy, CancellationToken.None))
        {
            replayed.Add(record);
        }

        Assert.Equal(2, replayed.Count);
        Assert.Equal(new byte[] { 7 }, replayed[0].Payload.ToArray());
        Assert.True(replayed[1].Payload.IsEmpty);
    }

    [Fact]
    public async Task All_Policy_Matches_Unfiltered_Replay()
    {
        var path = NewJournalPath();
        await WriteAsync(
            path,
            (StateRecordType.OperationCompleted, "task-a", new byte[] { 1 }),
            (StateRecordType.BaseEntryUpserted, "task-b", new byte[] { 2, 3 }));

        var expected = new List<StateRecord>();
        var plain = new JournalReader(path);
        await foreach (var record in plain.ReplayAsync(0, CancellationToken.None))
        {
            expected.Add(record);
        }

        var actual = new List<StateRecord>();
        var reader = new JournalReader(path);
        await foreach (var record in reader.ReplayAsync(0, JournalReplayPolicy.All, CancellationToken.None))
        {
            actual.Add(record);
        }

        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Sequence, actual[i].Sequence);
            Assert.Equal(expected[i].Type, actual[i].Type);
            Assert.Equal(expected[i].TaskId, actual[i].TaskId);
            Assert.Equal(expected[i].Payload.ToArray(), actual[i].Payload.ToArray());
        }
    }

    [Fact]
    public async Task JournalStateStore_Honors_Replay_Policy()
    {
        var path = NewJournalPath();
        await WriteAsync(path, (StateRecordType.OperationCompleted, "task", new byte[] { 5 }));

        using var store = new JournalStateStore(path);
        var replayed = new List<StateRecord>();
        await foreach (var record in store.ReplayAsync(0, JournalReplayPolicy.ValidateOnly, CancellationToken.None))
        {
            replayed.Add(record);
        }

        Assert.Single(replayed);
        Assert.True(replayed[0].Payload.IsEmpty);
        Assert.Equal(string.Empty, replayed[0].TaskId);
    }

    [Fact]
    public async Task RecoveryIndex_Keeps_Operation_When_Some_Records_Are_Unreadable()
    {
        // 「轻量可读、完整不可读」：OperationId 是字符串（轻量 DTO 能读），
        // ExpectedLength 写成了字符串（完整 DTO 读不了）。
        var broken = Encoding.UTF8.GetBytes("""{"OperationId":"op-1","ExpectedLength":"not-a-number"}""");
        var good = Encoding.UTF8.GetBytes("""{"OperationId":"op-1","Path":"f.txt","Action":"Copy"}""");

        var records = new List<StateRecord>
        {
            Record(1, StateRecordType.OperationPrepared, broken),
            Record(2, StateRecordType.OperationCopying, good),
        };

        var index = await RecoveryJournalIndex.BuildAsync(Records(records), CancellationToken.None);

        Assert.Equal(1, index.UnreadableOperationRecords);
        var pending = Assert.Single(index.PendingOperations);
        Assert.Equal("op-1", pending.OperationId);
        Assert.Equal("f.txt", pending.Path.Value);
    }

    [Fact]
    public async Task RecoveryIndex_Drops_Operation_When_No_Record_Can_Be_Parsed()
    {
        // 整块都读不出来 → 无法归属 → 不登记为待恢复（与优化前的口径一致）。
        var broken = Encoding.UTF8.GetBytes("""{"OperationId":"op-2","ExpectedLength":"not-a-number"}""");

        var records = new List<StateRecord>
        {
            Record(1, StateRecordType.OperationPrepared, broken),
        };

        var index = await RecoveryJournalIndex.BuildAsync(Records(records), CancellationToken.None);

        Assert.Equal(1, index.UnreadableOperationRecords);
        Assert.Empty(index.PendingOperations);
    }

    private static StateRecord Record(long sequence, StateRecordType type, byte[] payload) => new()
    {
        Sequence = sequence,
        Type = type,
        TaskId = "task",
        Payload = payload,
        Checksum = 0,
        WrittenAtUtc = DateTimeOffset.UnixEpoch,
    };

    private static async IAsyncEnumerable<StateRecord> Records(List<StateRecord> records)
    {
        foreach (var record in records)
        {
            yield return record;
        }

        await Task.CompletedTask;
    }
}
