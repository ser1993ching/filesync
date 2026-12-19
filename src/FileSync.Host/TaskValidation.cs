using FileSync.Abstractions.Endpoints;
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

        var rootA = NormalizeRoot(definition.RootA, "A", resolver);
        var rootB = NormalizeRoot(definition.RootB, "B", resolver);

        if (StateRootGuard.IsOverlapping(rootA, rootB))
        {
            throw new TaskConfigurationException(
                $"两侧同步 root 互相重叠（A={rootA}，B={rootB}），拒绝配置。");
        }

        // 逐侧端点数据目录（回收区落点）：不重叠 + 该侧走回收区时同卷。
        // 未配置时回落到任务数据目录 —— 它通常在本机盘上，因此「远端 + 回收区 + 未配置」
        // 会被判成跨卷并拒绝：这正是要求用户显式指定该侧数据目录的地方。
        ValidateSideStateRoot(definition.StateRootA ?? stateRoot, rootA, definition.DeleteModeA, "A", resolver);
        ValidateSideStateRoot(definition.StateRootB ?? stateRoot, rootB, definition.DeleteModeB, "B", resolver);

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
    /// 校验某一侧的端点数据目录。
    ///
    /// 三条规则：
    /// <list type="number">
    /// <item>不得与同步 root 重叠（F15：扫描器会把索引当用户文件同步出去）；</item>
    /// <item>必须是绝对路径；</item>
    /// <item>该侧删除走回收区时，**必须与同步 root 同卷** —— 跨卷回收等于「复制 + 删除」，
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
            return;
        }

        if (!Path.IsPathRooted(stateRoot))
        {
            throw new TaskConfigurationException($"--state-root-{side.ToLowerInvariant()} 必须是绝对路径：{stateRoot}");
        }

        if (StateRootGuard.IsOverlapping(stateRoot, syncRoot))
        {
            throw new TaskConfigurationException(
                $"{side} 侧端点数据目录「{stateRoot}」与同步 root「{syncRoot}」重叠，拒绝运行（F15）。"
                + "请放到同步 root 之外（同一卷内的兄弟目录即可）。");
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
                + "或把该侧删除改成 --recycle-b permanent。");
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
