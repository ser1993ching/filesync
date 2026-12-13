using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Recycle;

/// <summary>
/// 回收区操作入口（`docs/任务计划.md` T1.5）。
///
/// 只做三件事：定位回收路径、搬运条目、按保留策略清理。
/// 所有实际的文件系统动作都走端点原语，端点不保证的语义这里绝不降级实现。
///
/// 内存约束：枚举与清理都是流式的，内存占用与回收区条目数无关
/// （只有「仍被引用的 OperationId 集合」随在途操作数增长）。
/// </summary>
public sealed class RecycleArea
{
    private readonly IFileSystemEndpoint _endpoint;
    private readonly Func<DateTimeOffset> _clock;

    public RecycleArea(IFileSystemEndpoint endpoint, RecycleLayout layout, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(layout);

        _endpoint = endpoint;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Layout = layout;
    }

    public RecycleLayout Layout { get; }

    /// <summary>回收区根目录（绝对路径）；端点未配置回收区时为空。</summary>
    public string RootPath => _endpoint.RecycleRootPath;

    /// <summary>端点是否具备回收语义。</summary>
    public bool IsAvailable => !string.IsNullOrEmpty(_endpoint.RecycleRootPath);

    /// <summary>端点是否保证「仅空目录移入回收区」语义（结论统一走 <see cref="CapabilityPolicy"/>）。</summary>
    public bool SupportsEmptyDirectoryRecycle =>
        new CapabilityPolicy(_endpoint.Descriptor)
            .Evaluate(EndpointBehavior.RecycleEmptyDirectory)
            .CanProceed;

    /// <summary>构造某次操作的回收区路径。</summary>
    public RecyclePath CreatePath(string operationId, string originalName, DateTimeOffset timestampUtc) =>
        Layout.CreateEntry(operationId, originalName, timestampUtc);

    /// <summary>
    /// 流式枚举回收区条目，按「日期分桶 → 操作 → 原名」升序（即由旧到新）返回。
    /// 清理策略依赖这个顺序做「最旧优先」。
    /// </summary>
    public IAsyncEnumerable<RecycleEntry> EnumerateAsync(CancellationToken ct) =>
        _endpoint.EnumerateRecycleAsync(ct);

    /// <summary>把文件移入回收区（移动，不是复制）。</summary>
    public ValueTask<MoveResult> MoveInAsync(RelativePath source, RecyclePath path, CancellationToken ct) =>
        _endpoint.MoveToRecycleAsync(source, path, ct);

    /// <summary>把回收区里的文件搬回正式路径。</summary>
    public ValueTask<MoveResult> MoveOutAsync(RecyclePath path, RelativePath target, CancellationToken ct) =>
        _endpoint.MoveFromRecycleAsync(path, target, ct);

    /// <summary>查询回收区条目。</summary>
    public ValueTask<FileMetadata?> InspectAsync(RecyclePath path, CancellationToken ct) =>
        _endpoint.GetRecycleMetadataAsync(path, ct);

    /// <summary>创建目录回收的占位目录（幂等）。</summary>
    public ValueTask CreatePlaceholderAsync(RecyclePath path, CancellationToken ct) =>
        _endpoint.CreateRecyclePlaceholderAsync(path, ct);

    /// <summary>非递归删除源空目录；非空时失败且不动内容。</summary>
    public ValueTask RemoveEmptySourceAsync(RelativePath source, CancellationToken ct) =>
        _endpoint.DeleteEmptyDirectoryAsync(source, ct);

    /// <summary>删除回收区条目（只删文件或空占位目录）。</summary>
    public ValueTask RemoveEntryAsync(RecyclePath path, CancellationToken ct) =>
        _endpoint.DeleteRecycleEntryAsync(path, ct);

    /// <summary>
    /// 按保留策略清理回收区。
    ///
    /// 规则：
    /// 1. 仍被 Operation 引用的条目一律不删（误删保护的第一道闸）；
    /// 2. 超过保留天数的条目可删；
    /// 3. 总量超字节上限时，按最旧优先继续删未过期的条目；
    /// 4. 单次删除条目数不超过 <see cref="RecycleCleanupPolicy.MaxEntriesPerRun"/>。
    ///
    /// <paramref name="referencedOperationIds"/>：仍被引用的操作编号集合（空集合表示没有引用）。
    /// <paramref name="onDeleted"/>：每删除一个条目回调一次（用于写审计日志）。
    /// </summary>
    public async Task<RecycleCleanupReport> CleanupAsync(
        RecycleCleanupPolicy policy,
        IReadOnlySet<string> referencedOperationIds,
        Func<RecycleEntry, CancellationToken, Task>? onDeleted,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(referencedOperationIds);

        if (!policy.Enabled || !IsAvailable)
        {
            return new RecycleCleanupReport
            {
                DeletedCount = 0,
                DeletedBytes = 0,
                SkippedReferencedCount = 0,
                SkippedRetainedCount = 0,
                RemainingBytes = 0,
                TotalBytes = 0,
                DeletedPaths = [],
            };
        }

        var cutoff = policy.RetentionDays > 0
            ? _clock().AddDays(-policy.RetentionDays)
            : DateTimeOffset.MinValue;

        // 第一遍：统计总量（流式，内存与条目数无关）。
        long totalBytes = 0;
        await foreach (var entry in EnumerateAsync(ct).ConfigureAwait(false))
        {
            totalBytes += entry.Length;
        }

        var deletedPaths = new List<string>();
        long deletedBytes = 0;
        int deletedCount = 0;
        int skippedReferenced = 0;
        int skippedRetained = 0;
        var remaining = totalBytes;

        // 第二遍：由旧到新处理，超期或超容量就删。
        await foreach (var entry in EnumerateAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (referencedOperationIds.Contains(entry.OperationId))
            {
                skippedReferenced++;
                continue;
            }

            var expired = policy.RetentionDays > 0 && entry.CreatedAtUtc < cutoff;
            var overCapacity = policy.MaxBytes > 0 && remaining > policy.MaxBytes;

            if (!expired && !overCapacity)
            {
                skippedRetained++;
                continue;
            }

            if (deletedCount >= policy.MaxEntriesPerRun)
            {
                break;
            }

            await RemoveEntryAsync(entry.Path, ct).ConfigureAwait(false);
            deletedCount++;
            deletedBytes += entry.Length;
            remaining -= entry.Length;

            if (deletedPaths.Count < 256)
            {
                deletedPaths.Add(entry.Path.Value);
            }

            if (onDeleted is not null)
            {
                await onDeleted(entry, ct).ConfigureAwait(false);
            }
        }

        return new RecycleCleanupReport
        {
            DeletedCount = deletedCount,
            DeletedBytes = deletedBytes,
            SkippedReferencedCount = skippedReferenced,
            SkippedRetainedCount = skippedRetained,
            RemainingBytes = remaining,
            TotalBytes = totalBytes,
            DeletedPaths = deletedPaths,
        };
    }
}
