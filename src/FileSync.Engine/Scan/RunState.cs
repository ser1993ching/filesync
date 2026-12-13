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
/// 已完成目录清单必须是**前序遍历序**，因为续扫靠它判定「哪一段已经被旧索引连续覆盖」。
/// 目录的**枚举起点**天然就是前序的（DFS 按前序进入每个目录），所以清单在登记时就已有序；
/// 这里只在原地把槽位标成已结算，绝不重排 —— 重排会把清单变成「已完成目录的集合」，
/// 而续扫要的是一段**连续前缀**：中间只要缺一个目录，它之后的条目就不能整段复用。
/// 因此对外只暴露「从头开始连续结算的最长一段」（见 <see cref="CompletedDirectories"/>）。
/// 内存只与 <see cref="ScanOptions.MaxCompletedDirectoriesInCheckpoint"/> 有关，与文件数无关。
///
/// 续扫时被复用的子树不再重新枚举（T1.8「已完成子树不重复枚举」）：
/// 它们的条目已经在旧 epoch 的索引里、也已经在最终的归并索引里，
/// 但**没有**经过本轮的 <see cref="OnEntry"/>。为了让
/// <see cref="EntryCount"/>/<see cref="FileCount"/> 依然代表整棵树的观察总数，
/// 复用子树由 <see cref="OnReusedSubtree"/> 一次性累进基数。
/// </summary>
internal sealed class RunState
{
    private readonly ScanResumePlan? _resumePlan;
    private readonly int _prefixCapacity;
    private readonly StringComparison _comparison;
    private readonly List<CompletedSlot> _completed = [];
    private readonly List<string> _failedDirectories = [];
    private readonly List<string> _conflictedPaths = [];
    private readonly List<string> _skippedPaths = [];

    public RunState(ScanResumePlan? resumePlan, int prefixCapacity, StringComparison comparison)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(prefixCapacity, 1);

        _resumePlan = resumePlan;
        _prefixCapacity = prefixCapacity;
        _comparison = comparison;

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

        // 旧前缀已经是「已完成」的：占用清单开头，本轮续写时追加在它们之后（保持前缀连续）。
        foreach (var item in resumePlan.CompletedPrefix)
        {
            if (_completed.Count >= _prefixCapacity)
            {
                break;
            }

            _completed.Add(new CompletedSlot { Path = item, IsComplete = true });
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
    public IReadOnlyList<string> CompletedDirectories
    {
        get
        {
            var paths = new List<string>(_completed.Count);
            foreach (var slot in _completed)
            {
                // 遇到第一个未结算就停：清单的值在于「连续覆盖」，被截断的一段之后
                // 即使有零散完成的目录也不能复用（旧索引里那一段并不完整）。
                if (!slot.IsComplete)
                {
                    break;
                }

                paths.Add(slot.Path);
            }

            return paths;
        }
    }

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
    /// 登记一个即将被枚举的目录（入栈时调用）。
    ///
    /// 登记是「已完成清单保持前序序」的前提：没有登记就出栈的目录只能追加到末尾，
    /// 而后序的出栈顺序会让清单变成 <c>[a/b, a]</c> 这种非递增序列。
    /// 前缀容量满之后不再登记：清单本来就不允许随目录数增长。
    /// </summary>
    public void RegisterDirectory(RelativePath directory)
    {
        if (_completed.Count >= _prefixCapacity)
        {
            return;
        }

        _completed.Add(new CompletedSlot { Path = directory.Value, IsComplete = false });
    }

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
    /// 目录**枚举成功**就算完成：子树里某个孙目录读不到不影响「本目录已经看过」，
    /// 那个孙目录自己会进入未完成目录清单。这样中断时
    /// 「已完成目录数」才如实反映进度，checkpoint 也才有值得续扫的意义。
    ///
    /// 结算后冒泡：把完成标记往前推到第一个尚未结算的位置，
    /// 使清单始终保持前序遍历序（见类型注释）。
    /// </summary>
    public void OnDirectoryCompleted(RelativePath directory)
    {
        CompletedCount++;

        // 目录可能是登记之后才被淘汰出清单的（容量已满），此时没有可结算的槽位。
        var index = -1;
        for (var i = _completed.Count - 1; i >= 0; i--)
        {
            if (!_completed[i].IsComplete && string.Equals(_completed[i].Path, directory.Value, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        // 只改标记，不动顺序：登记顺序已经是前序，重排会让前缀不再连续。
        _completed[index] = _completed[index] with { IsComplete = true };
    }

    /// <summary>
    /// 一个目录的子树已经全部走完（真正离开这个目录）。
    ///
    /// 与 <see cref="OnDirectoryCompleted"/> 分开计数：checkpoint 关心的是「哪些目录已枚举完」
    /// （决定能否复用），续扫报告关心的是「本轮走了多少目录」（决定有没有真的省事）。
    /// </summary>
    public void OnDirectoryWalked() => RewalkedDirectoryCount++;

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

    /// <summary>
    /// 已完成目录清单里的一项。
    ///
    /// 为什么需要「未结算占位」而不是只存已完成目录：目录登记时条目已经写入索引、
    /// 但子项还没走完，它在清单里的位置必须被占住，否则后续的兄弟目录会被排到它前面。
    /// </summary>
    private struct CompletedSlot
    {
        public string Path;

        public bool IsComplete;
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
