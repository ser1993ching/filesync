using FileSync.Abstractions.Tasks;

namespace FileSync.Host;

/// <summary>
/// 可序列化的任务定义 —— CLI 与磁盘之间唯一的形态。
///
/// 为什么不让 CLI 直接用 <c>FileSync.Engine.Model.SyncTask</c>：
/// 那个类型持有两个活的 <c>IFileSystemEndpoint</c> 实例，**不可序列化**，
/// 而且把「用户配置」和「运行时对象」混在一起会让任务仓库没法落盘。
/// 因此这里定义一份纯数据的定义，由 CLI 负责把它装配成运行时的 <c>SyncTask</c>。
/// </summary>
public sealed record TaskDefinition
{
    /// <summary>任务唯一标识（大小写不敏感比较）。</summary>
    public required string TaskId { get; init; }

    /// <summary>任务显示名。</summary>
    public required string Name { get; init; }

    /// <summary>A 端同步 root（绝对路径）。</summary>
    public required string RootA { get; init; }

    /// <summary>B 端同步 root（绝对路径）。</summary>
    public required string RootB { get; init; }

    /// <summary>同步方向；默认双向对等。</summary>
    public SyncDirection Direction { get; init; } = SyncDirection.TwoWay;

    /// <summary>冲突策略；默认 KeepBoth（已确认的产品决策，不得改默认值）。</summary>
    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.KeepBoth;

    /// <summary>删除是否先进入回收区（产品默认开启）。</summary>
    public bool UseRecycleBin { get; init; } = true;

    /// <summary>单次运行的传输并发上限；默认 1。</summary>
    public int MaxTransferConcurrency { get; init; } = 1;

    /// <summary>
    /// 预留字段：排除规则（过滤功能**尚未实现**，见任务计划 T4.5）。
    ///
    /// CLI **不接受写入**（<c>task add --exclude</c> 直接返回退出码 2），
    /// 这里保留字段只为让以后的 schema 版本能平滑扩展。
    ///
    /// 为什么不「先存着以后再说」：静默存下一条不生效的 exclude，
    /// 用户会以为 <c>node_modules</c> 已经被排掉、实际全量同步 ——
    /// 这是数据事故级的坑。项目硬约束是「任何无实测支撑的能力按最保守处理」。
    /// 读到这个字段非空的任务，一律按配置校验失败（退出码 3）拒绝运行。
    /// </summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
}
