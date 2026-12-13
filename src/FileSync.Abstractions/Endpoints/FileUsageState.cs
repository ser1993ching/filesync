namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 文件占用状态（临时文件清理的第五个确认条件之一：没有有效句柄）。
///
/// 端点无法判断时必须返回 <see cref="Unknown"/>：
/// 「不知道」不等于「没被占用」，清理器遇到 Unknown 一律不删。
/// </summary>
public enum FileUsageState
{
    /// <summary>无法判断（端点不支持探测、权限不足等）。</summary>
    Unknown = 0,

    /// <summary>确认没有被任何句柄占用。</summary>
    NotInUse,

    /// <summary>确认仍被占用（别的进程还开着它）。</summary>
    InUse,
}
