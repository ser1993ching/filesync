using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Availability;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;

namespace FileSync.Tests;

/// <summary>
/// T2.3：端点不可达时的外层退避重试（真实 NTFS + 真实 WindowsFileSystemEndpoint）。
///
/// 盯三件事：
/// <list type="number">
/// <item>可用性丢失要**真的重试整轮**，恢复后这一轮必须正常收敛；</item>
/// <item>预算用尽就直接抛端点错误，**不允许**留下半个结果（尤其不许吞掉端点错误）；</item>
/// <item>权限拒绝这类路径局部错误**不重试** —— 重试它只会把一个用户锁着的文件放大成整轮卡住。</item>
/// </list>
///
/// 等待策略全部注入成空操作：生产预算是 60 秒（按实验五标定），
/// 测试不能真的把生产预算睡完。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SyncEngineRetryTests : IDisposable
{
    private readonly string _rootA;

    private readonly string _rootB;

    private readonly string _state;

    private readonly TaskWorkspace _workspace;

    private readonly SyncTask _task;

    public SyncEngineRetryTests()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "filesync-retry-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(basePath, "A");
        _rootB = Path.Combine(basePath, "B");
        _state = Path.Combine(basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-retry",
            Name = "retry",
            EndpointA = endpointA,
            EndpointB = endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        var basePath = Path.GetDirectoryName(_rootA)!;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(basePath))
                {
                    Directory.Delete(basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 断线两次后恢复_整轮重试并收敛()
    {
        File.WriteAllText(Path.Combine(_rootA, "hello.txt"), "你好，FileSync");

        var flaky = new FlakyEndpoint(_task.EndpointA, failuresBeforeRecovery: 2, EndpointErrorKind.EndpointUnavailable);
        var task = _task with { EndpointA = flaky };

        var engine = new SyncEngine(Options(maxAttempts: 5));

        var result = await engine.RunAsync(task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        // 1. 真的重试了两轮（不是「一次就过、恰好没失败」）。
        Assert.Equal(2, result.RetryAttempts);
        Assert.True(result.DestructiveAllowed);

        // 2. 恢复后这一轮正常收敛：文件复制过去、基线推进。
        Assert.True(File.Exists(Path.Combine(_rootB, "hello.txt")));
        Assert.True(result.BaseAdvanced);

        // 3. 恢复后两侧都回到健康。
        Assert.Equal(EndpointAvailability.Healthy, result.AvailabilityA.State);
        Assert.Equal(EndpointAvailability.Healthy, result.AvailabilityB.State);
    }

    [Fact]
    public async Task 重试预算用尽_直接抛端点错误_不留半个结果()
    {
        File.WriteAllText(Path.Combine(_rootA, "hello.txt"), "内容");

        var broken = new FlakyEndpoint(_task.EndpointA, failuresBeforeRecovery: int.MaxValue, EndpointErrorKind.EndpointUnavailable);
        var task = _task with { EndpointA = broken };

        var engine = new SyncEngine(Options(maxAttempts: 1));

        var exception = await Assert.ThrowsAsync<EndpointException>(
            () => engine.RunAsync(task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        Assert.Equal(EndpointErrorKind.EndpointUnavailable, exception.Kind);

        // 不可达期间绝不产生任何结果：B 侧什么都没有，也没有基线。
        Assert.False(File.Exists(Path.Combine(_rootB, "hello.txt")));
        Assert.False(File.Exists(_workspace.BaseStore.BasePath));
    }

    [Fact]
    public async Task 权限拒绝不重试_只试一次就停手()
    {
        File.WriteAllText(Path.Combine(_rootA, "hello.txt"), "内容");

        var denied = new FlakyEndpoint(_task.EndpointA, failuresBeforeRecovery: int.MaxValue, EndpointErrorKind.AccessDenied);
        var task = _task with { EndpointA = denied };

        var engine = new SyncEngine(Options(maxAttempts: 5));

        var exception = await Assert.ThrowsAsync<EndpointException>(
            () => engine.RunAsync(task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        Assert.Equal(EndpointErrorKind.AccessDenied, exception.Kind);

        // 只枚举了一次：权限问题重试没有意义（规范 §10 明确不无限重试）。
        Assert.Equal(1, denied.EnumerateCalls);
    }

    // ---------------------------------------------------------------- 恢复后补偿对账（F04/F05）

    [Fact]
    public async Task 断线后下一轮_强制全量且仍禁止删除_再下一轮才恢复删除()
    {
        // 基线：A 有 keep.txt，B 有 b-only.txt → 双向补齐，两端各两份。
        File.WriteAllText(Path.Combine(_rootA, "keep.txt"), "A 独有");
        File.WriteAllText(Path.Combine(_rootB, "b-only.txt"), "只存在于 B");

        var first = await new SyncEngine(Options(maxAttempts: 1))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.True(first.DestructiveAllowed);
        Assert.False(first.CompensationPending);
        Assert.False(first.ForcedFullScan);
        Assert.True(File.Exists(Path.Combine(_rootB, "keep.txt")));

        // 1) 断线轮：A 一直不可达 → 抛端点错误，并把「断过线」落进 journal。
        var brokenTask = _task with
        {
            EndpointA = new FlakyEndpoint(_task.EndpointA, int.MaxValue, EndpointErrorKind.EndpointUnavailable),
        };

        await Assert.ThrowsAsync<EndpointException>(
            () => new SyncEngine(Options(maxAttempts: 1))
                .RunAsync(brokenTask, _workspace.Journal, _workspace.BaseStore, CancellationToken.None));

        // 2) 恢复轮：用户在 A 端删掉 b-only.txt（正常情况下这会在 B 端传播成删除）。
        File.Delete(Path.Combine(_rootA, "b-only.txt"));

        var recovered = await new SyncEngine(Options(maxAttempts: 1))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        // 强制全量 + 继续禁止删除：断线前的 checkpoint 不可信，恢复瞬间的观察也不可信。
        Assert.True(recovered.CompensationPending);
        Assert.True(recovered.ForcedFullScan);
        Assert.False(recovered.DestructiveAllowed);
        Assert.True(recovered.CompensationCleared);

        // B 端那份必须还在（这一轮不许删）。
        Assert.True(File.Exists(Path.Combine(_rootB, "b-only.txt")), "补偿对账窗口内发生了删除 —— 伪删除防线失效。");

        // 3) 再下一轮：补偿已收口，删除权限恢复，删除才真正传播。
        var after = await new SyncEngine(Options(maxAttempts: 1))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.False(after.CompensationPending);
        Assert.False(after.ForcedFullScan);
        Assert.True(after.DestructiveAllowed);
        Assert.False(File.Exists(Path.Combine(_rootB, "b-only.txt")), "收口之后删除没有传播。");
    }

    [Fact]
    public async Task 健康轮次_不需要补偿_也不强制全量()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        var result = await new SyncEngine(Options(maxAttempts: 1))
            .RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);

        Assert.False(result.CompensationPending);
        Assert.False(result.ForcedFullScan);
        Assert.False(result.CompensationCleared);
        Assert.True(result.DestructiveAllowed);
        Assert.Equal(0, result.RetryAttempts);
    }

    private SyncEngineOptions Options(int maxAttempts) =>
        _workspace.BuildEngineOptions(
            runStartupSequence: false,
            retry: RetryBackoffOptions.Default with { MaxAttempts = maxAttempts }) with
        {
            // 不真的等待：生产预算给的是 60 秒，测试只关心判定与顺序。
            DelayStrategy = (_, _) => Task.CompletedTask,
            JitterSample = () => 0.5,
            Clock = () => new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero),
        };

    /// <summary>
    /// 前 N 次根目录枚举必失败的端点包装（模拟断线 / 权限撤销）。
    ///
    /// 只让**根目录**失败：那正是扫描器按「端点不可用」处理的形态
    /// （子目录失败是逐子树降级，不会整轮失败）。
    /// </summary>
    private sealed class FlakyEndpoint : IFileSystemEndpoint
    {
        private readonly IFileSystemEndpoint _inner;

        private readonly EndpointErrorKind _kind;

        private int _remainingFailures;

        public FlakyEndpoint(IFileSystemEndpoint inner, int failuresBeforeRecovery, EndpointErrorKind kind)
        {
            _inner = inner;
            _remainingFailures = failuresBeforeRecovery;
            _kind = kind;
        }

        /// <summary>根枚举被调用过多少次（用于断言「没有重试」）。</summary>
        public int EnumerateCalls { get; private set; }

        public EndpointDescriptor Descriptor => _inner.Descriptor;

        public string RecycleRootPath => _inner.RecycleRootPath;

        public string QuarantineRootPath => _inner.QuarantineRootPath;

        public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (directory.IsRoot)
            {
                EnumerateCalls++;

                if (_remainingFailures > 0)
                {
                    _remainingFailures--;
                    throw new EndpointException(_kind, $"{_kind}（注入）", directory);
                }
            }

            await foreach (var entry in _inner.EnumerateAsync(directory, ct).ConfigureAwait(false))
            {
                yield return entry;
            }
        }

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            _inner.CreateDirectoryAsync(path, ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) => _inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            _inner.CreateNewTemporaryAsync(targetPath, operationId, ct);

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => _inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            _inner.CommitAsync(request, ct);

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            _inner.MoveAsync(source, target, replaceExisting, ct);
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                _inner.MoveDirectoryAsync(source, target, ct);

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            _inner.MoveToRecycleAsync(source, recyclePath, ct);

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            _inner.MoveFromRecycleAsync(recyclePath, target, ct);

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.CreateRecyclePlaceholderAsync(recyclePath, ct);

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            _inner.DeleteEmptyDirectoryAsync(path, ct);

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.DeleteRecycleEntryAsync(recyclePath, ct);

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            _inner.MoveToQuarantineAsync(source, quarantinePath, ct);

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            _inner.EnumerateRecycleAsync(ct);

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => _inner.DeleteAsync(path, ct);
    }
}
