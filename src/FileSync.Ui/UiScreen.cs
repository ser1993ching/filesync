namespace FileSync.Ui;

/// <summary>
/// 窗口的画面（精简后的 UI 只有三个）。
///
/// 本工具只做两件事：
/// <list type="number">
/// <item><b>配置</b>：任务列表 → 配置详情（<see cref="UiConfigView"/>）；</item>
/// <item><b>看结果</b>：配置的日志与已完成项（<see cref="UiLogView"/>）。</item>
/// </list>
/// 不做文件对比 / 差异预览 / 冲突处理 / 恢复中心 / 回收区界面 ——
/// 那些能力仍在 CLI 与引擎里，只是不再占用 UI。
/// </summary>
public enum UiScreen
{
    /// <summary>任务列表（配置入口 + 任务概览）。</summary>
    TaskList = 0,

    /// <summary>配置详情（显示并编辑一条同步任务的全部配置）。</summary>
    ConfigDetail,

    /// <summary>日志与完成项（配置的日志文件 + 已完成操作记录）。</summary>
    LogView,

    /// <summary>
    /// 主界面：A / B 双列「同一文件左右对齐」+ 右侧详细配置抽屉（WORKLOG §85）。
    ///
    /// 这是用户要的「主界面显示主要信息」那一屏：任务列表里按 Enter 进入。
    /// </summary>
    FilePair,
}
