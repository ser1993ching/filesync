namespace FileSync.Engine.Sync;

/// <summary>
/// 运行阶段（引擎侧口径）。UI 的 <c>IpcRunPhase</c> 由它映射过来。
///
/// 为什么引擎要报阶段：UI 的「进度」不能靠猜。
/// 没有阶段信息时，界面只能显示「在跑」，用户分不清「卡在扫描」与「卡在执行」——
/// 而这两者的处置完全不同（前者多半是 NAS 慢，后者是权限或文件被占用）。
/// </summary>
public enum SyncProgressPhase
{
    /// <summary>准备中。</summary>
    Starting = 0,

    /// <summary>扫描中。</summary>
    Scanning,

    /// <summary>生成计划中。</summary>
    Planning,

    /// <summary>执行计划中。</summary>
    Executing,

    /// <summary>已完成。</summary>
    Completed,

    /// <summary>失败。</summary>
    Failed,
}

/// <summary>
/// 一次进度上报。
///
/// <b>刻意保持极简</b>：只有阶段、已完成数、总数与一行说明。
/// 进度是**给人看的**，不是给机器算的 —— 计数器越复杂，越容易在边界上撒谎
/// （比如「总数」在扫描阶段根本是未知的）。
/// </summary>
public sealed record SyncProgress
{
    /// <summary>阶段。</summary>
    public required SyncProgressPhase Phase { get; init; }

    /// <summary>已完成条目数（阶段不同含义不同；扫描阶段为 0）。</summary>
    public long Completed { get; init; }

    /// <summary>已知总数（0 = 未知，例如扫描阶段）。</summary>
    public long Total { get; init; }

    /// <summary>一行可读说明（可空）。</summary>
    public string? Detail { get; init; }
}
