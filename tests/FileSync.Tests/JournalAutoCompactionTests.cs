using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// journal 自动收敛（内存优化 L1）。
///
/// ### 为什么测这个
///
/// journal 只增不减：一轮 1 万文件约 +1.15 MB，15 分钟一轮约 +110 MB/天；
/// 实测 journal 10.2 MB 时进程 WS 69.7–86.6 MB，手动压缩后回落到 51.3 MB。
/// 自动收敛就是把这个「手动做一次」的动作变成常规维护。
///
/// ### 门禁口径
///
/// - 收敛后未收敛操作的证据**不能丢**（否则下一轮恢复会误判）；
/// - 收敛**失败不得把成功的同步打成失败**（用户 2026-12-25 拍板：只记诊断跳过）。
/// </summary>
public sealed class JournalAutoCompactionTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _state;
    private readonly TaskWorkspace _workspace;
    private readonly SyncTask _task;

    public JournalAutoCompactionTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-journal-auto-" + Guid.NewGuid().ToString("N"));

        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");
        _state = Path.Combine(_basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        var endpointA = WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state);
        var endpointB = WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state);

        _task = new SyncTask
        {
            TaskId = "task-auto-compact",
            Name = "auto-compact",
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

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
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

    private string JournalPath => _workspace.Journal.JournalPath;

    private static void WriteFile(string root, string name, string content)
    {
        var full = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private async Task<SyncRunResult> RunAsync(long compactThresholdBytes, IStateStore? journal = null)
    {
        var options = _workspace.BuildEngineOptions(runStartupSequence: false) with
        {
            JournalCompactThresholdBytes = compactThresholdBytes,
        };

        return await new SyncEngine(options)
            .RunAsync(_task, journal ?? _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    [Fact]
    public async Task 轮次结束_journal超阈值_自动收敛()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootA, "nested/b.txt", "beta");

        var result = await RunAsync(compactThresholdBytes: 1);

        Assert.NotNull(result.JournalMaintenance);
        var maintenance = result.JournalMaintenance!;
        Assert.True(maintenance.Supported);
        Assert.True(maintenance.Performed);
        Assert.True(maintenance.BytesAfter < maintenance.BytesBefore);

        // 落盘的文件确实变小了（不是只在报告里变小）。
        Assert.True(new FileInfo(JournalPath).Length < maintenance.BytesBefore);
    }

    [Fact]
    public async Task 收敛后_状态仍然自洽_第二轮零差异()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootA, "nested/b.txt", "beta");

        var first = await RunAsync(compactThresholdBytes: 1);
        Assert.True(first.Execution!.SucceededCount > 0);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));

        // 收敛不能把「已经同步过」这件事弄丢：第二轮必须是零差异。
        var second = await RunAsync(compactThresholdBytes: 1);

        Assert.Equal(0, second.Plan.ItemCount);
        Assert.True(second.Execution!.SucceededCount == 0);
        Assert.True(second.Plan.CopyCount == 0);
    }

    [Fact]
    public async Task 阈值关闭_不做收敛()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        var result = await RunAsync(compactThresholdBytes: 0);

        Assert.NotNull(result.JournalMaintenance);
        Assert.False(result.JournalMaintenance!.Supported);
        Assert.False(result.JournalMaintenance.Performed);
    }

    [Fact]
    public async Task 收敛失败_只记诊断_本轮同步仍然成功()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        var result = await RunAsync(compactThresholdBytes: 1, journal: new ThrowingCompactionStore(_workspace.Journal));

        // 本轮同步本身是成功的：文件复制到位、基线推进。
        Assert.NotNull(result.Execution);
        Assert.Equal(0, result.Execution!.FailedCount);
        Assert.True(result.Execution.SucceededCount > 0);
        Assert.True(File.Exists(Path.Combine(_rootB, "a.txt")));

        // 收敛失败被降级成诊断，不改本轮结论。
        Assert.NotNull(result.JournalMaintenance);
        Assert.NotEmpty(result.JournalMaintenance!.Diagnostics);
        Assert.Contains(result.JournalMaintenance.Diagnostics, d => d.Contains("收敛失败", StringComparison.Ordinal));
    }

    /// <summary>
    /// 收敛必失败的存储（故障注入）：其余行为全部转发给真实 journal。
    /// </summary>
    private sealed class ThrowingCompactionStore : IStateStore
    {
        private readonly IStateStore _inner;

        public ThrowingCompactionStore(IStateStore inner) => _inner = inner;

        public ValueTask<StateCompactionResult> CompactIfNeededAsync(string taskId, long minBytes, CancellationToken ct) =>
            throw new IOException("模拟 journal 收敛失败");

        public ValueTask InitializeAsync(CancellationToken ct) => _inner.InitializeAsync(ct);

        public ValueTask<StateRecord> AppendAsync(
            StateRecordType type,
            string taskId,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct) => _inner.AppendAsync(type, taskId, payload, ct);

        public IAsyncEnumerable<StateRecord> ReplayAsync(long fromSequenceExclusive, CancellationToken ct) =>
            _inner.ReplayAsync(fromSequenceExclusive, ct);

        public ValueTask<StateSnapshotInfo> WriteSnapshotAsync(IAsyncEnumerable<StateRecord> records, CancellationToken ct) =>
            _inner.WriteSnapshotAsync(records, ct);

        public ValueTask<StateSnapshotInfo?> GetCurrentSnapshotAsync(CancellationToken ct) =>
            _inner.GetCurrentSnapshotAsync(ct);

        public ValueTask<StateRecoveryReport> RecoverAsync(CancellationToken ct) => _inner.RecoverAsync(ct);
    }
}
