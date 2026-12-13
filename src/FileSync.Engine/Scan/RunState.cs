using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;

namespace FileSync.Engine.Scan;

/// <summary>
/// 一轮扫描的计数与失败记录（含续扫复用）。
///
/// 尺寸有界是硬约束（v3 低内存存储与扫描架构 §1）：明细清单有上限，
/// 「已完成目录」只保留一段由 <see cref="ScanOptions.MaxCompletedDirectoriesInCheckpoint"/>
/// 限定的前缀，不随文件数增长。
///
/// 续扫时被复用的子树不再重新枚举（T1.8「已完成子树不重复枚举」）：
/// 它们的条目已经在旧 epoch 的索引里、也已经在最终的归并索引里，
/// 但**没有**经过本轮的 <see cref="OnEntry"/>。为了让
/// <see cref="EntryCount"/>/<see cref="FileCount"/> 依然代表整棵树的观察总数，
/// 复用子树在发现时由调用方把它的旧计数累进基数（<see cref="OnReusedSubtree"/>）。
/// </summary>
internal sealed class RunState
{
    private readonly ScanResumePlan? _resumePlan;
    private readonly int _prefixCapacity;
    private readonly List<string> _completedDirectories = [];
    private readonly List<string> _failedDirectories = [];
    private readonly List<string> _conflictedPaths = [];
    private readonly List<string> _skippedPaths = [];

    public RunState(ScanResumePlan? resumePlan, int prefixCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(prefixCapacity, 1);

        _resumePlan = resumePlan;
        _prefixCapacity = prefixCapacity;

        if (resumePlan is null)
        {
            return;
        }

        // 旧 epoch 里就不完整的部分必须继续算作不完整：复用的观察不能「洗白」。
        //
        // 例外：上一轮的失败目录会由本轮**重新枚举**（RetryDirectories）。
        // 它们本轮是重新观察、不是复用的旧观察，所以只要本轮枚举成功，就可以重新评作完整。
        // 不复用旧值的关键在于不能「利用旧的失败清单把本轮也判成失败」。
        // HasSkippedPaths 则相反：跳过的路径（联接/符号链接）本轮仍然会被跳过，必须承接。
        IsComplete = !resumePlan.HasSkippedPaths;

        foreach (var item in resumePlan.FailedDirectories)
        {
            if (_failedDirectories.Count < Scanner.MaxRecordedDirectories)
            {
                _failedDirectories.Add(item);
            }
        }

        foreach (var item in resumePlan.ConflictedPaths)
        {
            if (_conflictedPaths.Count < Scanner.MaxRecordedDirectories)
            {
                _conflictedPaths.Add(item);
            }
        }

        foreach (var item in resumePlan.SkippedPaths)
        {
            if (_skippedPaths.Count < Scanner.MaxRecordedDirectories)
            {
                _skippedPaths.Add(item);
            }
        }

        CompletedCount = resumePlan.CompletedDirectoryCount;

        // 旧前缀已经是「已完成」的：续写时继续往后追加（保持前缀连续）。
        foreach (var item in resumePlan.CompletedPrefix)
        {
            _completedDirectories.Add(item);
        }
    }

    public string RootIdentity { get; set; } = string.Empty;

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

    /// <summary>已完成目录的有界前缀（按前序遍历序追加）。</summary>
    public IReadOnlyList<string> CompletedDirectories => _completedDirectories;

    /// <summary>已完成目录总数（含被前缀容量截断掉的）。</summary>
    public int CompletedCount { get; private set; }

    /// <summary>本轮重新枚举的目录数。</summary>
    public int RewalkedDirectoryCount { get; private set; }

    /// <summary>本轮重新观察到的条目数（不含复用）。</summary>
    public long RewalkedEntryCount { get; private set; }

    /// <summary>本轮整体复用的子树数量（不再重新枚举的目录）。</summary>
    public int ReusedSubtreeCount { get; private set; }

    /// <summary>被复用的条目总数（旧 epoch 观察到的、本轮不再重新枚举的部分）。</summary>
    public long ReusedEntryCount { get; private set; }

    /// <summary>本轮已封盘的部分索引条目数（checkpoint 用它做尺寸一致性检查）。</summary>
    public long ObservedEntryCount { get; set; }

    /// <summary>某个目录是否是旧 epoch 里被中断的那个（必须整个重列）。</summary>
    public bool IsInterruptedDirectory(RelativePath directory) =>
        _resumePlan?.InterruptedDirectory is { } interrupted && interrupted == directory;

    /// <summary>
    /// 记录「整体跳过了旧 epoch 的已完成子树」：目录项本身已经写入并计过数，
    /// 这里只把它的**子树内容**的旧计数计入基数（这些条目本来就在旧索引里）。
    /// </summary>
    public void OnReusedSubtree(long reusedEntryCount, long reusedFileCount, long reusedDirectoryCount, long reusedBytes)
    {
        ReusedSubtreeCount++;
        ReusedEntryCount += reusedEntryCount;

        EntryCount += reusedEntryCount;
        FileCount += reusedFileCount;
        DirectoryCount += reusedDirectoryCount;
        TotalBytes += reusedBytes;
    }

    public void OnEntry(ScanEntry entry)
    {
        EntryCount++;
        RewalkedEntryCount++;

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

    /// <summary>
    /// 一个目录的全部子项与子树都已写入索引。
    ///
    /// 已完成目录清单必须是**前序遍历序**（续扫靠它判定「哪段子树连续覆盖」），
    /// 但出栈顺序是**后序**（子目录先出栈、父目录后出栈）。
    /// 因此这里按路径序插到正确位置，而不是简单追加：否则前缀会变成
    /// <c>[a/b, a, ]</c> 这种后序串，续扫时会被判成「前缀不有序」而整轮重扫。
    /// </summary>
    public void OnDirectoryCompleted(RelativePath directory, StringComparison comparison)
    {
        CompletedCount++;
        RewalkedDirectoryCount++;

        // 内存里的前缀也必须是有界的（与 checkpoint 同口径）：
        // 超出容量就丢掉，后续目录不再参与「整棵子树跳过」。
        if (_completedDirectories.Count >= _prefixCapacity)
        {
            return;
        }

        _completedDirectories.Add(directory.Value);

        // 插到第一个比它大的项之前（保持严格递增）。插入位置从后往前找：
        // 前缀本身很短（有界），并且实际插入位置总在末尾附近，代价可以忽略。
        var index = _completedDirectories.Count - 1;
        while (index > 0
            && PathOrder.Compare(
                RelativePath.Parse(_completedDirectories[index - 1]),
                directory,
                comparison) > 0)
        {
            _completedDirectories[index] = _completedDirectories[index - 1];
            index--;
        }

        _completedDirectories[index] = directory.Value;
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

        if (_failedDirectories.Count < Scanner.MaxRecordedDirectories)
        {
            _failedDirectories.Add(directory.Value);
        }
    }

    public void OnNameConflict(RelativePath directory)
    {
        HasSkippedPaths = true;

        if (_conflictedPaths.Count < Scanner.MaxRecordedDirectories)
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
        SkippedPathCount++;

        if (_skippedPaths.Count < Scanner.MaxRecordedDirectories)
        {
            _skippedPaths.Add(path.Value);
        }
    }

    /// <summary>生成本轮的续扫报告。</summary>
    public ScanResumeInfo BuildResumeInfo(int discardedEntryCount)
    {
        var plan = _resumePlan!;

        return new ScanResumeInfo
        {
            UsedCheckpoint = true,
            ResumedAcrossEpochs = true,
            PreviousEpochId = plan.PreviousEpochId,
            ReusedDirectoryCount = plan.CompletedDirectoryCount,
            ReusedSubtreeCount = ReusedSubtreeCount,
            RewalkedDirectoryCount = RewalkedDirectoryCount,
            DiscardedEntryCount = discardedEntryCount,
            ReusedEntryCount = ReusedEntryCount,
            RewalkedEntryCount = RewalkedEntryCount,
        };
    }
}
