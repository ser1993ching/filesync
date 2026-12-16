using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Model;
using FileSync.Engine.Sync;
using FileSync.Storage.Leases;

namespace FileSync.Host.Commands;

/// <summary>
/// Host 侧的多客户端任务租约开关（T2.4 第三刀）。
///
/// Host 只决定「这个任务要不要接管」：任务定义里 <c>lease = true</c> 才启用；
/// 拿租约、续租、执行前复核、释放的时序全在引擎（<see cref="LeaseWiring"/>）。
///
/// 租约文件落在**任务数据目录**（<c>&lt;dataRoot&gt;/tasks/&lt;taskId&gt;/lease.json</c>）——
/// 与 IPC 列表页读「谁在持有」的位置（<c>PagedTaskQuery.TryReadLease</c>）必须是同一份：
/// 否则用户在列表里看到的是 A，实际互斥的是 B。
///
/// 两条保守的规矩：
/// <list type="bullet">
/// <item><b>能力不成立就拒绝</b>：任一端的端点能力档案里没有 <see cref="EndpointCapabilities.ReliableLease"/>
/// 时，运行时明确拒绝（退出码 3）并说明原因 —— 在不支持可靠锁语义的服务端上开多客户端，
/// 只会让两边都以为自己独占了（规范：强制单客户端并告知）。</item>
/// <item><b>不自动打开</b>：默认（<c>lease = false</c>）行为与单客户端完全一致。</item>
/// </list>
/// </summary>
public static class LeaseOptions
{
    /// <summary>租约文件名（与 <c>PagedTaskQuery.TryReadLease</c> 读的是同一个文件）。</summary>
    public const string LeaseFileName = "lease.json";

    /// <summary>
    /// 默认心跳续租间隔（20 s = 默认 1 分钟租约时长 的 1/3）。
    ///
    /// 为什么要心跳：一棵大树的扫描可能几分钟，超过租约时长；没有心跳时租约会在扫描中途过期，
    /// 另一个客户端就能接管 → 我们执行前复核时才发现（安全但白扫一轮）。
    /// 1/3 是留两次失败余量：一次心跳失败不意味着到期。
    /// </summary>
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(20);

    /// <summary>任务数据目录下的租约文件路径。</summary>
    public static string LeasePathFor(CliContext context, string taskId) =>
        Path.Combine(context.TaskStateRoot(taskId), LeaseFileName);

    /// <summary>
    /// 解析这个任务这一轮要不要带租约。
    /// </summary>
    /// <param name="context">CLI 上下文（用它的任务数据根拼租约文件路径）。</param>
    /// <param name="definition">任务定义（<c>Lease</c> 开关）。</param>
    /// <param name="task">已装配的运行时任务（用于核对两侧端点能力）。</param>
    /// <param name="error">
    /// 非 null = 拒绝运行的原因（配置与端点能力冲突，退出码 3）。
    /// </param>
    public static LeaseWiring? Resolve(
        CliContext context,
        TaskDefinition definition,
        SyncTask task,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(task);

        return Resolve(context.TaskStateRoot(definition.TaskId), definition, task, out error);
    }

    /// <summary>
    /// 解析这个任务这一轮要不要带租约（按任务状态目录拼租约文件路径的版本）。
    ///
    /// CLI 与 IPC 服务侧共用这一份逻辑：两边对「要不要接管」的判断必须一致，
    /// 否则会出现「CLI 说能接管、UI 那条路不接管」的双写窗口。
    /// </summary>
    /// <param name="taskStateRoot">任务数据目录（租约文件落在它下面）。</param>
    /// <param name="definition">任务定义（<c>Lease</c> 开关）。</param>
    /// <param name="task">已装配的运行时任务（用于核对两侧端点能力）。</param>
    /// <param name="error">
    /// 非 null = 拒绝运行的原因（配置与端点能力冲突，退出码 3）。
    /// </param>
    public static LeaseWiring? Resolve(
        string taskStateRoot,
        TaskDefinition definition,
        SyncTask task,
        out string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskStateRoot);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(task);

        error = null;

        if (!definition.Lease)
        {
            return null;
        }

        if (!HasReliableLease(task.EndpointA.Descriptor) || !HasReliableLease(task.EndpointB.Descriptor))
        {
            var side = !HasReliableLease(task.EndpointA.Descriptor) ? "A" : "B";
            var descriptor = side == "A" ? task.EndpointA.Descriptor : task.EndpointB.Descriptor;
            error =
                $"任务启用了多客户端租约（--lease），但 {side} 侧端点（{descriptor.Kind}）能力档案里没有可靠租约"
                + $"（{nameof(EndpointCapabilities.ReliableLease)}）—— 不支持可靠锁语义的服务端上只能单客户端。"
                + "请去掉任务定义里的 --lease，或换一个支持可靠租约的端点。";
            return null;
        }

        return new LeaseWiring
        {
            Provider = new FileLeaseProvider(Path.Combine(taskStateRoot, LeaseFileName)),
            HeartbeatInterval = DefaultHeartbeatInterval,
        };
    }

    private static bool HasReliableLease(EndpointDescriptor descriptor) =>
        (descriptor.Capabilities & EndpointCapabilities.ReliableLease) == EndpointCapabilities.ReliableLease;
}
