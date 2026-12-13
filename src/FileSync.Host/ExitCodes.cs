namespace FileSync.Host;

/// <summary>
/// Host CLI 的退出码表（对外契约，脚本、CI 与将来的 UI 都按这张表判断）。
///
/// 约定：
/// <list type="bullet">
/// <item>一个失败类别一个码，**不合并、不复用**：4（执行失败）与 5（需人工处理）必须分开 ——
/// 前者可以自动重试，后者重试没有意义（系统故意没动）。</item>
/// <item>码的语义只增不改：历史码的触发条件永不改变。</item>
/// <item>用法错误（2）与现有 <c>Program</c> 对未知命令的返回值一致，不引入新的 1。</item>
/// </list>
///
/// 这张表只写在代码里（<c>docs/</c> 只读），同步落在 WORKLOG.md 的退出码表里。
/// </summary>
public static class ExitCodes
{
    /// <summary>
    /// 成功（0）：命令正常完成。
    /// 调用方：可以进入下一步。
    /// </summary>
    public const int Success = 0;

    /// <summary>
    /// 用法错误（2）：命令的用法本身有问题 —— 未知命令、未知选项、缺少必填选项、
    /// 互斥选项同时给出、或传入了**尚未实现**的输入（例如 <c>--exclude</c>）。
    /// 调用方：这是调用方的问题，改命令再跑；**不要原样重试**。
    /// </summary>
    public const int UsageError = 2;

    /// <summary>
    /// 配置校验失败（3）：任务配置不合法或与当前环境冲突 ——
    /// 任务不存在、任务 id 重复、同步 root 不存在或不是目录、两侧 root 互相重叠、
    /// 任务数据目录落在同步 root 内（F15，必须拒绝运行）、配置里含尚未实现的字段。
    /// 调用方：让用户改配置（换路径、换任务 id），不要自动重试。
    /// </summary>
    public const int ConfigurationInvalid = 3;

    /// <summary>
    /// 同步执行失败（4）：命令跑起来了，但这一轮同步没成功 ——
    /// 存在失败项、扫描或计划阶段出错。
    /// 调用方：可以重试；要看具体失败路径，读 JSON 的 <c>result.failedPaths</c>。
    /// </summary>
    public const int SyncFailed = 4;

    /// <summary>
    /// 需人工处理（5）：系统**拒绝自动推进并且没有替你做任何破坏性动作** ——
    /// 启动恢复未收敛（journal 损坏或存在需人工恢复的操作）、
    /// 删除熔断触发（整份计划一项未执行）、失败项连续失败到降级为人工处理。
    /// 调用方：提示用户按 <c>result.attentionPaths</c> 人工处理，处理完再跑；重试没有意义。
    /// </summary>
    public const int ManualInterventionRequired = 5;

    /// <summary>
    /// 端点或环境不可用（6）：端点探测失败、端点不可达（NAS 掉线、权限不足、磁盘满）、
    /// 数据目录不可写。
    /// 调用方：环境问题，等环境恢复后重试；**不要**当成任务配置问题去改配置。
    /// </summary>
    public const int EndpointUnavailable = 6;

    /// <summary>退出码对应的稳定机器可读标识（JSON 输出与日志用）。</summary>
    public static string CodeName(int exitCode) => exitCode switch
    {
        Success => "ok",
        UsageError => "usage_error",
        ConfigurationInvalid => "configuration_invalid",
        SyncFailed => "sync_failed",
        ManualInterventionRequired => "manual_intervention_required",
        EndpointUnavailable => "endpoint_unavailable",
        _ => "unknown",
    };
}
