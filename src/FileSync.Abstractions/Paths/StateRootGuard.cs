namespace FileSync.Abstractions.Paths;

/// <summary>
/// 任务数据目录（state root）的落位校验。
///
/// F15（`docs/v3-测试策略与可靠性验收.md`）：**任务数据目录误放在同步 root 内必须拒绝运行**。
///
/// 原因：任务数据目录里放的是 journal、基线索引、快照与回收区。
/// 一旦落在同步 root 内：
/// 1. 这些内部文件会被当成用户数据同步到对端；
/// 2. 对端的一次删除就可能把本地基线/journal 一起删掉；
/// 3. 回收区会跟着同步，形成无限回环。
///
/// 反向重叠同样危险：把同步 root 放在数据目录里，会让扫描器把自己的状态目录当用户数据扫进来。
/// </summary>
public static class StateRootGuard
{
    /// <summary>数据目录与同步 root 是否重叠（任一方向包含都算重叠）。</summary>
    public static bool IsOverlapping(string stateRoot, string syncRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);
        ArgumentException.ThrowIfNullOrEmpty(syncRoot);

        var state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateRoot));
        var sync = Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot));

        return string.Equals(state, sync, StringComparison.OrdinalIgnoreCase)
            || state.StartsWith(sync + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || sync.StartsWith(state + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 校验数据目录没有落在同步 root 内（或反之）；重叠时直接拒绝运行。
    /// </summary>
    /// <exception cref="InvalidOperationException">数据目录与同步 root 重叠。</exception>
    public static void EnsureNotOverlapping(string stateRoot, string syncRoot)
    {
        if (IsOverlapping(stateRoot, syncRoot))
        {
            throw new InvalidOperationException(
                $"任务数据目录与同步 root 重叠，拒绝运行（F15）：state={Path.GetFullPath(stateRoot)}，sync={Path.GetFullPath(syncRoot)}。");
        }
    }

    /// <summary>
    /// 校验**端点级**状态目录（回收区 / 隔离区落点）的落位。
    ///
    /// F15 拆分后的两条规则：
    /// <list type="bullet">
    /// <item><b>任务级</b>状态目录（基线 / journal / 索引 / 计划）仍**禁止**与 root 重叠
    /// —— 见 <see cref="EnsureNotOverlapping"/>；</item>
    /// <item><b>端点级</b>状态目录默认就落在 root 内的保留目录
    /// <c>&lt;root&gt;\.filesync-trash</c>（同卷 → 回收走原子改名），因此**允许**落在 root 内，
    /// 但**只允许落在那一个保留目录里**；落在 root 内的其它位置仍然拒绝
    /// （那里全是用户数据，回收区与用户文件混在一起会分不清）。</item>
    /// </list>
    ///
    /// 落在 root 外（例如 NAS 侧的另一个共享）时不做任何限制 ——
    /// 同卷要求由 <c>TaskValidation</c> 的卷身份比较负责。
    /// </summary>
    /// <exception cref="InvalidOperationException">端点状态目录落在 root 内但不是保留目录。</exception>
    public static void EnsureEndpointStateRootAllowed(string stateRoot, string syncRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);
        ArgumentException.ThrowIfNullOrEmpty(syncRoot);

        if (!IsOverlapping(stateRoot, syncRoot))
        {
            return;
        }

        var reserved = Path.GetFullPath(Path.Combine(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot)),
            ReservedPaths.TrashDirectoryName));

        var state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateRoot));

        var allowed = string.Equals(state, reserved, StringComparison.OrdinalIgnoreCase)
            || state.StartsWith(reserved + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        if (!allowed)
        {
            throw new InvalidOperationException(
                $"端点状态目录与同步 root 重叠但不是保留目录，拒绝运行：state={state}，sync={Path.GetFullPath(syncRoot)}。"
                + $"端点状态目录默认是 <sync>\\{ReservedPaths.TrashDirectoryName}；要放在别处请放到 root 之外。");
        }
    }
}
