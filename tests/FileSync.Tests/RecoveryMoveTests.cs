using System.Security.Cryptography;
using System.Text.Json;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.State;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Recovery;
using FileSync.Engine.State;

namespace FileSync.Tests;

/// <summary>
/// 改名就地搬移的**启动恢复**（详案 §5.6）。
///
/// 判定必须严格按证据分支：证据不足时判 RecoveryRequired，禁止猜测。
/// </summary>
public sealed class RecoveryMoveTests
{
    private const string TaskId = "task-recovery-move";

    [Fact]
    public async Task 搬成了_新路径是预期内容且旧路径已消失_补记记录并写基线()
    {
        var content = Encoding("内容");
        var source = new FakeEndpoint().AddFile("new.txt", content);

        // 目标端：新路径已是预期内容（旧路径已被搬走）。
        var target = new FakeEndpoint().AddFile("new.txt", content);

        var item = MoveItem(content);
        var journal = new InMemoryStateStore();

        // 崩溃点：搬移已经发生，但 journal 还没记 TargetCommitted。
        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.AlreadyCommitted, outcome.Decision);
            Assert.True(outcome.Resolved);
            Assert.False(outcome.RequiresManualRecovery);
            Assert.True(report.BaseAdvanced);

            Assert.Contains(StateRecordType.OperationTargetCommitted, journal.Types);
            Assert.Contains(StateRecordType.OperationCompleted, journal.Types);

            // 基线：新路径一条新条目 + 旧路径一条墓碑。
            var baseline = await ReadBaseAsync(basePath);
            Assert.Equal(2, baseline.Count);

            var newEntry = baseline.Single(entry => entry.Path.Value == "new.txt");
            Assert.False(newEntry.IsTombstone);
            Assert.Equal(HashOf(content), newEntry.FullHash);

            var oldEntry = baseline.Single(entry => entry.Path.Value == "old.txt");
            Assert.True(oldEntry.IsTombstone);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 没搬成_旧路径还在新路径不在_判定为重扫重来()
    {
        var content = Encoding("内容");
        var source = new FakeEndpoint().AddFile("new.txt", content);
        var target = new FakeEndpoint().AddFile("old.txt", content);

        var item = MoveItem(content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.NothingToDo, outcome.Decision);
        Assert.True(outcome.RequiresRescan);
        Assert.False(outcome.RequiresManualRecovery);
    }

    [Fact]
    public async Task 旧路径与新路径都在_新路径是预期内容_判为已提交且不写旧墓碑()
    {
        var content = Encoding("内容");
        var source = new FakeEndpoint().AddFile("new.txt", content);
        var target = new FakeEndpoint().AddFile("new.txt", content).AddFile("old.txt", content);

        var item = MoveItem(content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var basePath = NewBasePath();
        try
        {
            var report = await new StartupRecovery().RecoverAsync(
                CreateTask(source, target), journal, new BaseStore(basePath), CancellationToken.None);

            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(RecoveryDecision.AlreadyCommitted, outcome.Decision);
            Assert.False(outcome.RequiresManualRecovery);

            // 旧路径**还在** → 不能写墓碑（写了下一轮会把旧文件复活）。
            var baseline = await ReadBaseAsync(basePath);
            var only = Assert.Single(baseline);
            Assert.Equal("new.txt", only.Path.Value);
            Assert.False(only.IsTombstone);
        }
        finally
        {
            DeleteFile(basePath);
        }
    }

    [Fact]
    public async Task 两个都不在_判为重扫重来_不把用户永久挡在门外()
    {
        var content = Encoding("内容");
        var source = new FakeEndpoint().AddFile("new.txt", content);
        var target = new FakeEndpoint();

        var item = MoveItem(content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        // 搬移从不销毁源端那份 → 新路径不在就意味着下一轮会重新同步，没有数据风险。
        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.NothingToDo, outcome.Decision);
        Assert.True(outcome.RequiresRescan);
        Assert.False(outcome.RequiresManualRecovery);
        Assert.Equal(0, report.ManualRecoveryCount);
    }

    [Fact]
    public async Task 新路径存在但内容不是预期那份_判为目标被改_停手重扫()
    {
        var content = Encoding("内容");
        var source = new FakeEndpoint().AddFile("new.txt", content);
        var target = new FakeEndpoint().AddFile("new.txt", "别人的内容"u8.ToArray());

        var item = MoveItem(content);
        var journal = new InMemoryStateStore();

        await AppendAsync(journal, StateRecordType.OperationPrepared, item);

        var report = await new StartupRecovery().RecoverAsync(
            CreateTask(source, target), journal, null, CancellationToken.None);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.TargetChanged, outcome.Decision);
        Assert.True(outcome.RequiresRescan);
        Assert.False(outcome.RequiresManualRecovery);
    }

    // ---------------------------------------------------------------- 辅助

    private static byte[] Encoding(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    private static string HashOf(byte[] content) => Convert.ToHexString(SHA256.HashData(content));

    private static SyncPlanItem MoveItem(byte[] content)
    {
        var operationId = "op-move-" + Guid.NewGuid().ToString("N")[..8];

        return new SyncPlanItem
        {
            OperationId = operationId,
            TaskId = TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.Move,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("new.txt"),
            MoveSourcePath = RelativePath.Parse("old.txt"),
            ExpectedSourceFingerprint = ContentFingerprint.Full(HashOf(content), content.Length),
            ExpectedTargetFingerprint = ContentFingerprint.Full(HashOf(content), content.Length),
            ExpectedLength = content.Length,
            TargetExpectedToExist = false,
            RenameCleanup = true,
        };
    }

    private static async Task AppendAsync(
        IStateStore journal,
        StateRecordType type,
        SyncPlanItem item)
    {
        var payload = new OperationJournalPayload
        {
            Action = item.Action.ToString(),
            OperationId = item.OperationId,
            Path = item.RelativePath.Value,
            ExpectedHash = item.ExpectedSourceFingerprint?.Value,
            ExpectedLength = item.ExpectedLength,
            ExpectedTargetHash = item.ExpectedTargetFingerprint?.Value,
            ExpectedTargetLength = item.ExpectedTargetFingerprint?.Length ?? 0,
            TargetExpectedToExist = item.TargetExpectedToExist,
            MoveSourcePath = item.MoveSourcePath?.Value,
            Side = "b",
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await journal.AppendAsync(type, item.TaskId, bytes, CancellationToken.None);
    }

    private static SyncTask CreateTask(FakeEndpoint source, FakeEndpoint target) => new()
    {
        TaskId = TaskId,
        Name = "recovery-move-test",
        EndpointA = source,
        EndpointB = target,
    };

    private static async Task<List<ScanEntry>> ReadBaseAsync(string basePath)
    {
        var entries = new List<ScanEntry>();
        await foreach (var entry in new BaseStore(basePath).ReadAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static string NewBasePath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-recovery-move-{Guid.NewGuid():N}.base");

    private static void DeleteFile(string path)
    {
        foreach (var candidate in new[] { path, path + ".tmp" })
        {
            if (File.Exists(path))
            {
                File.Delete(candidate);
            }
        }
    }
}
