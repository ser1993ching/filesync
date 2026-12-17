namespace FileSync.Ui;

/// <summary>
/// 窗口的画面（T4.2 的两个 + T4.3 的一个 + T4.4 的三个）。
///
/// 「运行」类画面（预览 / 进度）由 <see cref="UiRunView"/> 管；
/// 「中心」类画面（冲突 / 恢复 / 日志）由 <see cref="UiCenterView"/> 管。
/// </summary>
public enum UiScreen
{
    /// <summary>任务列表（T4.2 的骨架画面）。</summary>
    TaskList = 0,

    /// <summary>首次同步预览（统计 + 差异明细 + 决策面）。</summary>
    Preview,

    /// <summary>运行进度（预览或执行）。</summary>
    Progress,

    /// <summary>冲突中心（T4.4）：冲突列表 + 当前策略下实际会怎么做。</summary>
    ConflictCenter,

    /// <summary>恢复中心（T4.4）：journal 里还没做完的操作。</summary>
    RecoveryCenter,

    /// <summary>日志（T4.4）：任务的日志文件与尾部。</summary>
    LogView,

    /// <summary>设置（T4.5）：任务设置 + 排除规则的增删。</summary>
    Settings,
    /// <summary>回收区（阶段 4 界面债）：条目列表 + 推定目标 + 还原（唯一的写）。</summary>
    RecycleCenter,
}
