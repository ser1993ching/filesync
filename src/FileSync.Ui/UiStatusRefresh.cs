namespace FileSync.Ui;

/// <summary>
/// 「界面在眼前时要不要持续刷新」的唯一定义。
///
/// ### 这条口径是怎么定下来的
///
/// 用户的原话：「**当打开 UI 界面时就认为是操作，退出 UI 界面、只有后台运行程序时则是不操作**」。
///
/// 于是判据不是「鼠标多久没动」—— 人盯着窗口看却不动手，仍然算在操作，
/// 界面上的「B 端可达性」必须跟着变；反过来说，窗口一最小化，刷新就**一秒都不该跑**
/// （用户看不见，刷新毫无意义，还会白耗电）。
///
/// 抽成独立纯函数的理由：它是「空闲 CPU≈0」这条规范与「界面要看得到实时状态」
/// 这个需求的**接合点**。藏进 Win32 调用里就只能靠开窗口手测，改一行没人拦得住。
/// </summary>
public static class UiStatusRefresh
{
    /// <summary>
    /// 窗口在眼前 → 要刷新；最小化或隐藏 → 不刷新。
    /// </summary>
    /// <param name="visible">窗口是否可见（<c>IsWindowVisible</c>）。</param>
    /// <param name="iconic">窗口是否最小化（<c>IsIconic</c>）。</param>
    /// <returns>true = 应该持续刷新。</returns>
    public static bool ShouldRefresh(bool visible, bool iconic) => visible && !iconic;
}
