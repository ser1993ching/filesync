using System.Runtime.CompilerServices;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 端点扫描器（v3 同步引擎 §3、v3 低内存存储与扫描架构 §3）。
///
/// 硬约束：
/// 1. **流式、有界内存**：目录逐层推进，任何时刻只持有当前目录的有界缓冲；
///    内存占用与文件总数无关（实验七：100 万文件存活堆约 450 KB）。
/// 2. **扫描结果落盘**：观察结果以小批次写入磁盘索引，完成并校验后才成为该 ScanEpoch 的有效观察结果。
/// 3. **端点故障不得压成「不存在」**：端点不可达时抛端点级错误；
///    子目录失败时该子树标记为未知，整轮扫描标记为不完整，不产生删除候选。
/// 4. **临时文件不是用户文件**：用 TemporaryFileNaming 过滤，否则半截临时文件会被同步出去。
/// 5. **不跟随链接/联接**：避免环路。
/// 6. **USN 不可用时按完整遍历**：本机 USN 读取在阶段 0 全部失败（需管理员权限），
///    因此第一版一律完整遍历子树，不使用「目录 mtime/条目数」跳过任何子树。
/// </summary>
public sealed class Scanner
{
    private readonly ScanOptions _options;
    private readonly IComparer<ScanEntry> _entryComparer;

    public Scanner(ScanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxEntriesInMemory < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "单目录内存缓冲上限至少为 1。");
        }

        if (options.MaxOpenRuns < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "同时打开的排序段至少为 2。");
        }

        _options = options;
        _entryComparer = new EntryNameComparer(PathOrder.NameComparer(options.NameComparison));
    }

    /// <summary>
    /// 扫描一个端点，返回扫描结果。扫描结果同时落盘为排序索引。
    /// </summary>
    /// <exception cref="EndpointException">
    /// 根目录不可枚举或端点不可用时抛出。绝不能返回一个「空目录」冒充成功。
    /// </exception>
    public async Task<ScanResult> ScanAsync(IFileSystemEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var epoch = new ScanEpoch
        {
            Id = Guid.NewGuid(),
            EndpointId = endpoint.Descriptor.EndpointId,
            StartedAtUtc = DateTimeOffset.UtcNow,
            ScannerVersion = _options.ScannerVersion,
        };

        Directory.CreateDirectory(_options.IndexDirectory);
        Directory.CreateDirectory(_options.SpillDirectory);

        var indexPath = Path.Combine(_options.IndexDirectory, $"scan-{epoch.Id:N}.idx");
        var state = new ScanState();

        var writer = new ScanIndexWriter(indexPath, epoch.Id, endpoint.Descriptor.EndpointId, _options.BatchSize);
        try
        {
            await WalkAsync(endpoint, writer, state, ct).ConfigureAwait(false);
        }
        catch
        {
            // 扫描中断：临时索引必须删除，绝不能留下半截索引冒充有效观察结果。
            writer.Dispose();
            throw;
        }

        var summary = await writer.CompleteAsync(ct).ConfigureAwait(false);
        writer.Dispose();

        var confidence = state.IsComplete ? ObservationConfidence.Complete : ObservationConfidence.Incomplete;

        return new ScanResult
        {
            Epoch = epoch with { CompletedAtUtc = DateTimeOffset.UtcNow, Confidence = confidence },
            EndpointId = endpoint.Descriptor.EndpointId,
            RootIdentity = endpoint.Descriptor.RootIdentity,
            Capabilities = endpoint.Descriptor.Capabilities,
            IsComplete = state.IsComplete,
            HasAccessErrors = state.HasAccessErrors,
            HasPermissionErrors = state.HasPermissionErrors,
            HasSkippedPaths = state.HasSkippedPaths,
            FailedDirectories = state.FailedDirectories,
            FailedDirectoryCount = state.FailedDirectoryCount,
            ObservedEntryCount = state.EntryCount,
            ObservedFileCount = state.FileCount,
            ObservedDirectoryCount = state.DirectoryCount,
            ObservedTotalBytes = state.TotalBytes,
            TemporaryFileCount = state.TemporaryFileCount,
            IndexPath = summary.Path,
            ConflictedPaths = state.ConflictedPaths,
            SkippedPaths = state.SkippedPaths,
            SkippedPathCount = (int)state.SkippedPathCount,
            TraversalMode = ScanTraversalMode.FullTraversal,
            Duration = DateTimeOffset.UtcNow - epoch.StartedAtUtc,
        };
    }

    // ---------------------------------------------------------------- 遍历

    private async Task WalkAsync(
        IFileSystemEndpoint endpoint,
        ScanIndexWriter writer,
        ScanState state,
        CancellationToken ct)
    {
        var stack = new Stack<ScanFrame>();

        try
        {
            var root = await CreateFrameAsync(endpoint, RelativePath.Root, state, ct).ConfigureAwait(false);
            if (root is null)
            {
                // 根目录失败会被当作端点级错误抛出；这里只是防御。
                return;
            }

            stack.Push(root);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                var frame = stack.Peek();
                frame.Enumerator ??= frame.Children.GetAsyncEnumerator(ct);

                bool moved;
                try
                {
                    moved = await frame.Enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (EndpointException ex)
                {
                    // 枚举中途失败：只影响这个目录，其余部分继续扫描。
                    state.OnDirectoryFailure(frame.Directory, ex.Kind);
                    moved = false;
                }

                if (!moved)
                {
                    await DisposeFrameAsync(frame).ConfigureAwait(false);
                    stack.Pop();
                    continue;
                }

                var entry = frame.Enumerator.Current;

                // 名称冲突：同一目录下比较键相同但原始名称不同。
                // 名称冲突优先于一切判定，必须停止该路径的自动写入。
                if (frame.PreviousName is { } previousName
                    && string.Equals(previousName, entry.Path.Name, _options.NameComparison)
                    && !string.Equals(previousName, entry.Path.Name, StringComparison.Ordinal))
                {
                    state.OnNameConflict(frame.Directory);
                }

                frame.PreviousName = entry.Path.Name;

                await writer.WriteAsync(entry, ct).ConfigureAwait(false);
                state.OnEntry(entry);

                if (entry.IsDirectory)
                {
                    var child = await CreateFrameAsync(endpoint, entry.Path, state, ct).ConfigureAwait(false);
                    if (child is not null)
                    {
                        stack.Push(child);
                    }
                }
            }
        }
        finally
        {
            // 异常或取消时也必须清理排序段文件。
            foreach (var frame in stack)
            {
                await DisposeFrameAsync(frame).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 建立一个目录帧：枚举 → 过滤 → 有界排序。
    /// 失败时按错误分类处理：根目录或端点不可用直接抛端点级错误，子目录失败只标记不完整。
    /// </summary>
    private async Task<ScanFrame?> CreateFrameAsync(
        IFileSystemEndpoint endpoint,
        RelativePath directory,
        ScanState state,
        CancellationToken ct)
    {
        var sorter = new DirectoryChildSorter(_options, _entryComparer);

        try
        {
            await foreach (var raw in endpoint.EnumerateAsync(directory, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                // 临时文件不是用户文件（v3 文件操作事务与崩溃恢复 §6）。
                if (TemporaryFileNaming.IsTemporaryFileName(raw.Path.Name))
                {
                    state.TemporaryFileCount++;
                    continue;
                }

                // 回收区目录不是用户文件：旧版本必须可恢复，但它不属于同步内容。
                if (directory.IsRoot && string.Equals(raw.Path.Name, ReservedPaths.TrashDirectoryName, StringComparison.Ordinal))
                {
                    state.SkippedPathCount++;
                    state.OnSkippedPath(raw.Path);
                    continue;
                }

                // 联接/符号链接不跟随，避免环路；其他类型同样跳过。
                // 被跳过的路径本轮没有观察，其缺失不得视为删除 → 记录下来。
                if ((raw.Attributes & FileAttributes.ReparsePoint) != 0 || raw.Kind == EntryKind.Other)
                {
                    state.SkippedPathCount++;
                    state.OnSkippedPath(raw.Path);
                    continue;
                }

                var entry = ScanEntry.FromDirectoryEntry(raw);

                if (_options.ComputeDigests && entry.Kind == EntryKind.File)
                {
                    entry = await WithDigestAsync(endpoint, entry, ct).ConfigureAwait(false);
                }

                await sorter.AddAsync(entry, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            sorter.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            sorter.Dispose();

            var wrapped = EndpointErrors.Wrap(ex, directory);
            state.OnDirectoryFailure(directory, wrapped.Kind);

            // 根目录失败或端点整体不可用 → 端点级错误。
            // 绝不能把远端当成空目录（阶段 0 实验五：断线时报 Win32 53 而不是 2/3）。
            if (directory.IsRoot || EndpointErrors.IsAvailabilityLoss(wrapped.Kind))
            {
                throw wrapped;
            }

            return null;
        }

        var children = await sorter.CompleteAsync(ct).ConfigureAwait(false);
        return new ScanFrame(directory, children, sorter);
    }

    /// <summary>
    /// 计算完整内容摘要。哈希前后复核元数据：文件在计算过程中变化时摘要作废，
    /// 不得用不稳定的摘要参与内容等价判断（v3 同步引擎 §4）。
    /// </summary>
    private static async Task<ScanEntry> WithDigestAsync(
        IFileSystemEndpoint endpoint,
        ScanEntry entry,
        CancellationToken ct)
    {
        FileMetadata? before;
        try
        {
            before = await endpoint.GetMetadataAsync(entry.Path, ct).ConfigureAwait(false);
        }
        catch (EndpointException)
        {
            return entry;
        }

        if (before is null)
        {
            return entry;
        }

        string digest;
        try
        {
            await using var stream = await endpoint.OpenReadAsync(entry.Path, ct).ConfigureAwait(false);
            digest = ContentDigest.OfStream(stream, ct);
        }
        catch (EndpointException)
        {
            return entry;
        }

        FileMetadata? after;
        try
        {
            after = await endpoint.GetMetadataAsync(entry.Path, ct).ConfigureAwait(false);
        }
        catch (EndpointException)
        {
            return entry;
        }

        if (after is null
            || after.Length != before.Length
            || after.LastWriteTimeUtc != before.LastWriteTimeUtc)
        {
            // 文件在哈希过程中变化：本次摘要不可信，留空。
            return entry;
        }

        return entry with { FullHash = digest };
    }

    private static async Task DisposeFrameAsync(ScanFrame frame)
    {
        if (frame.Enumerator is not null)
        {
            await frame.Enumerator.DisposeAsync().ConfigureAwait(false);
            frame.Enumerator = null;
        }

        frame.Sorter?.Dispose();
    }

    // ---------------------------------------------------------------- 内部类型

    private sealed class ScanFrame(RelativePath directory, IAsyncEnumerable<ScanEntry> children, DirectoryChildSorter sorter)
    {
        public RelativePath Directory { get; } = directory;

        public IAsyncEnumerable<ScanEntry> Children { get; } = children;

        public DirectoryChildSorter Sorter { get; } = sorter;

        public IAsyncEnumerator<ScanEntry>? Enumerator { get; set; }

        /// <summary>上一个条目的名称（用于名称冲突检测）。</summary>
        public string? PreviousName { get; set; }
    }

    private sealed class EntryNameComparer(IComparer<string> nameComparer) : IComparer<ScanEntry>
    {
        public int Compare(ScanEntry? x, ScanEntry? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            return nameComparer.Compare(x.Path.Name, y.Path.Name);
        }
    }

    /// <summary>扫描过程中的计数与失败记录。</summary>
    private sealed class ScanState
    {
        private const int MaxRecordedDirectories = 256;

        private readonly List<string> _failedDirectories = [];
        private readonly List<string> _conflictedPaths = [];
        private readonly List<string> _skippedPaths = [];

        public long EntryCount { get; private set; }

        public long FileCount { get; private set; }

        public long DirectoryCount { get; private set; }

        public long TotalBytes { get; private set; }

        public long TemporaryFileCount { get; set; }

        public long SkippedPathCount { get; set; }

        public bool HasAccessErrors { get; private set; }

        public bool HasPermissionErrors { get; private set; }

        public bool HasSkippedPaths { get; private set; }

        public bool IsComplete { get; private set; } = true;

        public int FailedDirectoryCount { get; private set; }

        public IReadOnlyList<string> FailedDirectories => _failedDirectories;

        public IReadOnlyList<string> ConflictedPaths => _conflictedPaths;

        public IReadOnlyList<string> SkippedPaths => _skippedPaths;

        public void OnEntry(ScanEntry entry)
        {
            EntryCount++;

            if (entry.IsDirectory)
            {
                DirectoryCount++;
            }
            else
            {
                FileCount++;
                TotalBytes += entry.Length;
            }
        }

        public void OnDirectoryFailure(RelativePath directory, EndpointErrorKind kind)
        {
            IsComplete = false;
            FailedDirectoryCount++;

            switch (kind)
            {
                case EndpointErrorKind.AccessDenied:
                    HasPermissionErrors = true;
                    break;
                case EndpointErrorKind.NotFound:
                    // 目录在扫描期间消失：属于路径跳过，不是权限问题。
                    HasSkippedPaths = true;
                    break;
                default:
                    HasAccessErrors = true;
                    break;
            }

            if (_failedDirectories.Count < MaxRecordedDirectories)
            {
                _failedDirectories.Add(directory.Value);
            }
        }

        public void OnNameConflict(RelativePath directory)
        {
            HasSkippedPaths = true;

            if (_conflictedPaths.Count < MaxRecordedDirectories)
            {
                _conflictedPaths.Add(directory.Value);
            }
        }

        public void OnSkippedPath(RelativePath path)
        {
            HasSkippedPaths = true;

            // 被跳过的路径本轮没有被观察：扫描不算完整，
            // 缺失不得据此判定为删除。
            IsComplete = false;

            if (_skippedPaths.Count < MaxRecordedDirectories)
            {
                _skippedPaths.Add(path.Value);
            }
        }
    }
}
