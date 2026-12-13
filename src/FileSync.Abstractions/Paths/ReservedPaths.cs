namespace FileSync.Abstractions.Paths;

/// <summary>
/// 本工具在同步根内保留的目录与命名约定。
///
/// 这些名字对用户不可见（点开头），扫描器必须把它们与用户文件区分开：
/// 临时文件用 <see cref="TemporaryFileNaming"/> 识别，回收区目录用这里的名字识别。
/// </summary>
public static class ReservedPaths
{
    /// <summary>
    /// 回收区目录名（位于端点根下）。
    ///
    /// 为什么回收区必须在端点根内：删除走的是「移动」，同卷改名才能保证
    /// 旧版本瞬间换到新位置且不丢数据（实验八结论 4：旧版本与新版本各自可恢复）。
    /// 放在端点根外会变成跨卷复制，既慢又可能丢数据。
    ///
    /// 代价：回收区目录会出现在目录枚举里，因此扫描器必须显式排除它。
    /// </summary>
    public const string TrashDirectoryName = ".filesync-trash";

    /// <summary>冲突副本的文件名后缀模板（{side} 为 A 或 B）。</summary>
    public const string ConflictSuffixFormat = ".filesync-conflict-{side}";

    /// <summary>
    /// 回收区目录名（位于**任务数据目录**下，不在端点根内）。
    ///
    /// 回收区放在任务数据目录里：与端点同卷（改名而不是跨卷复制），
    /// 又不会被同步到对端、也不会出现在用户的同步目录里。
    /// </summary>
    public const string RecycleDirectoryName = "recycle";

    /// <summary>
    /// 隔离区目录名（位于**任务数据目录**下，不在端点根内）。
    ///
    /// 隔离区用于「不能确认归属、但又不能直接删除」的临时文件（规范 §6）：
    /// 与回收区一样放在任务数据目录里，不会被同步到对端。
    /// </summary>
    public const string QuarantineDirectoryName = "quarantine";

    /// <summary>构造冲突副本的文件名。</summary>
    public static string ConflictFileName(string fileName, string side)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentException.ThrowIfNullOrEmpty(side);

        return fileName + ConflictSuffixFormat.Replace("{side}", side, StringComparison.Ordinal);
    }

    /// <summary>
    /// 构造第 <paramref name="ordinal"/> 代冲突副本的文件名。
    ///
    /// 同一路径可能连续发生多次冲突（用户改了一次、同步完又改一次）：
    /// 固定名字会让第二次冲突永远撞上第一份副本，那一项就再也执行不成功，
    /// 表现为「计划里一直挂着一条失败项」。序号让每一份副本都有自己的位置。
    /// </summary>
    public static string ConflictFileName(string fileName, string side, int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 1);

        var baseName = ConflictFileName(fileName, side);
        return ordinal == 1 ? baseName : baseName + "-" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
