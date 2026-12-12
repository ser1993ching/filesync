using FileSync.Abstractions.Endpoints;
using FileSync.Storage.Recycle;

namespace FileSync.Tests;

/// <summary>
/// 回收区保留策略（`docs/任务计划.md` T1.5 第 5 条：字节上限 + 保留天数双阈值）。
///
/// 三条底线：
/// 1. 超期条目可删，未超期的不删；
/// 2. 超字节上限时按**最旧优先**继续删；
/// 3. **仍被 Operation 引用的条目一律不删**（误删保护）。
/// </summary>
public sealed class RecycleCleanupTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static FakeEndpoint Endpoint() => new();

    private static RecycleArea Area(FakeEndpoint endpoint) =>
        new(endpoint, new RecycleLayout { StateRoot = "/fake-state" }, () => Now);

    [Fact]
    public async Task Cleanup_DeletesExpiredEntriesAndKeepsFreshOnes()
    {
        var endpoint = Endpoint()
            .AddRecycleEntry("op-old", "old.txt", new byte[100], Now.AddDays(-40))
            .AddRecycleEntry("op-fresh", "fresh.txt", new byte[100], Now.AddDays(-2));

        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(1, report.DeletedCount);
        Assert.Equal(100, report.DeletedBytes);
        Assert.Equal(1, report.SkippedRetainedCount);
        Assert.Equal(1, endpoint.RecycleCount);
        Assert.False(endpoint.RecycleExists(EntryPath("op-old", "old.txt", Now.AddDays(-40))));
        Assert.True(endpoint.RecycleExists(EntryPath("op-fresh", "fresh.txt", Now.AddDays(-2))));
    }

    [Fact]
    public async Task Cleanup_DeletesOldestFirstWhenOverByteCap()
    {
        var endpoint = Endpoint()
            .AddRecycleEntry("op-1", "a.bin", new byte[100], Now.AddDays(-3))
            .AddRecycleEntry("op-2", "b.bin", new byte[100], Now.AddDays(-2))
            .AddRecycleEntry("op-3", "c.bin", new byte[100], Now.AddDays(-1));

        // 上限 150 字节：删掉最旧的 100 字节后仍超限，再删一条 → 剩 100 字节。
        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 0, MaxBytes = 150 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(2, report.DeletedCount);
        Assert.Equal(200, report.DeletedBytes);
        Assert.Equal(100, report.RemainingBytes);

        // 最旧的两条被删，最新的保留。
        Assert.False(endpoint.RecycleExists(EntryPath("op-1", "a.bin", Now.AddDays(-3))));
        Assert.False(endpoint.RecycleExists(EntryPath("op-2", "b.bin", Now.AddDays(-2))));
        Assert.True(endpoint.RecycleExists(EntryPath("op-3", "c.bin", Now.AddDays(-1))));
    }

    [Fact]
    public async Task Cleanup_NeverDeletesEntriesReferencedByAnOperation()
    {
        // 误删保护：仍在途的操作所引用的回收条目不得被清理，哪怕它已超期。
        var endpoint = Endpoint()
            .AddRecycleEntry("op-live", "live.txt", new byte[100], Now.AddDays(-100))
            .AddRecycleEntry("op-dead", "dead.txt", new byte[100], Now.AddDays(-100));

        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0 },
            new HashSet<string>(StringComparer.Ordinal) { "op-live" },
            null,
            CancellationToken.None);

        Assert.Equal(1, report.DeletedCount);
        Assert.Equal(1, report.SkippedReferencedCount);
        Assert.True(endpoint.RecycleExists(EntryPath("op-live", "live.txt", Now.AddDays(-100))));
        Assert.False(endpoint.RecycleExists(EntryPath("op-dead", "dead.txt", Now.AddDays(-100))));
    }

    [Fact]
    public async Task Cleanup_RespectsMaxEntriesPerRun()
    {
        var endpoint = Endpoint();
        for (var i = 0; i < 5; i++)
        {
            endpoint.AddRecycleEntry($"op-{i}", $"f{i}.txt", new byte[10], Now.AddDays(-100 - i));
        }

        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30, MaxBytes = 0, MaxEntriesPerRun = 2 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(2, report.DeletedCount);
        Assert.Equal(3, endpoint.RecycleCount);
    }

    [Fact]
    public async Task Cleanup_IsDisabledWhenPolicyIsOff()
    {
        var endpoint = Endpoint()
            .AddRecycleEntry("op-old", "old.txt", new byte[100], Now.AddDays(-400));

        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { Enabled = false, RetentionDays = 1 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(1, endpoint.RecycleCount);
    }

    [Fact]
    public async Task Cleanup_ReportsEachDeletedEntryToTheAuditCallback()
    {
        var endpoint = Endpoint()
            .AddRecycleEntry("op-old", "old.txt", new byte[10], Now.AddDays(-100));

        var audited = new List<string>();

        await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 30 },
            new HashSet<string>(StringComparer.Ordinal),
            (entry, _) =>
            {
                audited.Add(entry.Path.Value);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        var single = Assert.Single(audited);
        Assert.Contains("op-old", single, StringComparison.Ordinal);
        Assert.Contains("old.txt", single, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cleanup_SkipsWhenEndpointHasNoRecycleArea()
    {
        var endpoint = new FakeEndpoint { RecycleRootPath = string.Empty };

        var report = await Area(endpoint).CleanupAsync(
            new RecycleCleanupPolicy { RetentionDays = 1 },
            new HashSet<string>(StringComparer.Ordinal),
            null,
            CancellationToken.None);

        Assert.Equal(0, report.DeletedCount);
        Assert.Equal(0, report.TotalBytes);
    }

    private static RecyclePath EntryPath(string operationId, string name, DateTimeOffset createdAtUtc) =>
        RecyclePath.ForOperation(createdAtUtc, operationId, name);
}
