using System.Text;
using FileSync.Abstractions.State;
using FileSync.Engine.Audit;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// Journal 压缩（work-night-exec/CARD-G-design.md）的门禁。
///
/// 盯三件事：
/// <list type="number">
/// <item>**语义等价**：压缩后的 journal 对每个重放消费者给出的结论必须与压缩前一致；</item>
/// <item>**不许丢证据**：未收敛操作的全部记录、人工待办、永久删除审计必须原样保留；</item>
/// <item>**序号必须连续**：<see cref="JournalReader"/> 会把序号跳跃判成「中间损坏」，
///       所以压缩后要重编号，且压缩完继续追加不能断号。</item>
/// </list>
/// </summary>
public sealed class JournalCompactionTests : IDisposable
{
    private const string TaskId = "compact";

    private readonly string _root;

    private readonly string _journalPath;

    public JournalCompactionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-compact-{Guid.NewGuid():N}"[..28]);
        Directory.CreateDirectory(_root);
        _journalPath = Path.Combine(_root, "state.log");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task 压缩后_未收敛操作与终局记录必须原样保留()
    {
        var store = new JournalStateStore(_journalPath);
        await store.InitializeAsync(CancellationToken.None);

        // 一个已完成的操作：过程记录压缩后应当消失。
        await AppendOpAsync(store, StateRecordType.OperationPrepared, "done-1");
        await AppendOpAsync(store, StateRecordType.OperationCopying, "done-1");
        await AppendOpAsync(store, StateRecordType.OperationCompleted, "done-1");

        // 一个未收敛的操作（模拟断电）：全部记录必须保留。
        await AppendOpAsync(store, StateRecordType.OperationPrepared, "open-1");
        await AppendOpAsync(store, StateRecordType.OperationTempCreated, "open-1");

        // 需要人工处理的操作：丢了就等于「凭空消失的人工待办」。
        await AppendOpAsync(store, StateRecordType.RecoveryRequired, "manual-1");

        // 永久删除审计：删都删了，证据不能跟着压缩一起没。
        await AppendOpAsync(store, StateRecordType.PermanentDeleteRecorded, "perm-1");

        var before = await ReadAllAsync(_journalPath);
        Assert.Equal(7, before.Count);

        // 关键次序：JournalWriter 自己开着写句柄，压缩（原子替换）前必须先关 ——
        // 否则撞的正是 Card D 那类「文件被占用」（Win32 5），只是这次持有者是我们自己。
        store.Dispose();

        var result = await JournalCompactor.CompactAsync(_journalPath, TaskId, CancellationToken.None);

        Assert.True(result.Performed);
        Assert.Equal(7, result.RecordsBefore);
        Assert.Equal(1, result.UnresolvedOperations);
        Assert.True(result.BytesAfter < result.BytesBefore);

        var after = await ReadAllAsync(_journalPath);

        // 头部是压缩标记，序号从头开始连续（reader 已经替我们验过连续性，没抛就是连续）。
        Assert.Equal(StateRecordType.JournalCompacted, after[0].Type);
        Assert.Equal(1, after[0].Sequence);
        for (var i = 0; i < after.Count; i++)
        {
            Assert.Equal(i + 1, after[i].Sequence);
        }

        var open = after.Where(x => ReadOperationId(x) == "open-1").ToArray();
        Assert.Equal(2, open.Length);
        Assert.Equal(StateRecordType.OperationPrepared, open[0].Type);
        Assert.Equal(StateRecordType.OperationTempCreated, open[1].Type);

        Assert.DoesNotContain(after, x => ReadOperationId(x) == "done-1");
        Assert.Single(after, x => x.Type == StateRecordType.RecoveryRequired);
        Assert.Single(after, x => x.Type == StateRecordType.PermanentDeleteRecorded);
    }

    [Fact]
    public async Task 压缩前后_审计状态与可用性标记的结论一致()
    {
        var store = new JournalStateStore(_journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var first = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var second = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

        await store.AppendAsync(StateRecordType.AvailabilityLost, TaskId, Payload("unreachable"), CancellationToken.None);
        await store.AppendAsync(StateRecordType.AvailabilityRecovered, TaskId, Payload("ok"), CancellationToken.None);

        await AuditMarker.MarkAuditPerformedAsync(store, TaskId, first, 0, "first", CancellationToken.None);
        await AuditMarker.MarkDeferredAsync(store, TaskId, second, 1, CancellationToken.None);
        await AuditMarker.MarkDeferredAsync(store, TaskId, second, 2, CancellationToken.None);
        await AuditMarker.MarkDeferredAsync(store, TaskId, second, 3, CancellationToken.None);

        var auditBefore = await AuditMarker.ReadStateAsync(store, CancellationToken.None);
        var before = await ReadAllAsync(_journalPath);
        store.Dispose();

        var result = await JournalCompactor.CompactAsync(_journalPath, TaskId, CancellationToken.None);
        Assert.True(result.Performed);

        using var reopened = new JournalStateStore(_journalPath);
        await reopened.InitializeAsync(CancellationToken.None);

        var auditAfter = await AuditMarker.ReadStateAsync(reopened, CancellationToken.None);
        Assert.Equal(auditBefore.LastAuditUtc, auditAfter.LastAuditUtc);
        Assert.Equal(auditBefore.RunsSinceLastAudit, auditAfter.RunsSinceLastAudit);

        var after = await ReadAllAsync(_journalPath);

        // 可用性标记必须各留最后一条：补偿标记靠「最后一条 Lost」与「最后一条 Recovered」的先后
        // 判断当前该不该禁删 —— 少留任一条，判定就会翻面。
        var lost = Assert.Single(after, x => x.Type == StateRecordType.AvailabilityLost);
        var recovered = Assert.Single(after, x => x.Type == StateRecordType.AvailabilityRecovered);
        Assert.True(lost.Sequence < recovered.Sequence, $"压缩后顺序必须保持「先断后通」，否则删除权限判定反转（实际 lost={lost.Sequence}, recovered={recovered.Sequence}，全部={string.Join(",", after.Select(x => $"{x.Sequence}:{x.Type}"))}）");

        // 审计：FullAuditPerformed 只留一条，AuditDeferred 只留最后一条。
        Assert.Single(after, x => x.Type == StateRecordType.FullAuditPerformed);
        Assert.Single(after, x => x.Type == StateRecordType.AuditDeferred);
        // 标记类记录只丢「非最后一条」：本用例里 3 条 AuditDeferred 丢 2 条，
        // 多出来的 1 条是压缩标记本身，所以净减 1。
        Assert.Equal(before.Count - 1, after.Count);
    }

    [Fact]
    public async Task 压缩后再追加_序号仍连续且新记录可读()
    {
        var store = new JournalStateStore(_journalPath);
        await store.InitializeAsync(CancellationToken.None);

        await AppendOpAsync(store, StateRecordType.OperationPrepared, "done-2");
        await AppendOpAsync(store, StateRecordType.OperationCompleted, "done-2");
        await AppendOpAsync(store, StateRecordType.OperationPrepared, "open-2");

        // 走 store 的入口：它保证「先关 writer 再压缩」，压缩后 writer 从新序号重建。
        var result = await store.CompactAsync(TaskId, CancellationToken.None);
        Assert.True(result.Performed);

        // 同一实例继续追加：writer 必须按新序号接续，否则重放会判「序号不连续」。
        await store.AppendAsync(StateRecordType.TaskMetadata, TaskId, Payload("after-compact"), CancellationToken.None);
        store.Dispose();

        var records = await ReadAllAsync(_journalPath);
        Assert.Equal(StateRecordType.TaskMetadata, records[^1].Type);

        for (var i = 0; i < records.Count; i++)
        {
            Assert.Equal(i + 1, records[i].Sequence);
        }
    }

    [Fact]
    public async Task 没有可丢记录时不重写文件()
    {
        var store = new JournalStateStore(_journalPath);
        await store.InitializeAsync(CancellationToken.None);

        await AppendOpAsync(store, StateRecordType.OperationPrepared, "open-3");
        await AppendOpAsync(store, StateRecordType.OperationTempCreated, "open-3");
        store.Dispose();

        var result = await JournalCompactor.CompactAsync(_journalPath, TaskId, CancellationToken.None);

        // 全部记录都属于未收敛操作 → 一条都丢不掉 → 不做无意义的替换。
        Assert.False(result.Performed);
        Assert.Equal(result.RecordsBefore, result.RecordsAfter);
        Assert.Equal(2, (await ReadAllAsync(_journalPath)).Count);
    }

    [Fact]
    public async Task journal中间损坏时拒绝压缩()
    {
        using (var writer = new JournalWriter(_journalPath, flushEachRecord: false, startSequence: 1))
        {
            await writer.AppendAsync(StateRecordType.OperationPrepared, TaskId, Payload("aaa"), CancellationToken.None);
            writer.FlushToDisk();
        }

        // 中间插一段垃圾字节：再之后的记录虽然完整，但 reader 会在跳跃处判定「中间损坏」。
        await File.AppendAllBytesAsync(_journalPath, Encoding.ASCII.GetBytes("this-is-not-a-record--------"));
        using (var writer = new JournalWriter(_journalPath, flushEachRecord: false, startSequence: 2))
        {
            await writer.AppendAsync(StateRecordType.OperationCompleted, TaskId, Payload("aaa"), CancellationToken.None);
            writer.FlushToDisk();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => JournalCompactor.CompactAsync(_journalPath, TaskId, CancellationToken.None));
    }

    private static async Task AppendOpAsync(JournalStateStore store, StateRecordType type, string operationId) =>
        await store.AppendAsync(type, TaskId, Payload(operationId), CancellationToken.None);

    /// <summary>操作类记录的载荷约定：<c>OperationId</c> 属性（与 Executor 一致）。</summary>
    private static byte[] Payload(string operationId) =>
        Encoding.UTF8.GetBytes($"{{\"OperationId\":\"{operationId}\"}}");

    private static string? ReadOperationId(StateRecord record)
    {
        using var document = System.Text.Json.JsonDocument.Parse(record.Payload);
        return document.RootElement.TryGetProperty("OperationId", out var value) ? value.GetString() : null;
    }

    private static async Task<List<StateRecord>> ReadAllAsync(string path)
    {
        var records = new List<StateRecord>();
        var reader = new JournalReader(path);
        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            records.Add(record);
        }

        Assert.False(reader.Diagnosis.RequiresReadOnlyDiagnosis, string.Join("; ", reader.Diagnosis.Diagnostics));
        Assert.Equal(0, reader.Diagnosis.TruncatedBytes);
        return records;
    }
}
