using FileSync.Abstractions.Paths;

namespace FileSync.Engine.Scan;

/// <summary>
/// 续扫计划：把磁盘上的 checkpoint 翻译成「本轮要跳过哪些子树、从哪个目录开始重走」。
///
/// 只存在于内存，尺寸有界：被复用的顶层子树数不超过目录数，未完成目录（被打断的目录 +
/// 上一轮失败的目录）受 <see cref="ScanCheckpointData.PendingFrames"/> 的条数限制。
/// checkpoint 与索引不一致（epoch/尺寸/有序性任一不满足）时一律退化成
/// 「全新全量扫描」，绝不拿不可信的落盘数据去省事。
/// </summary>
internal sealed class ScanResumePlan
{
    /// <summary>
    /// 已完成目录前缀（前序遍历序）。前缀里排在目录 D 之后的项存在，
    /// 就说明 D 的整段子树已经被索引连续覆盖，可以整体跳过。
    /// </summary>
    public required IReadOnlyList<string> CompletedPrefix { get; init; }

    /// <summary>已完成目录数（含被前缀截断掉的）。</summary>
    public required int CompletedDirectoryCount { get; init; }

    /// <summary>续扫所属的旧 epoch。</summary>
    public required Guid PreviousEpochId { get; init; }

    /// <summary>旧 epoch 已经落盘的条目数（合并序列里旧段的长度）。</summary>
    public required long BaseEntryCount { get; init; }

    /// <summary>旧部分索引的路径（本轮要作为有序段的第 0 段归并）。</summary>
    public required string PreviousIndexPath { get; init; }

    /// <summary>
    /// 被复用的根目录下的顶层子树（<c>PreviousEpochState.Absorb</c> 计算），
    /// 续扫时整体跳过去、不重新枚举。
    ///
    /// 判定条件不是「子树里有已完成目录」（那样会在目录树变化后漏掉新增内容），
    /// 而是「整棵子树都被旧索引连续覆盖，并且事件序列没有在子树里留下悬而未决的打断」。
    /// </summary>
    public required IReadOnlyList<RelativePath> ReusableSubtrees { get; init; }

    /// <summary>
    /// 旧索引里属于 <see cref="ReusableSubtrees"/> 的条目区间 [开始, 结束)：本轮不复用，
    /// 直接丢弃。只有在目录树变化导致某棵已覆盖子树的包含范围不再守序时才会非空
    /// （见 <c>ResumePlanBuilder</c> 里的守序裁剪）。
    /// </summary>
    public required RelativePath? DiscardFrom { get; init; }

    public required RelativePath? DiscardTo { get; init; }

    /// <summary>
    /// 旧记录与新记录的**分界线**：旧索引里排在它之前的记录原样保留，
    /// 它及之后的内容由本轮重写。
    ///
    /// 它是被打断目录的父目录，而不是被打断目录本身：被中断目录的父目录已经写入索引（子项均已产出），
    /// 但它的子树分到了两轮 —— 本轮会重写它自己的目录项，而它在前序序上又排在被中断目录之前。
    /// 从它开始拼接，旧段里就不会残留那条会被重写的记录。
    /// </summary>
    public required RelativePath? MergeBoundary { get; init; }

    /// <summary>
    /// 旧 epoch 里被中断的目录（栈顶帧）：它的子项只写了一部分。
    ///
    /// 「被打断的事件」与「被打断的目录」不一定在同一个深度：帧 D 正在枚举子项时中断，
    /// 被打断的**子项**可能是 D 下面某一层子目录（D 的子项都已经写完，子目录才枚举到一半）。
    /// 因此这里记录被打断目录的完整祖先链，续扫时这些目录都要重走（不参与子树跳过）。
    /// </summary>
    public IReadOnlyList<RelativePath> InterruptedChain { get; init; } = [];

    /// <summary>
    /// 被打断的目录本身（祖先链的最深一层）；为空表示上一轮是「跑完但有失败目录」。
    /// </summary>
    public RelativePath? InterruptedDirectory =>
        InterruptedChain.Count == 0 ? null : InterruptedChain[^1];

    /// <summary>
    /// 上一轮枚举失败、需要本轮补扫的目录（按前序遍历序，有界）。
    ///
    /// 它们和被打断目录一样不能使用子树跳过：这棵子树上一轮就没看全，
    /// 本轮必须重新走一遍才能观察到里面有什么。
    /// </summary>
    public IReadOnlyList<RelativePath> RetryDirectories { get; init; } = [];

    /// <summary>
    /// 旧 epoch 已完成子树里的观察计数基数（条目/文件/目录/字节）。
    /// </summary>
    public required long FileCount { get; init; }

    public required long DirectoryCount { get; init; }

    public required long TotalBytes { get; init; }

    public required long TemporaryFileCount { get; init; }

    public required long SkippedPathCount { get; init; }

    public required int FailedDirectoryCount { get; init; }

    public required bool HasAccessErrors { get; init; }

    public required bool HasPermissionErrors { get; init; }

    public required bool HasSkippedPaths { get; init; }

    public required IReadOnlyList<string> ConflictedPaths { get; init; }

    public required IReadOnlyList<string> SkippedPaths { get; init; }

    public required IReadOnlyList<string> FailedDirectories { get; init; }

    /// <summary>被复用的条目数基数。</summary>
    public long ReusedEntryCount => FileCount + DirectoryCount;

    /// <summary>
    /// 这个目录能否整体跳过（它的子树内容已经在旧索引里）。
    ///
    /// 三个条件缺一不可，否则会出现「复用了上一轮没看全的子树」这种漏项：
    /// 1. 目录落在某棵可复用子树内；
    /// 2. 它不在被打断目录的祖先链上（本轮必须重走）；
    /// 3. 它不在上一轮的失败清单里（那棵子树上一轮根本没读到）。
    /// </summary>
    public bool IsReusableSubtree(RelativePath directory)
    {
        if (ReusableSubtrees.Count == 0)
        {
            return false;
        }

        if (IsOnInterruptedChain(directory) || IsRetryDirectory(directory))
        {
            return false;
        }

        foreach (var root in ReusableSubtrees)
        {
            if (directory == root || directory.IsUnder(root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>该目录是否是上一轮失败、本轮必须补扫的目录（或其祖先）。</summary>
    public bool IsRetryDirectory(RelativePath directory)
    {
        foreach (var candidate in RetryDirectories)
        {
            if (candidate == directory || candidate.IsUnder(directory))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsOnInterruptedChain(RelativePath directory)
    {
        foreach (var candidate in InterruptedChain)
        {
            if (candidate == directory)
            {
                return true;
            }
        }

        return false;
    }
}
