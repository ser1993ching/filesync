using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;

namespace FileSync.Host;

/// <summary>任务配置不合法（退出码 3）。</summary>
public sealed class TaskConfigurationException : Exception
{
    public TaskConfigurationException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 任务配置校验。
///
/// 校验点与理由：
/// <list type="number">
/// <item>root 必须存在且是目录 —— 不存在就是配置写错了，早失败比跑到一半失败好；</item>
/// <item>两侧 root 不能互相重叠 —— 重叠会让「A 同步到 B」变成把目录复制进自己；</item>
/// <item>任务数据目录不能落在任一同步 root 内（F15）—— 否则扫描器把自己的状态当用户文件同步出去；</item>
/// <item>Exclude 里的规则写法必须合法（T4.5：排除规则已实现，写错的规则会挡住运行）——</item>
/// <item>并发上限至少为 1。</item>
/// </list>
/// </summary>
public static class TaskValidation
{
    /// <summary>校验一个任务定义。</summary>
    /// <param name="definition">任务定义。</param>
    /// <param name="stateRoot">该任务的数据目录（要检查它与同步 root 不重叠）。</param>
    /// <param name="resolver">网络驱动器解析器（测试可注入；默认走真实系统状态）。</param>
    /// <exception cref="TaskConfigurationException">配置不合法。</exception>
    public static void Validate(TaskDefinition definition, string stateRoot, INetworkDriveResolver? resolver = null)
    {
        resolver ??= SystemNetworkDriveResolver.Instance;

        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);

        if (string.IsNullOrWhiteSpace(definition.TaskId))
        {
            throw new TaskConfigurationException("任务 id 不能为空。");
        }

        if (string.IsNullOrWhiteSpace(definition.Name))
        {
            throw new TaskConfigurationException("任务名不能为空。");
        }

        if (definition.MaxTransferConcurrency < 1)
        {
            throw new TaskConfigurationException($"传输并发上限必须 ≥ 1（当前是 {definition.MaxTransferConcurrency}）。");
        }

        if (definition.UseRecycleBin is false)
        {
            throw new TaskConfigurationException(
                "该任务使用了已废弃的 no-recycle 配置。旧版 --no-recycle 从未真正生效（删除一直进回收区），"
                + "现已改为逐侧显式策略：请用 --recycle-a / --recycle-b recycle|permanent 重新创建任务。");
        }

        var needsAck = definition.DeleteModeA == DeleteMode.Permanent
            || definition.DeleteModeB == DeleteMode.Permanent;

        if (needsAck && !definition.AcknowledgeUnrecoverableDeletes)
        {
            throw new TaskConfigurationException(
                "配置了 permanent 删除（不可恢复），但没有显式承认："
                + "必须同时传 --i-accept-unrecoverable-deletes。"
                + "删除熔断（比例 + 绝对数）仍然生效，回收区这一道防线则不再有。");
        }

        if (definition.Exclude.Count > 0 && !ExcludeRuleSet.TryValidateAll(definition.Exclude, out var excludeError))
        {
            // 排除规则现在**真的会生效**（T4.5），所以写法错误必须在配置校验阶段挡住 ——
            // 一条写错的规则会让它本该排除的东西继续同步（或者更糟：让人误以为排掉了）。
            throw new TaskConfigurationException(excludeError!);
        }

        // 周期对账（T2.6）：手改 tasks.json 能造出 CLI 拒绝写入的形状，这里照样挡住。
        // 判定与 status 共用 AuditOptions.TryValidateDefinition，不在这边再写一份。
        if (!AuditOptions.TryValidateDefinition(definition, out var auditError))
        {
            throw new TaskConfigurationException(auditError!);
        }

        // 回收区保留策略：同样要挡住手改 tasks.json 造出的非法形状。
        ValidateRecyclePolicy(definition.RecycleCleanupA, "A");
        ValidateRecyclePolicy(definition.RecycleCleanupB, "B");
        ValidateStateDirectoryPolicy(definition.StateDirectory);
        ValidateAuditReportRetention(definition.AuditReportRetention);

        var rootA = NormalizeRoot(definition.RootA, "A", resolver);
        var rootB = NormalizeRoot(definition.RootB, "B", resolver);

        if (StateRootGuard.IsOverlapping(rootA, rootB))
        {
            throw new TaskConfigurationException(
                $"两侧同步 root 互相重叠（A={rootA}，B={rootB}），拒绝配置。");
        }

        // 逐侧端点数据目录（回收区落点）：未配置 = 默认落点 <root>\.filesync-trash
        // （在 root 内、天然同卷）；配置了才校验重叠与同卷。
        ValidateSideStateRoot(definition.StateRootA, rootA, definition.DeleteModeA, "A", resolver);
        ValidateSideStateRoot(definition.StateRootB, rootB, definition.DeleteModeB, "B", resolver);

        // F15：任务数据目录与任一同步 root 重叠必须拒绝运行。
        foreach (var root in new[] { rootA, rootB })
        {
            if (StateRootGuard.IsOverlapping(stateRoot, root))
            {
                throw new TaskConfigurationException(
                    $"任务数据目录「{Path.GetFullPath(stateRoot)}」与同步 root「{root}」重叠，拒绝运行（F15）。");
            }
        }
    }

    /// <summary>
    /// 校验审计报告保留策略（待办 #24 ④）。
    ///
    /// 两个阈值都是「≥ 1」：0 意味着「一份都不留」，那等于把功能关掉，不是一种保留策略
    /// （与回收区字节上限不同的地方：回收区 0 是「不限」，这里 0 是「全删」，所以一律拒绝）。
    /// </summary>
    private static void ValidateAuditReportRetention(AuditReportRetentionPolicy? policy)
    {
        if (policy is null)
        {
            return;
        }

        if (policy.MaxReports < 1)
        {
            throw new TaskConfigurationException(
                $"审计报告保留份数必须 ≥ 1（当前 {policy.MaxReports}）；至少要留本轮刚写的那份。");
        }

        if (policy.MaxAgeDays < 1)
        {
            throw new TaskConfigurationException(
                $"审计报告保留天数必须 ≥ 1（当前 {policy.MaxAgeDays}）；0 会把刚写的报告也当成过期。");
        }
    }

    /// <summary>
    /// 校验某一侧的回收区保留策略。
    ///
    /// 三条：字节上限 ≥ 0（0 = 不限）；保留天数 ≥ 0（0 = 不按时间清）；
    /// 单轮条数 ≥ 1（0 会让清理一轮都不做 —— 那是「静默不清理」，不许）。
    /// </summary>
    private static void ValidateRecyclePolicy(RecycleCleanupPolicy? policy, string side)
    {
        if (policy is null)
        {
            return;
        }

        if (policy.MaxBytes < 0)
        {
            throw new TaskConfigurationException(
                $"{side} 侧回收区字节上限不能为负（当前 {policy.MaxBytes}）；0 表示不限。");
        }

        if (policy.RetentionDays < 0)
        {
            throw new TaskConfigurationException(
                $"{side} 侧回收区保留天数不能为负（当前 {policy.RetentionDays}）；0 表示不按时间清理。");
        }

        if (policy.MaxEntriesPerRun < 1)
        {
            throw new TaskConfigurationException(
                $"{side} 侧回收区单轮清理条数必须 ≥ 1（当前 {policy.MaxEntriesPerRun}）；"
                + "0 会让回收区永远不清理，不接受。");
        }
    }

    /// <summary>
    /// 校验任务状态目录的瘦身策略（待办 #32）。
    ///
    /// 三条：总量上限 ≥ 0（0 = 不限）；年龄门槛 ≥ 0（0 = 不按年龄跳过）；
    /// 单轮文件数 ≥ 1（0 会让清理一轮都不做 —— 那是「静默不清理」，不许）。
    /// </summary>
    private static void ValidateStateDirectoryPolicy(StateDirectoryPolicy? policy)
    {
        if (policy is null)
        {
            return;
        }

        if (policy.MaxTotalBytes < 0)
        {
            throw new TaskConfigurationException(
                $"状态目录总量上限不能为负（当前 {policy.MaxTotalBytes}）；0 表示不限。");
        }

        if (policy.MinimumAgeMinutes < 0)
        {
            throw new TaskConfigurationException(
                $"状态目录「不在用中」年龄门槛不能为负（当前 {policy.MinimumAgeMinutes} 分钟）；"
                + "0 表示不按年龄跳过。");
        }

        if (policy.MaxFilesPerPass < 1)
        {
            throw new TaskConfigurationException(
                $"状态目录单轮清理文件数必须 ≥ 1（当前 {policy.MaxFilesPerPass}）；"
                + "0 会让状态目录永远不瘦身，不接受。");
        }
    }

    /// <summary>
    /// 校验某一侧的**端点级**状态目录（回收区 / 隔离区落点）。
    ///
    /// 四条规则：
    /// <list type="number">
    /// <item>**没配置 = 默认落点** = <c>&lt;root&gt;\.filesync-trash</c>（root 内的保留目录）：
    /// 与被删文件同卷 → 回收是原子改名；此时无同卷要求；</item>
    /// <item>配置了：必须是绝对路径；</item>
    /// <item>配置了：不得与同步 root 重叠（**除非**就是那个保留目录）；</item>
    /// <item>配置了且该侧删除走回收区时，**必须与同步 root 同卷** —— 跨卷回收等于「复制 + 删除」，
    /// 中途失败可能两头都不完整，这不是可恢复的删除事务。</item>
    /// </list>
    /// 该侧是 permanent 时不要求同卷：它不产生回收对象。
    /// </summary>
    private static void ValidateSideStateRoot(
        string? stateRoot,
        string syncRoot,
        DeleteMode mode,
        string side,
        INetworkDriveResolver resolver)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
        {
            // 默认落点就在 root 内（保留目录），天然同卷 → 无需同卷校验。
            return;
        }

        if (!Path.IsPathRooted(stateRoot))
        {
            throw new TaskConfigurationException($"--state-root-{side.ToLowerInvariant()} 必须是绝对路径：{stateRoot}");
        }

        if (StateRootGuard.IsOverlapping(stateRoot, syncRoot))
        {
            // root 内的保留目录是**我们自己**放的（默认落点），允许；root 内的其它位置是用户数据区，拒绝。
            var reserved = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot)), ReservedPaths.TrashDirectoryName);
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateRoot));
            var isReserved = string.Equals(full, Path.TrimEndingDirectorySeparator(reserved), StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(Path.TrimEndingDirectorySeparator(reserved) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

            if (!isReserved)
            {
                throw new TaskConfigurationException(
                    $"{side} 侧端点数据目录「{stateRoot}」与同步 root「{syncRoot}」重叠，拒绝运行（F15-b）。"
                    + $"端点数据目录默认在「{reserved}」（root 内的保留目录）；要放在别处请放到同步 root 之外。");
            }
        }

        // 卷身份比较前先规范化路径：映射盘 Z:\ 与它背后的 \\nas\share 是同一个卷，
        // 不规范化就会被判成跨卷（把回收区放到同一个共享里的正确配置被误拒）。
        var canonicalStateRoot = WindowsPathIdentity.Canonicalize(stateRoot, resolver);
        var canonicalSyncRoot = WindowsPathIdentity.Canonicalize(syncRoot, resolver);

        if (mode == DeleteMode.Recycle && !VolumeIdentity.SameVolume(canonicalStateRoot, canonicalSyncRoot))
        {
            throw new TaskConfigurationException(
                $"{side} 侧删除走回收区，但该侧数据目录「{stateRoot}」（卷 {VolumeIdentity.Describe(canonicalStateRoot)}）"
                + $"与同步 root「{syncRoot}」（卷 {VolumeIdentity.Describe(canonicalSyncRoot)}）不在同一卷："
                + "跨卷回收会退化成复制 + 删除（非原子、中途失败两头都不完整）。"
                + $"请用 --state-root-{side.ToLowerInvariant()} 把该侧数据目录放到同一卷/共享内"
                + @"（例如 NAS 上的 \\nas\share\.filesync-state），"
                + $"或干脆删掉这个配置 —— 默认落点「{Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot)), ReservedPaths.TrashDirectoryName)}」"
                + "就在 root 内，天然同卷。");
        }
    }

    private static string NormalizeRoot(string root, string side, INetworkDriveResolver resolver)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new TaskConfigurationException($"{side} 端同步 root 不能为空。");
        }

        string full;
        try
        {
            full = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TaskConfigurationException($"{side} 端同步 root 非法：「{root}」（{ex.Message}）。");
        }

        if (!Directory.Exists(full))
        {
            // 远端路径（UNC **或** 网络映射盘）不在这里判「不存在」：共享掉线与共享名写错
            // 在文件系统层分不开，而两者都不是「配置写错」这么简单。远端路径交给探测层判定，
            // 探测失败按「端点不可用」（退出码 6）报，而不是配置错误（退出码 3）。
            //
            // 映射盘必须与 UNC 同口径：断开的映射盘也是远端（环境问题 → 6），
            // 不能因为它长得像本地路径就报「目录不存在」（配置问题 → 3）。
            if (!WindowsPathIdentity.IsRemote(full, resolver))
            {
                throw new TaskConfigurationException($"{side} 端同步 root 不存在或不是目录：「{full}」。");
            }
        }

        return full;
    }
}
