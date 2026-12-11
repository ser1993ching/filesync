using FileSync.Abstractions.State;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// Journal 语义回归门禁。对应阶段 0 实验二（docs/experiments/02-journal-crash-recovery.md）。
/// </summary>
public class JournalTests : IDisposable
{
    private readonly string _root;

    public JournalTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-journal-tests", Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task Append_Then_Replay_RoundTrips_Records()
    {
        var path = NewJournalPath();
        var payloads = new[] { new byte[] { 1, 2, 3 }, Array.Empty<byte>(), new byte[300] };

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < payloads.Length; i++)
            {
                await writer.AppendAsync(StateRecordType.BaseEntryUpserted, $"task-{i}", payloads[i], CancellationToken.None);
            }
        }

        var reader = new JournalReader(path);
        var replayed = new List<StateRecord>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            replayed.Add(record);
        }

        Assert.True(reader.Diagnosis.IsHealthy);
        Assert.Equal(3, replayed.Count);
        Assert.Equal([1L, 2L, 3L], replayed.Select(r => r.Sequence));
        Assert.Equal(["task-0", "task-1", "task-2"], replayed.Select(r => r.TaskId));
        Assert.Equal(payloads[0], replayed[0].Payload.ToArray());
        Assert.Equal(payloads[2], replayed[2].Payload.ToArray());
    }

    [Fact]
    public async Task Replay_Can_Skip_Already_Applied_Records()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 5; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[] { (byte)i }, CancellationToken.None);
            }
        }

        var reader = new JournalReader(path);
        var replayed = new List<long>();
        await foreach (var record in reader.ReplayAsync(3, CancellationToken.None))
        {
            replayed.Add(record.Sequence);
        }

        Assert.Equal([4L, 5L], replayed);
    }

    [Fact]
    public async Task Append_Never_Rewrites_Existing_Bytes()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[128], CancellationToken.None);
        }

        var lengthAfterFirst = new FileInfo(path).Length;
        var prefix = await File.ReadAllBytesAsync(path);

        using (var writer = new JournalWriter(path))
        {
            await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[128], CancellationToken.None);
        }

        var after = await File.ReadAllBytesAsync(path);
        Assert.True(after.Length > lengthAfterFirst);
        Assert.Equal(prefix, after[..prefix.Length]);
    }

    [Fact]
    public async Task Tail_Truncation_Is_Reported_And_Recoverable()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 4; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[64], CancellationToken.None);
            }
        }

        var fullLength = new FileInfo(path).Length;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(fullLength - 10);
        }

        var reader = new JournalReader(path);
        var replayed = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            replayed.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.HasTailTruncation);
        Assert.False(reader.Diagnosis.RequiresReadOnlyDiagnosis);
        Assert.Equal([1L, 2L, 3L], replayed);

        var recovery = await new JournalReader(path).RecoverAsync(CancellationToken.None);
        Assert.True(recovery.IsHealthy);

        var afterRecovery = new JournalReader(path);
        var recovered = new List<long>();
        await foreach (var record in afterRecovery.ReplayAsync(0, CancellationToken.None))
        {
            recovered.Add(record.Sequence);
        }

        Assert.True(afterRecovery.Diagnosis.IsHealthy);
        Assert.Equal([1L, 2L, 3L], recovered);
    }

    [Fact]
    public async Task Mid_File_Corruption_Requires_ReadOnly_Diagnosis_And_Is_Not_Truncated()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 5; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[64], CancellationToken.None);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path);
        bytes[JournalFormat.HeaderSize + 8] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);

        var reader = new JournalReader(path);
        var replayed = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            replayed.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.RequiresReadOnlyDiagnosis);
        Assert.NotNull(reader.Diagnosis.CorruptAtOffset);
        Assert.Empty(replayed);

        var lengthBefore = new FileInfo(path).Length;
        var recovery = await new JournalReader(path).RecoverAsync(CancellationToken.None);
        Assert.True(recovery.RequiresReadOnlyDiagnosis);
        Assert.Equal(lengthBefore, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Sequence_Gap_Is_Detected()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            for (var i = 0; i < 4; i++)
            {
                await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[32], CancellationToken.None);
            }
        }

        var bytes = await File.ReadAllBytesAsync(path);
        var recordSize = JournalFormat.HeaderSize + 32 + "task".Length;
        var withoutSecond = bytes.AsSpan(0, recordSize).ToArray().Concat(bytes.AsSpan(recordSize * 2).ToArray()).ToArray();
        await File.WriteAllBytesAsync(path, withoutSecond);

        var reader = new JournalReader(path);
        var replayed = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            replayed.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.RequiresReadOnlyDiagnosis);
        Assert.Equal([1L], replayed);
    }

    [Fact]
    public async Task Oversized_Payload_Is_Rejected()
    {
        var path = NewJournalPath();

        using var writer = new JournalWriter(path);
        var payload = new byte[JournalFormat.MaxPayloadLength + 1];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await writer.AppendAsync(StateRecordType.BaseEntryUpserted, "task", payload, CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_Record_Version_Is_Rejected_Instead_Of_Silently_Skipped()
    {
        var path = NewJournalPath();

        using (var writer = new JournalWriter(path))
        {
            await writer.AppendAsync(StateRecordType.OperationCompleted, "task", new byte[16], CancellationToken.None);
        }

        var bytes = await File.ReadAllBytesAsync(path);
        bytes[JournalFormat.OffsetFormatVersion] = 99;
        await File.WriteAllBytesAsync(path, bytes);

        var reader = new JournalReader(path);
        var replayed = new List<long>();
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            replayed.Add(record.Sequence);
        }

        Assert.True(reader.Diagnosis.RequiresReadOnlyDiagnosis);
        Assert.Contains("版本", reader.Diagnosis.CorruptReason!, StringComparison.Ordinal);
        Assert.Empty(replayed);
    }
}
