using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 端点层错误。携带结构化分类与可选路径，便于重试策略与"缺失不等于删除"判定。
/// </summary>
public sealed class EndpointException : Exception
{
    public EndpointException(
        EndpointErrorKind kind,
        string message,
        RelativePath? path = null,
        Exception? innerException = null,
        string? side = null)
        : base(message, innerException)
    {
        Kind = kind;
        Path = path;
        Side = side;
    }

    public EndpointErrorKind Kind { get; }

    public RelativePath? Path { get; }

    /// <summary>
    /// 出错的是**哪一侧**（<c>"a"</c> / <c>"b"</c>）；不知道时为 <c>null</c>。
    ///
    /// ### 为什么要让这个异常自己带侧别
    ///
    /// 「B 侧 NAS 掉线」和「A 侧本地盘掉线」对用户是完全不同的事 ——
    /// 前者等一等就好，后者多半是硬盘/USB 出了问题。而端点自己并不知道
    /// 它在同步任务里扮演哪一侧（那是 <c>SyncEngine</c> 才知道的事），
    /// 所以只能由引擎在**捕获处**补上（<see cref="WithSide"/>）。
    ///
    /// ★ <c>null</c> 表示**不知道**，不是「没有侧」。UI 必须把 <c>null</c>
    /// 显示成「端点」而不是猜一个侧 —— 猜错比不说更糟。
    /// </summary>
    public string? Side { get; private set; }

    /// <summary>
    /// 按 v3 NAS 适配层 §9，只有可恢复错误才允许重试。
    ///
    /// 判定走 <see cref="RetryBackoff.IsRetryable"/>：**单一事实来源** ——
    /// 异常上说的和调度器做的必须是同一套结论，否则「能重试的错误被丢掉」
    /// 或「不能重试的错误被无限重试」只在长时间运行后才暴露。
    /// </summary>
    public bool IsRetryable => RetryBackoff.IsRetryable(Kind);

    /// <summary>远端不可达时，依赖"远端缺失"的删除判定必须暂停。</summary>
    public bool IsAvailabilityLoss => Kind is EndpointErrorKind.EndpointUnavailable or EndpointErrorKind.Timeout;

    /// <summary>
    /// 补上侧别（由同步引擎在捕获端点异常处调用）。
    ///
    /// 返回**自身**而不是新建异常：调用方拿到的仍是同一个异常实例（堆栈不变），
    /// 只是多了一个「哪一侧」的答案。
    /// </summary>
    /// <param name="side">哪一侧（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <returns>自身，便于写成 <c>throw ex.WithSide(side);</c>。</returns>
    public EndpointException WithSide(string side)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(side);

        // 已有的侧别不覆盖：内层已经判定过的事情，外层不该改口。
        //
        // "?"（引擎里叫 UnknownSide）一律丢弃：它是一个**内部占位符**，
        // 不是用户能理解的一侧。让它流出去，界面就会写出「? 侧不可达」。
        // 宁可如实地说「不知道是哪一侧」（null），也不要给一个假的具体值。
        if (Side is null && side is not "?")
        {
            Side = side;
        }

        return this;
    }
}
