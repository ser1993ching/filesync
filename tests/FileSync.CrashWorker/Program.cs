using System.Runtime.CompilerServices;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.State;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Journal;

namespace FileSync.CrashWorker;

/// <summary>崩溃注入点。</summary>
internal enum CrashPoint
{
    /// <summary>不注入：正常执行计划（用于"重启后能否恢复"的对照轮）。</summary>
    None = 0,

    /// <summary>临时文件刚创建（内容还没复制）。</summary>
    AfterTempCreated,

    /// <summary>提交意图已落 journal，提交尚未开始。</summary>
    AfterCommitIntent,

    /// <summary>旧目标已移入回收区，新版本尚未提交。</summary>
    AfterOldMoved,

    /// <summary>新版本已改名到正式路径，但 TargetCommitted 还没落 journal。</summary>
    AfterTargetCommitted,

    /// <summary>
    /// 复制进行到指定百分比时被杀（写入了 P% 的字节后停住）。
    /// 用于 F01：正式目标不允许出现半成品。
    /// </summary>
    CopyProgress,
}

/// <summary>
/// 崩溃注入工作进程（实验八的方式：标记文件 + 父进程强杀）。
///
/// 工作进程跑到指定注入点后写下标记文件并停住，由父进程**强制结束**它：
/// 不执行 finally、不刷盘、无副作用，与真实掉电/被杀等价。
/// 不用 <c>Environment.FailFast</c>：交互式 Windows 会弹「已停止工作」对话框把实验卡死。
/// </summary>
internal static class Program
{
    private const string TargetFile = "file.txt";

    private static async Task<int> Main(string[] args)
    {
        if (!TryParse(args, out var options))
        {
            Console.Error.WriteLine(
                "用法: FileSync.CrashWorker --source <目录> --target <目录> --state <目录> "
                + "--journal <文件> --base <文件> --plan <文件> --crash-at <注入点> --marker <文件> "
                + "[--progress <1..100>]");

            return 2;
        }

        var source = WindowsFileSystemEndpoint.CreateProbed(options.SourceRoot, resolveFileIds: false);
        var target = new CrashInjectingEndpoint(
            WindowsFileSystemEndpoint.CreateProbed(options.TargetRoot, resolveFileIds: false, stateRootPath: options.StateRoot),
            options.MarkerPath,
            options.CrashPoint,
            options.ProgressPercent);

        var task = new SyncTask
        {
            TaskId = "crash-worker-task",
            Name = "crash-worker",
            EndpointA = source,
            EndpointB = target,
        };

        var relative = RelativePath.Parse(TargetFile);

        // 源端与目标端的完整指纹（真实内容，不猜）。
        var sourceHash = await HashAsync(source, relative).ConfigureAwait(false);
        var sourceMeta = await source.GetMetadataAsync(relative, CancellationToken.None).ConfigureAwait(false);

        // 复制进度注入点需要知道文件总长度，才能把"复制了百分之多少"换算成字节数。
        target.TotalLength = sourceMeta?.Length ?? 0;
        var targetMeta = await target.GetMetadataAsync(relative, CancellationToken.None).ConfigureAwait(false);
        var targetHash = targetMeta is null ? null : await HashAsync(target, relative).ConfigureAwait(false);

        var operationId = "op-crash-" + Guid.NewGuid().ToString("N")[..8];

        var item = new SyncPlanItem
        {
            OperationId = operationId,
            TaskId = task.TaskId,
            ScanEpochId = Guid.NewGuid(),
            Action = SyncAction.Copy,
            Direction = PlanDirection.ToB,
            RelativePath = relative,
            ExpectedSourceFingerprint = ContentFingerprint.Full(sourceHash, sourceMeta?.Length ?? 0),
            ExpectedLength = sourceMeta?.Length ?? 0,
            ExpectedTargetFingerprint = targetHash is null ? null : ContentFingerprint.Full(targetHash, targetMeta!.Length),
            TargetExpectedToExist = targetMeta is not null,
            RecyclePath = RecyclePath.ForOperation(DateTimeOffset.UtcNow, operationId, TargetFile),
        };

        await WritePlanAsync(options.PlanPath, task.TaskId, item).ConfigureAwait(false);

        using var journal = new JournalStateStore(options.JournalPath);
        await journal.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

        var executor = new Executor(new ExecutionOptions());
        var summary = await executor
            .ExecuteAsync(task, options.PlanPath, journal, new BaseStore(options.BasePath), CancellationToken.None)
            .ConfigureAwait(false);

        Console.WriteLine($"执行完成：成功 {summary.SucceededCount} / 失败 {summary.FailedCount}，失败路径 {string.Join(",", summary.FailedPaths)}。");
        return 0;
    }

    private static async Task<string> HashAsync(IFileSystemEndpoint endpoint, RelativePath path)
    {
        await using var stream = await endpoint.OpenReadAsync(path, CancellationToken.None).ConfigureAwait(false);
        return ContentDigest.OfStream(stream, CancellationToken.None);
    }

    private static async Task WritePlanAsync(string planPath, string taskId, SyncPlanItem item)
    {
        using var writer = new PlanWriter(
            planPath,
            new PlanHeader
            {
                PlanId = Guid.NewGuid().ToString("N"),
                TaskId = taskId,
                ScanEpochId = item.ScanEpochId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            });

        await writer.WriteAsync(item, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static bool TryParse(string[] args, out CrashOptions options)
    {
        options = null!;

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index + 1 < args.Length; index += 2)
        {
            values[args[index].TrimStart('-')] = args[index + 1];
        }

        var progress = 0;
        if (values.TryGetValue("progress", out var rawProgress))
        {
            progress = int.TryParse(rawProgress, out var parsed) ? parsed : -1;

            if (progress is < 1 or > 100)
            {
                return false;
            }
        }

        if (!values.TryGetValue("source", out var source)
            || !values.TryGetValue("target", out var target)
            || !values.TryGetValue("state", out var state)
            || !values.TryGetValue("journal", out var journal)
            || !values.TryGetValue("base", out var basePath)
            || !values.TryGetValue("plan", out var plan)
            || !values.TryGetValue("marker", out var marker)
            || !values.TryGetValue("crash-at", out var crashAt))
        {
            return false;
        }

        if (!Enum.TryParse<CrashPoint>(crashAt, ignoreCase: true, out var point))
        {
            return false;
        }

        options = new CrashOptions
        {
            SourceRoot = source,
            TargetRoot = target,
            StateRoot = state,
            JournalPath = journal,
            BasePath = basePath,
            PlanPath = plan,
            MarkerPath = marker,
            CrashPoint = point,
            ProgressPercent = progress,
        };

        return true;
    }

    /// <summary>工作进程参数。</summary>
    internal sealed record CrashOptions
    {
        public required string SourceRoot { get; init; }

        public required string TargetRoot { get; init; }

        public required string StateRoot { get; init; }

        public required string JournalPath { get; init; }

        public required string BasePath { get; init; }

        public required string PlanPath { get; init; }

        public required string MarkerPath { get; init; }

        public required CrashPoint CrashPoint { get; init; }

        /// <summary>复制进度注入点：复制到这个百分比时停住（0 表示不注入）。</summary>
        public int ProgressPercent { get; init; }
    }
}

/// <summary>
/// 崩溃注入端点装饰器：在指定协议点之后写下标记文件并停住，等父进程强杀。
/// </summary>
internal sealed class CrashInjectingEndpoint : IFileSystemEndpoint
{
    private readonly IFileSystemEndpoint _inner;
    private readonly string _markerPath;
    private readonly CrashPoint _crashPoint;
    private readonly int _progressPercent;

    private int _tripped;

    public CrashInjectingEndpoint(
        IFileSystemEndpoint inner,
        string markerPath,
        CrashPoint crashPoint,
        int progressPercent = 0)
    {
        _inner = inner;
        _markerPath = markerPath;
        _crashPoint = crashPoint;
        _progressPercent = progressPercent;
    }

    /// <summary>被复制文件的总长度（复制进度注入点需要它换算字节预算）。</summary>
    public long TotalLength { get; set; }

    public EndpointDescriptor Descriptor => _inner.Descriptor;

    public string RecycleRootPath => _inner.RecycleRootPath;

    public string QuarantineRootPath => _inner.QuarantineRootPath;

    public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

    public IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct) =>
        _inner.EnumerateAsync(directory, ct);

    public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
        _inner.GetMetadataAsync(path, ct);

    public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
        _inner.CreateDirectoryAsync(path, ct);

    public async ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct)
    {
        var result = await _inner.MoveToRecycleAsync(source, recyclePath, ct).ConfigureAwait(false);

        if (_crashPoint == CrashPoint.AfterOldMoved)
        {
            // 旧目标已进回收区，新版本还没提交。
            Trip();
        }

        return result;
    }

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

    public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) => _inner.OpenReadAsync(path, ct);

    public async ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct)
    {
        var temporary = await _inner.CreateNewTemporaryAsync(targetPath, operationId, ct).ConfigureAwait(false);

        if (_crashPoint == CrashPoint.AfterTempCreated)
        {
            Trip();
        }

        if (_crashPoint != CrashPoint.CopyProgress || _progressPercent <= 0)
        {
            return temporary;
        }

        // 复制进度注入：把临时文件的写流换成"写到 P% 就停住"的流。
        // 停住之前先把已写入的字节刷到磁盘，父进程强杀后临时文件里的字节数才是确定的。
        var budget = TotalLength * _progressPercent / 100;
        return new TemporaryFile(temporary.Path, new ProgressTripStream(temporary.Content, budget, Trip));
    }

    public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) => _inner.FlushFileAsync(path, ct);

    public async ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct)
    {
        if (_crashPoint == CrashPoint.AfterCommitIntent)
        {
            // 提交意图已落 journal，提交尚未开始。
            Trip();
        }

        // 协议必须跑在装饰器上：这样协议内部的「旧目标入回收区」也会经过装饰器（注入点才拦得住）。
        var result = await CommitProtocol.ExecuteAsync(this, request, ct).ConfigureAwait(false);

        if (_crashPoint == CrashPoint.AfterTargetCommitted)
        {
            // 新版本已就位，但 TargetCommitted 还没落 journal。
            Trip();
        }

        return result;
    }

    public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
        _inner.MoveDirectoryAsync(source, target, ct);

    public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
        _inner.MoveAsync(source, target, replaceExisting, ct);

    public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) => _inner.DeleteAsync(path, ct);

    /// <summary>
    /// 写下标记文件并停住，等父进程强杀。
    /// 与实验八一致：不用 <c>Environment.FailFast</c>（会弹对话框卡死交互式 Windows）。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Trip()
    {
        if (Interlocked.Exchange(ref _tripped, 1) != 0)
        {
            return;
        }

        File.WriteAllText(_markerPath, DateTimeOffset.UtcNow.ToString("O"));

        // 停在这里等父进程强杀：不执行 finally、不刷盘。
        Thread.Sleep(Timeout.Infinite);
    }
}

/// <summary>
/// 复制进度注入流：写到字节预算就停住（并等父进程强杀）。
///
/// 为什么要自己实现而不是直接包一层：复制循环一次写一个缓冲区（128 KiB），
/// 「复制到 1%」这种小比例必须精确到字节，否则写完一整个缓冲区就已经超过 1%，
/// 注入点就和「复制刚开始」没区别了。
///
/// 停住前会先 Flush：父进程强杀等价于进程被杀（不是机器断电），
/// 操作系统页缓存里的数据仍然在，临时文件里的字节数因此是确定的、可断言的。
/// </summary>
internal sealed class ProgressTripStream : Stream
{
    private readonly Stream _inner;
    private readonly long _budget;
    private readonly Action _trip;

    private long _written;

    public ProgressTripStream(Stream inner, long budget, Action trip)
    {
        _inner = inner;
        _budget = budget;
        _trip = trip;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _written;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var remaining = _budget - _written;

        if (remaining <= 0)
        {
            await StopAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (buffer.Length <= remaining)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _written += buffer.Length;
            return;
        }

        // 只写预算内的部分，写满就停住：临时文件里正好是 P% 的内容。
        await _inner.WriteAsync(buffer[..(int)remaining], cancellationToken).ConfigureAwait(false);
        _written = _budget;
        await StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopAsync(CancellationToken cancellationToken)
    {
        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        _trip();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
