using FileSync.Abstractions.Paths;

namespace FileSync.Engine.Scan;

/// <summary>
/// 续扫计划：把磁盘上的 checkpoint 翻译成「本轮要跳过哪些子树、从哪个目录开始重走」。
///
/// 只存在于内存，尺寸有界：已完成目录一段前缀 + 未完成目录的栈（深度随目录深度增长，
/// 与文件数无关）。checkpoint 与索引不一致（epoch/尺寸/有序性任一不满足）时一律退化成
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
    /// 已完成的顶层子树（前缀覆盖的根目录下的那一层），续扫时整体跳过去、不重新枚举。
    /// 以「字典 + 相对路径比较」的形态提供：子树数远小于目录数，但仍与文件数无关。
    /// </summary>
    public required IReadOnlyList<RelativePath> CompletedSubtreeRoots { get; init; }

    /// <summary>
    /// 旧 epoch 里被中断的那个目录（栈顶帧）：它的子项只写了一部分，
    /// 续扫时必须**整个重列**，之前的残留记录在合并时会被新记录覆盖。
    ///
    /// 为空表示上一轮「跑完了但有失败目录」（而不是被中断）：
    /// 这种情况下没有半成品旧记录，旧段是完整可信的前缀，不需要裁切。
    /// </summary>
    public RelativePath? InterruptedDirectory { get; init; }

    /// <summary>
    /// 上一轮枚举失败、需要本轮补扫的目录（按前序遍历序，有界）。
    ///
    /// 它们是真正的「未完成目录清单」：本轮只要把它们枚举成功，扫描就能转成 `IsComplete = true`
    /// （而不是像被中断目录那样「整个重列」）。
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

    /// <summary>
    /// 判断某个目录的整棵子树是否已在旧 epoch 里完成（可以整体跳过、不重新枚举）。
    /// </summary>
    public bool IsCompletedSubtree(RelativePath directory)
    {
        foreach (var root in CompletedSubtreeRoots)
        {
            if (directory == root)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>已复用（= 不再重新枚举）的条目数基数。</summary>
    public long ReusedEntryCount => FileCount + DirectoryCount;

    /// <summary>该目录是否是上一轮失败、本轮必须补扫的目录。</summary>
    public bool IsRetryDirectory(RelativePath directory)
    {
        foreach (var candidate in RetryDirectories)
        {
            if (candidate == directory)
            {
                return true;
            }
        }

        return false;
    }
}
